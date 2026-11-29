using System;
using System.IO;
using System.Net;
using System.Net.Http;

namespace Traysky.Services;

/// <summary>How a failed refresh of a saved session is treated.</summary>
public enum RefreshFailure
{
    /// <summary>The server refused the refresh token: the session is over and the saved copy is useless.</summary>
    Rejected,

    /// <summary>Anything else (offline, a timeout, a server error, rate limiting, no answer at all): keep the saved session and try again.</summary>
    Transient
}

/// <summary>
/// Sorts failed session refreshes into "sign in again" and "try again later", and checks that a refreshed
/// session belongs to the account that was saved. Only a positive rejection ends a session: losing a saved
/// session to a network blip signs the user out for nothing, while keeping a dead one costs a retry and a
/// banner. Pure .NET, so tests cover it.
/// </summary>
public static class SessionRefreshPolicy
{
    /// <summary>
    /// A failed <c>com.atproto.server.refreshSession</c> (app password sign-in). 400 is <c>ExpiredToken</c> or
    /// <c>InvalidToken</c>, 401 a revoked or unknown token; 429 and 5xx are the server, not the token.
    /// </summary>
    public static RefreshFailure FromStatus(HttpStatusCode status) =>
        status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized ? RefreshFailure.Rejected : RefreshFailure.Transient;

    /// <summary>A failed OAuth (browser sign-in) refresh, by its OAuth error code.</summary>
    public static RefreshFailure FromOAuthError(string? error) =>
        OAuthRefreshFailurePolicy.RequiresSignIn(error) ? RefreshFailure.Rejected : RefreshFailure.Transient;

    /// <summary>
    /// Whether a refresh that threw <paramref name="exception"/> never got an answer, so trying again later
    /// can work. A cancellation the caller asked for is not a failure to retry.
    /// </summary>
    public static bool IsTransient(Exception exception, bool callerCancelled) => exception switch
    {
        OperationCanceledException => !callerCancelled, // HttpClient's timeout
        HttpRequestException or TimeoutException or IOException => true,
        _ => false
    };

    /// <summary>
    /// Whether a refreshed session is for the saved account. A saved session without a DID (an old or damaged
    /// file) can't be checked, so it is accepted.
    /// </summary>
    public static bool IsSavedAccount(string? savedDid, string? refreshedDid) =>
        string.IsNullOrEmpty(savedDid) || string.Equals(savedDid, refreshedDid, StringComparison.Ordinal);
}
