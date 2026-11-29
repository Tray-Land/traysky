using CommunityToolkit.Mvvm.ComponentModel;
using idunno.AtProto;
using idunno.AtProto.Authentication;
using idunno.AtProto.Events;
using idunno.Bluesky;
using idunno.Bluesky.Actor;
using Microsoft.Extensions.Logging;
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Traysky.Models;
using AtHandle = idunno.AtProto.Handle;

namespace Traysky.Services;

public enum LoginOutcome
{
    Success,

    /// <summary>The account has email two-factor auth; ask for the code and call login again with it.</summary>
    NeedsAuthFactor,

    Failed,

    /// <summary>The user cancelled, or started another sign-in; nothing to report.</summary>
    Cancelled
}

/// <summary>
/// Owns the one <see cref="BlueskyAgent"/> the app uses and everything about "who is signed
/// in": login, restore-on-launch, logout, and the profile bits the UI shows. Observable
/// properties change on the UI thread; the agent's own events arrive on thread-pool threads
/// and are marshalled through the dispatcher captured at construction.
/// </summary>
public sealed partial class BlueskySessionService : ObservableObject
{
    private static readonly Lazy<BlueskySessionService> _instance = new(() => new BlueskySessionService());

    public static BlueskySessionService Instance => _instance.Value;

    private readonly IUiDispatcher _dispatcher;
    private readonly BlueskyAgent _agent;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _sessionGate = new();

    /// <summary>How long a browser sign-in waits for the redirect before giving up.</summary>
    private static readonly TimeSpan BrowserLoginTimeout = TimeSpan.FromMinutes(10);

    /// <summary>How soon a saved session Bluesky couldn't be reached to refresh is tried again, however many callers ask.</summary>
    private static readonly TimeSpan PendingRestoreCooldown = TimeSpan.FromSeconds(15);

    /// <summary>Set while a login/restore is in flight so the agent's events do not double-fire UI updates.</summary>
    private int _transitioning;

    /// <summary>The browser sign-in waiting for its redirect, if any. Only one at a time.</summary>
    private PendingBrowserLogin? _pendingBrowserLogin;

    // ---- Guarded by _sessionGate --------------------------------------------------------

    /// <summary>
    /// Whether credentials the agent reports may be saved: from the start of a sign-in or restore
    /// until sign-out or a refused session. A refresh that finishes after sign-out must not write
    /// the account back to disk.
    /// </summary>
    private bool _acceptingCredentials;

    /// <summary>The saved session being refreshed right now, so its account is checked before anything is saved.</summary>
    private PersistedSession? _restoring;

    /// <summary>What idunno said about the refresh of <see cref="_restoring"/>, when it failed.</summary>
    private RefreshFailure _restoreFailure;

    /// <summary>
    /// A saved session Bluesky couldn't be reached to refresh at launch. The account shows as signed in
    /// and <see cref="EnsureAuthenticatedAsync"/> tries it again, rather than deleting it over a network blip.
    /// </summary>
    private PersistedSession? _pendingRestore;

    private DateTimeOffset _pendingRestoreRetryAfterUtc;

    // -------------------------------------------------------------------------------------

    /// <summary>Cancelled by sign-out, so a refresh still in flight gives up instead of outliving the session.</summary>
    private CancellationTokenSource _sessionCancel = new();

    /// <summary>1 once the user has been told a session couldn't be saved; reset by the next save that works.</summary>
    private int _notSavedReported;

    private sealed record PendingBrowserLogin(OAuthClient Client, string? State, TaskCompletionSource<Uri> Callback);

    private enum RestoreOutcome
    {
        Restored,

        /// <summary>No answer from Bluesky (offline, a timeout, a server error): keep the saved session.</summary>
        Unreachable,

        /// <summary>The server refused it, or it came back as another account: the saved session is useless.</summary>
        Refused
    }

    private BlueskySessionService()
    {
        // Must be created on the UI thread: the dispatcher captures that thread's queue.
        _dispatcher = DispatcherQueueUiDispatcher.ForCurrentThread();

        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

        _agent = new BlueskyAgent(new BlueskyAgentOptions
        {
            LoggerFactory = new LoggerFactory(new ILoggerProvider[]
            {
                new OAuthRefreshLoggerProvider(OnOAuthRefreshFailed),
                new SessionRefreshLoggerProvider(OnSessionRefreshFailed)
            }),
            HttpClientOptions = new HttpClientOptions
            {
                HttpUserAgent = $"Traysky/{version} (+https://github.com/Tray-Land/traysky)",
                Timeout = TimeSpan.FromSeconds(30)
            },

            // Needed for browser sign-in, and also to refresh or revoke an OAuth session restored
            // from disk: idunno refuses to refresh DPoP credentials without a client id.
            OAuthOptions = new OAuthOptions
            {
                ClientId = OAuthCallbackPolicy.ClientId,
                ReturnUri = new Uri(OAuthCallbackPolicy.RedirectUri),
                Scopes = OAuthCallbackPolicy.Scopes
            }
        });

        _agent.Authenticated += OnAuthenticated;
        _agent.CredentialsUpdatedAsync = CredentialsUpdatedAsync;
        _agent.TokenRefreshFailed += OnTokenRefreshFailed;
        _agent.Unauthenticated += OnUnauthenticated;
    }

    /// <summary>The shared agent. Callers check <see cref="IsSignedIn"/> first.</summary>
    public BlueskyAgent Agent => _agent;

    public string? SignInError { get; private set; }

    public string AuthenticationError => IsSignedIn && (_agent.Credentials is not null || HasPendingRestore)
        ? "Couldn't renew your session. Check your connection and try again."
        : "Your session expired. Sign in again.";

    /// <summary>
    /// True while signed in on a saved session that couldn't be refreshed because Bluesky was
    /// unreachable. It is tried again by the next <see cref="EnsureAuthenticatedAsync"/>.
    /// </summary>
    public bool HasPendingRestore => Volatile.Read(ref _pendingRestore) is not null;

    [ObservableProperty]
    public partial bool IsSignedIn { get; private set; }

    /// <summary>True from launch until the saved session has been tried, so the UI shows a spinner instead of the login page for a moment.</summary>
    [ObservableProperty]
    public partial bool IsRestoring { get; private set; }

    [ObservableProperty]
    public partial string? Did { get; private set; }

    [ObservableProperty]
    public partial string? Handle { get; private set; }

    [ObservableProperty]
    public partial string? DisplayName { get; private set; }

    [ObservableProperty]
    public partial Uri? AvatarUri { get; private set; }

    /// <summary>Raised on the UI thread after a successful login or restore.</summary>
    public event EventHandler? SignedIn;

    /// <summary>Raised on the UI thread after logout or when the refresh token stopped working.</summary>
    public event EventHandler? SignedOut;

    /// <summary>
    /// Restores the previous session from the encrypted refresh token, if there is one. Returns
    /// true when signed in, including when Bluesky couldn't be reached: then the saved session is
    /// kept and <see cref="EnsureAuthenticatedAsync"/> tries it again. Returns false, and clears the
    /// store, only when the server refused the token or it turned out to be another account.
    /// </summary>
    public async Task<bool> TryRestoreAsync(CancellationToken cancellationToken = default)
    {
        if (PreviewMode.IsEnabled)
        {
            await OnUiAsync(() =>
            {
                Handle = PreviewMode.Handle;
                DisplayName = "Preview Account";
                IsSignedIn = true;
                SignedIn?.Invoke(this, EventArgs.Empty);
            }).ConfigureAwait(false);
            return true;
        }

        PersistedSession? saved = SessionStore.Load();
        if (saved is null)
            return false;

        IsRestoring = true;
        Interlocked.Exchange(ref _transitioning, 1);
        lock (_sessionGate)
            _acceptingCredentials = true;

        try
        {
            switch (await RefreshSavedSessionAsync(saved, cancellationToken).ConfigureAwait(false))
            {
                case RestoreOutcome.Restored:
                    // The handle we saved is good enough to render the tray tooltip immediately; the
                    // profile fetch fills in the rest.
                    await OnUiAsync(() => ApplySignedIn(saved.Handle, saved.Did)).ConfigureAwait(false);
                    await LoadProfileAsync(cancellationToken).ConfigureAwait(false);
                    return true;

                case RestoreOutcome.Unreachable:
                    // Starting with Windows often beats the network. Show the saved account as
                    // reconnecting; the poller and the flyout try it again once the network is back.
                    LogService.Warn("Session", "Couldn't reach Bluesky to refresh the saved session; keeping it to try again");
                    lock (_sessionGate)
                    {
                        _pendingRestore = saved;
                        _pendingRestoreRetryAfterUtc = DateTimeOffset.MinValue;
                    }
                    await OnUiAsync(() => ApplySignedIn(saved.Handle, saved.Did)).ConfigureAwait(false);
                    return true;

                default:
                    LogService.Warn("Session", "Saved session was refused; clearing it");
                    await DiscardSavedSessionAsync().ConfigureAwait(false);
                    return false;
            }
        }
        catch (Exception ex)
        {
            // Neither the network nor a refusal. The saved session stays on disk, so the next
            // launch tries it again.
            LogService.Error("Session", "Restore failed", ex);
            lock (_sessionGate)
                _acceptingCredentials = false;
            await OnUiAsync(() => ApplySignedOut()).ConfigureAwait(false);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _transitioning, 0);
            await OnUiAsync(() => IsRestoring = false).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Signs in with a handle (or DID) and an app password. <paramref name="authFactorToken"/>
    /// is the emailed code, only needed after a <see cref="LoginOutcome.NeedsAuthFactor"/>.
    /// </summary>
    public async Task<(LoginOutcome Outcome, string? Error)> LoginAsync(
        string handle,
        string appPassword,
        string? authFactorToken = null,
        CancellationToken cancellationToken = default)
    {
        string identifier = BlueskyLinks.NormalizeHandle(handle);
        if (identifier.Length == 0 || string.IsNullOrEmpty(appPassword))
            return (LoginOutcome.Failed, "Enter your handle and an app password.");

        Interlocked.Exchange(ref _transitioning, 1);
        lock (_sessionGate)
            _acceptingCredentials = true;

        try
        {
            AtProtoHttpResult<bool> result = await _agent.Login(
                identifier,
                appPassword,
                authFactorToken: string.IsNullOrWhiteSpace(authFactorToken) ? null : authFactorToken.Trim(),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (result.Succeeded)
            {
                lock (_sessionGate)
                    _pendingRestore = null;

                LogService.Info("Session", $"Signed in as {identifier}");
                await OnUiAsync(() => ApplySignedIn(identifier)).ConfigureAwait(false);
                await LoadProfileAsync(cancellationToken).ConfigureAwait(false);
                return (LoginOutcome.Success, null);
            }

            string? error = result.AtErrorDetail?.Error;
            string? message = result.AtErrorDetail?.Message;

            if (string.Equals(error, "AuthFactorTokenRequired", StringComparison.OrdinalIgnoreCase))
                return (LoginOutcome.NeedsAuthFactor, null);

            LogService.Warn("Session", $"Login failed: {(int)result.StatusCode} {error} {message}");

            string friendly = result.StatusCode switch
            {
                System.Net.HttpStatusCode.Unauthorized => "That handle and app password didn't match.",
                System.Net.HttpStatusCode.TooManyRequests => "Too many attempts. Wait a few minutes and try again.",
                0 => "Couldn't reach Bluesky. Check your connection.",
                _ => string.IsNullOrEmpty(message) ? $"Sign in failed ({(int)result.StatusCode})." : message
            };
            return (LoginOutcome.Failed, friendly);
        }
        catch (Exception ex)
        {
            LogService.Error("Session", "Login threw", ex);
            return (LoginOutcome.Failed, "Couldn't reach Bluesky. Check your connection.");
        }
        finally
        {
            StopAcceptingWithoutSession();
            Interlocked.Exchange(ref _transitioning, 0);
        }
    }

    /// <summary>
    /// Signs in through the browser with atproto OAuth: opens the account's authorization
    /// server, then waits for <see cref="TryCompleteBrowserLogin"/> to hand over the redirect.
    /// Starting another browser sign-in, cancelling <paramref name="cancellationToken"/> or
    /// the timeout ends the wait with <see cref="LoginOutcome.Cancelled"/>.
    /// </summary>
    public async Task<(LoginOutcome Outcome, string? Error)> LoginWithBrowserAsync(
        string handle,
        CancellationToken cancellationToken = default)
    {
        string identifier = BlueskyLinks.NormalizeHandle(handle);
        if (!AtHandle.TryParse(identifier, out AtHandle? atHandle) || atHandle is null)
            return (LoginOutcome.Failed, "Enter your handle, like alice.bsky.social.");

        OAuthClient client = _agent.CreateOAuthClient();
        Uri startUri;
        try
        {
            // Resolves the handle to its PDS and authorization server, then pushes the
            // authorization request (PAR); the returned URI only carries client_id and request_uri.
            startUri = await _agent.BuildOAuth2LoginUri(client, atHandle, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (LoginOutcome.Cancelled, null);
        }
        catch (Exception ex)
        {
            LogService.Warn("Session", $"Browser sign-in could not start: {ex.GetType().Name}: {ex.Message}");
            return (LoginOutcome.Failed, "Couldn't reach that account's Bluesky server. Check the handle and your connection.");
        }

        PendingBrowserLogin pending = new(client, client.State?.State, new(TaskCreationOptions.RunContinuationsAsynchronously));
        Interlocked.Exchange(ref _pendingBrowserLogin, pending)?.Callback.TrySetCanceled();

        Uri callback;
        try
        {
            OAuthClient.OpenBrowser(startUri);
            LogService.Info("Session", "Waiting for browser sign-in");

            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(BrowserLoginTimeout);
            callback = await pending.Callback.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (pending.Callback.Task.IsCanceled || cancellationToken.IsCancellationRequested)
                return (LoginOutcome.Cancelled, null);

            LogService.Warn("Session", "Browser sign-in timed out");
            return (LoginOutcome.Failed, "Sign in timed out. Try again.");
        }
        catch (Exception ex)
        {
            LogService.Error("Session", "Could not open the browser for sign-in", ex);
            return (LoginOutcome.Failed, "Couldn't open your browser.");
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingBrowserLogin, null, pending);
        }

        if (OAuthCallbackPolicy.ErrorMessage(callback) is string denied)
        {
            LogService.Warn("Session", $"Browser sign-in returned error {OAuthCallbackPolicy.GetQueryValue(callback, "error")}");
            return (LoginOutcome.Failed, denied);
        }

        Interlocked.Exchange(ref _transitioning, 1);
        lock (_sessionGate)
            _acceptingCredentials = true;

        try
        {
            // Exchanges the code for DPoP-bound tokens and logs the agent in; the Authenticated
            // event persists them (including the proof key) like any other session.
            if (!await _agent.ProcessOAuth2LoginResponse(pending.Client, callback.ToString(), cancellationToken).ConfigureAwait(false))
            {
                LogService.Warn("Session", "Browser sign-in response was rejected");
                return (LoginOutcome.Failed, "Bluesky didn't accept the sign-in. Try again.");
            }

            lock (_sessionGate)
                _pendingRestore = null;

            LogService.Info("Session", $"Signed in as {identifier} (OAuth)");
            await OnUiAsync(() => ApplySignedIn(identifier)).ConfigureAwait(false);
            await LoadProfileAsync(cancellationToken).ConfigureAwait(false);
            return (LoginOutcome.Success, null);
        }
        catch (Exception ex)
        {
            LogService.Error("Session", "Browser sign-in failed", ex);
            return (LoginOutcome.Failed, "Couldn't finish signing in. Try again.");
        }
        finally
        {
            StopAcceptingWithoutSession();
            Interlocked.Exchange(ref _transitioning, 0);
        }
    }

    /// <summary>
    /// Hands an OAuth redirect (from protocol activation) to the browser sign-in waiting for
    /// it. Returns false when <paramref name="uri"/> is not an OAuth callback at all. The URI
    /// carries a one-time authorization code, so it is never logged.
    /// </summary>
    public bool TryCompleteBrowserLogin(Uri uri)
    {
        if (!OAuthCallbackPolicy.IsCallback(uri))
            return false;

        PendingBrowserLogin? pending = Volatile.Read(ref _pendingBrowserLogin);
        if (pending is null)
        {
            LogService.Warn("Session", "OAuth redirect arrived with no sign-in in progress; ignoring it");
            return true;
        }

        // A stale tab from an earlier attempt must not complete the current one.
        if (pending.State is not null
            && !string.Equals(OAuthCallbackPolicy.GetQueryValue(uri, "state"), pending.State, StringComparison.Ordinal))
        {
            LogService.Warn("Session", "OAuth redirect did not match the sign-in in progress; ignoring it");
            return true;
        }

        pending.Callback.TrySetResult(uri);
        return true;
    }

    public async Task LogoutAsync()
    {
        Interlocked.Exchange(ref _transitioning, 1);
        lock (_sessionGate)
        {
            // From here nothing the agent reports is saved, so a refresh still in flight can't
            // write the account back.
            _acceptingCredentials = false;
            _pendingRestore = null;
        }

        try
        {
            Interlocked.Exchange(ref _sessionCancel, new CancellationTokenSource()).Cancel();
            await SessionStore.Clear().ConfigureAwait(false);

            // Let a refresh that was already running finish (it was just cancelled), so whatever it
            // put in the agent is signed out below instead of being left to refresh itself later.
            await _refreshGate.WaitAsync().ConfigureAwait(false);
            _refreshGate.Release();

            // Credentials rather than IsAuthenticated: behind an expired access token is a live
            // refresh token, which the agent would otherwise go on refreshing after sign-out.
            if (_agent.Credentials is not null)
                await _agent.Logout().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogService.Warn("Session", $"Logout error (continuing): {ex.Message}");
        }
        finally
        {
            // A logout that failed part way (offline, say) still leaves nothing behind to refresh.
            lock (_sessionGate)
            {
                if (_agent.Credentials is not null)
                    _agent.Credentials = null;
            }

            // Again, in case a background refresh saved new tokens while the agent was still
            // signed in, between the first clear and the logout finishing.
            await SessionStore.Clear().ConfigureAwait(false);
            Interlocked.Exchange(ref _transitioning, 0);
        }

        await OnUiAsync(() =>
        {
            SignInError = null;
            ApplySignedOut();
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes sure the agent holds an unexpired access token, refreshing it if not. The agent
    /// treats an expired token as "not authenticated" and throws <see cref="AuthenticationRequiredException"/>
    /// from authenticated calls. This also retries after a transient refresh failure, such as
    /// DNS not being back yet right after the machine wakes, and tries again a saved session
    /// that couldn't be refreshed at launch (<see cref="HasPendingRestore"/>). Returns false when
    /// the token could not be refreshed; a rejected refresh token signs out via
    /// <see cref="OnTokenRefreshFailed"/> or <see cref="DiscardSavedSessionAsync"/>.
    /// </summary>
    public async Task<bool> EnsureAuthenticatedAsync(CancellationToken cancellationToken = default)
    {
        if (PreviewMode.IsEnabled)
            return true;

        if (!IsSignedIn)
            return false;

        if (_agent.IsAuthenticated)
            return true;

        if (!HasPendingRestore && string.IsNullOrEmpty(_agent.Credentials?.RefreshToken))
            return false;

        // Sign-out cancels this, so a refresh in flight gives up rather than outliving the session.
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, Volatile.Read(ref _sessionCancel).Token);

        try
        {
            await _refreshGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            // Another caller may have refreshed while this one waited.
            if (!IsSignedIn)
                return false;

            if (_agent.IsAuthenticated)
                return true;

            if (HasPendingRestore)
            {
                // Only online, and at most every PendingRestoreCooldown however many callers queued here.
                if (!NetworkStatusService.IsInternetAvailable() || TakePendingRestore() is not { } saved)
                    return false;

                return await RetryPendingRestoreAsync(saved, linked.Token).ConfigureAwait(false);
            }

            if (_agent.Credentials is null)
                return false;

            LogService.Info("Session", "Access token expired; refreshing");
            bool ok = await _agent.RefreshCredentials(linked.Token).ConfigureAwait(false);
            if (!ok)
                LogService.Warn("Session", "Access token could not be refreshed");
            return ok;
        }
        catch (Exception ex)
        {
            LogService.Warn("Session", $"Access token refresh threw: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>Re-reads the signed-in account's name and avatar, after the profile editor changed them.</summary>
    public Task RefreshProfileAsync() => LoadProfileAsync(CancellationToken.None);

    /// <summary>
    /// Exchanges the saved refresh token for a live session in the agent. Touches neither the UI
    /// nor the store; the caller decides what each outcome means. A failure that is neither the
    /// network nor a refusal is thrown.
    /// </summary>
    private async Task<RestoreOutcome> RefreshSavedSessionAsync(PersistedSession saved, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse(saved.AuthenticationType, out AuthenticationType authType))
            authType = AuthenticationType.UsernamePassword;

        AtProtoCredential credential = AtProtoCredential.Create(
            service: new Uri(saved.Service),
            authenticationType: authType,
            refreshToken: saved.RefreshToken,
            dPoPProofKey: saved.DPoPProofKey,
            dPoPNonce: saved.DPoPNonce);

        // A refresh-only credential carries no DID, so idunno can't check the session it comes back
        // with is the saved account. Persist checks it against _restoring before anything is saved,
        // and this checks it again before the session is used.
        lock (_sessionGate)
        {
            _restoring = saved;
            _restoreFailure = RefreshFailure.Transient;
        }

        try
        {
            bool ok = await _agent.RefreshCredentials(credential, cancellationToken).ConfigureAwait(false);

            if (ok)
            {
                bool sameAccount;
                lock (_sessionGate)
                {
                    sameAccount = SessionRefreshPolicy.IsSavedAccount(saved.Did, _agent.Credentials?.Did?.ToString());

                    // The saved refresh token is spent either way, so the session that came back is not
                    // kept for the wrong account and the saved copy is no use any more.
                    if (!sameAccount)
                        _agent.Credentials = null;
                }

                if (sameAccount)
                    return RestoreOutcome.Restored;

                LogService.Error("Session", "The saved session came back as a different account; discarding it");
                return RestoreOutcome.Refused;
            }

            // idunno returns false both when the token was refused and when the server failed; the
            // loggers tell them apart. Without a refusal it is treated as worth trying again.
            RefreshFailure failure;
            lock (_sessionGate)
                failure = _restoreFailure;

            return failure == RefreshFailure.Rejected ? RestoreOutcome.Refused : RestoreOutcome.Unreachable;
        }
        catch (Microsoft.IdentityModel.Tokens.SecurityTokenValidationException ex)
        {
            // The token was exchanged before the new one failed validation, so it is spent.
            LogService.Warn("Session", $"Refreshed session failed validation: {ex.Message}");
            return RestoreOutcome.Refused;
        }
        catch (Exception ex) when (SessionRefreshPolicy.IsTransient(ex, cancellationToken.IsCancellationRequested))
        {
            LogService.Warn("Session", $"Saved session refresh got no answer: {ex.GetType().Name}: {ex.Message}");
            return RestoreOutcome.Unreachable;
        }
        finally
        {
            lock (_sessionGate)
                _restoring = null;
        }
    }

    /// <summary>The saved session to try again now, or null while there is none or it was tried too recently.</summary>
    private PersistedSession? TakePendingRestore()
    {
        lock (_sessionGate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_pendingRestore is not { } saved || now < _pendingRestoreRetryAfterUtc)
                return null;

            _pendingRestoreRetryAfterUtc = now + PendingRestoreCooldown;
            return saved;
        }
    }

    /// <summary>Tries a saved session that couldn't be refreshed at launch again. Holds <see cref="_refreshGate"/>.</summary>
    private async Task<bool> RetryPendingRestoreAsync(PersistedSession saved, CancellationToken cancellationToken)
    {
        LogService.Info("Session", "Trying the saved session again");

        switch (await RefreshSavedSessionAsync(saved, cancellationToken).ConfigureAwait(false))
        {
            case RestoreOutcome.Restored:
                lock (_sessionGate)
                {
                    // Signed out while it was in flight: LogoutAsync waits for this and then signs out
                    // whatever it put in the agent.
                    if (!ReferenceEquals(_pendingRestore, saved))
                        return false;

                    _pendingRestore = null;
                }

                LogService.Info("Session", "Saved session restored");
                await LoadProfileAsync(cancellationToken).ConfigureAwait(false);
                return true;

            case RestoreOutcome.Unreachable:
                return false;

            default:
                LogService.Warn("Session", "Saved session was refused; signing out");
                await DiscardSavedSessionAsync().ConfigureAwait(false);
                return false;
        }
    }

    /// <summary>Ends a saved session that was refused: forgets it, clears the store and shows the sign-in page saying why.</summary>
    private async Task DiscardSavedSessionAsync()
    {
        lock (_sessionGate)
        {
            _pendingRestore = null;
            _acceptingCredentials = false;
        }

        await SessionStore.Clear().ConfigureAwait(false);
        await OnUiAsync(() =>
        {
            SignInError = "Your session expired. Sign in again.";
            ApplySignedOut();
        }).ConfigureAwait(false);
    }

    /// <summary>After a sign-in attempt: unless it left a session (or a saved one is waiting to be retried), nothing more is saved.</summary>
    private void StopAcceptingWithoutSession()
    {
        lock (_sessionGate)
        {
            if (_agent.Credentials is null && _pendingRestore is null)
                _acceptingCredentials = false;
        }
    }

    private async Task LoadProfileAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_agent.Did is null)
                return;

            AtProtoHttpResult<ProfileViewDetailed> profile = await _agent.GetProfile(_agent.Did, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!profile.Succeeded || profile.Result is null)
                return;

            ProfileViewDetailed p = profile.Result;
            await OnUiAsync(() =>
            {
                Handle = p.Handle?.ToString();
                DisplayName = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Handle?.ToString() : p.DisplayName;
                AvatarUri = p.Avatar;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogService.Warn("Session", $"Profile load failed: {ex.Message}");
        }
    }

    /// <summary><paramref name="savedDid"/> stands in for the agent's while a saved session waits to be retried.</summary>
    private void ApplySignedIn(string? handle, string? savedDid = null)
    {
        SignInError = null;
        Did = _agent.Did?.ToString() ?? (string.IsNullOrEmpty(savedDid) ? null : savedDid);
        Handle = handle;
        DisplayName ??= handle;
        IsSignedIn = true;
        SignedIn?.Invoke(this, EventArgs.Empty);
    }

    private void ApplySignedOut()
    {
        bool was = IsSignedIn;
        IsSignedIn = false;
        Did = null;
        Handle = null;
        DisplayName = null;
        AvatarUri = null;
        if (was)
            SignedOut?.Invoke(this, EventArgs.Empty);
    }

    // ---- Agent events (thread-pool threads) --------------------------------------------

    private async void OnAuthenticated(object? sender, AuthenticatedEventArgs e)
    {
        // async void: anything that escapes here takes the app down.
        try
        {
            await PersistAsync(e.AccessCredentials).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogService.Error("Session", "Could not persist session after sign-in", ex);
        }
    }

    // The token is ignored on purpose; see SessionStore.Save.
    private Task CredentialsUpdatedAsync(CredentialsUpdatedEventArgs e, CancellationToken cancellationToken) => PersistAsync(e.AccessCredentials);

    private void OnTokenRefreshFailed(object? sender, TokenRefreshFailedEventArgs e)
    {
        LogService.Warn("Session", $"Token refresh failed: status={e.StatusCode?.ToString() ?? "unknown"}, error={e.Error?.Error ?? "unknown"}");

        // A refresh can fail because the network blinked, in which case the agent keeps trying
        // and the access token may still be valid for a while. Only treat an explicit rejection
        // as "signed out".
        if (e.StatusCode is { } status && SessionRefreshPolicy.FromStatus(status) == RefreshFailure.Rejected)
            EndRejectedSession(e.RefreshToken);
    }

    private void OnOAuthRefreshFailed(string error)
    {
        LogService.Warn("Session", $"OAuth token refresh failed: {error}");
        NoteRestoreFailure(SessionRefreshPolicy.FromOAuthError(error));
        if (OAuthRefreshFailurePolicy.RequiresSignIn(error))
            EndRejectedSession(_agent.Credentials?.RefreshToken);
    }

    /// <summary>Why an app-password refresh failed. Only used for a saved session; see <see cref="SessionRefreshLoggerProvider"/>.</summary>
    private void OnSessionRefreshFailed(System.Net.HttpStatusCode status)
    {
        if (NoteRestoreFailure(SessionRefreshPolicy.FromStatus(status)))
            LogService.Warn("Session", $"Saved session refresh failed: status={(int)status}");
    }

    /// <summary>
    /// Records why the refresh of a saved session failed; false when no saved session is being
    /// refreshed. A refresh of a live session reports through <see cref="OnTokenRefreshFailed"/>.
    /// </summary>
    private bool NoteRestoreFailure(RefreshFailure failure)
    {
        lock (_sessionGate)
        {
            if (_restoring is null)
                return false;

            _restoreFailure = failure;
            return true;
        }
    }

    private void EndRejectedSession(string? refreshToken)
    {
        lock (_sessionGate)
        {
            if (refreshToken is not null &&
                !string.Equals(_agent.Credentials?.RefreshToken, refreshToken, StringComparison.Ordinal))
                return;

            // The OAuth logger runs inside the SDK's refresh lock. Clear locally rather than
            // calling Logout there, which would deadlock and try to revoke an already rejected grant.
            _agent.Credentials = null;
            _pendingRestore = null;
            _acceptingCredentials = false;
            _ = SessionStore.Clear();
        }

        QueueSignedOut("Your session expired. Sign in again.");
    }

    private void OnUnauthenticated(object? sender, UnauthenticatedEventArgs e)
    {
        lock (_sessionGate)
        {
            if (_agent.Credentials is not null)
                return;

            // _acceptingCredentials is left alone: a logout's event can arrive after the next
            // sign-in has started, and with no credentials there is nothing left to save anyway.
            _pendingRestore = null;
            _ = SessionStore.Clear();
        }
        QueueSignedOut();
    }

    private void QueueSignedOut(string? error = null)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_agent.Credentials is not null)
                return;

            if (error is not null)
                SignInError = error;
            if (Volatile.Read(ref _transitioning) == 0)
                ApplySignedOut();
        });
    }

    private async Task PersistAsync(AccessCredentials? credentials)
    {
        Task<bool> save;
        lock (_sessionGate)
        {
            if (credentials is null || string.IsNullOrEmpty(credentials.RefreshToken) ||
                !ReferenceEquals(credentials, _agent.Credentials))
                return;

            // Signed out, or the session was refused: a refresh that finished late must not bring
            // the account back.
            if (!_acceptingCredentials)
            {
                LogService.Info("Session", "Not saving credentials that arrived after sign-out");
                return;
            }

            string did = credentials.Did?.ToString() ?? _agent.Did?.ToString() ?? string.Empty;

            // A saved session must come back as the account it was saved for; RefreshSavedSessionAsync
            // then discards it.
            if (_restoring is { } restoring && !SessionRefreshPolicy.IsSavedAccount(restoring.Did, did))
            {
                LogService.Error("Session", "Not saving a refreshed session for a different account than the saved one");
                return;
            }

            save = SessionStore.Save(new PersistedSession
            {
                Service = credentials.Service.ToString(),
                Did = did,

                // During a restore the UI hasn't been given the handle yet; keep the saved one.
                Handle = Handle ?? _restoring?.Handle,
                AuthenticationType = credentials.AuthenticationType.ToString(),
                RefreshToken = credentials.RefreshToken,
                DPoPProofKey = (credentials as DPoPAccessCredentials)?.DPoPProofKey,
                DPoPNonce = (credentials as DPoPAccessCredentials)?.DPoPNonce,
                SavedAtUtc = DateTimeOffset.UtcNow
            });
        }

        if (await save.ConfigureAwait(false))
            Interlocked.Exchange(ref _notSavedReported, 0);
        else
            ReportSessionNotSaved();
    }

    /// <summary>
    /// The rotated tokens are only in memory, and the old refresh token is spent, so the next launch
    /// may need a fresh sign-in. SessionStore keeps them to write again on the next save and at Exit.
    /// Said once per run of failures.
    /// </summary>
    private void ReportSessionNotSaved()
    {
        if (Interlocked.Exchange(ref _notSavedReported, 1) != 0)
            return;

        _dispatcher.TryEnqueue(() => ToastService.Show(
            "Traysky couldn't save your sign-in",
            "You're still signed in. If this keeps happening, you may need to sign in again the next time Traysky starts.",
            ShellDestination.Home,
            tag: "session-not-saved"));
    }

    private Task OnUiAsync(Action action)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() =>
            {
                try
                {
                    action();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
        {
            tcs.SetResult(); // dispatcher shutting down; nothing to update
        }
        return tcs.Task;
    }
}
