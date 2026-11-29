using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Traysky.Models;
using Windows.Storage;

namespace Traysky.Services;

/// <summary>
/// Persists the refresh token between launches, encrypted with DPAPI for the current Windows
/// user. Chosen over Credential Manager (PasswordVault / CredWrite) because it doesn't fit: an
/// OAuth session's JSON is ~2.2 KB of UTF-8, almost all of it the DPoP key, and Credential
/// Manager caps a secret at 2560 bytes. PasswordVault stores the password as UTF-16, which
/// roughly doubles it past the cap, and raw UTF-8 through CredWrite leaves only ~300 bytes of
/// headroom, so a long PDS URL or a change in how idunno serializes the key would sign people
/// out. Credential Manager encrypts with the same per-user DPAPI key anyway, so moving there
/// wouldn't make it any more secure. See issue #9.
/// </summary>
public static class SessionStore
{
    private const string FileName = "session.bin";

    // Extra entropy ties the blob to this app: another app running as the same user still
    // has to know this to decrypt it. Not a secret, just a namespace.
    private static readonly byte[] Entropy = "Traysky.Session.v1"u8.ToArray();

    private static string FilePath => Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);

    public static bool Exists
    {
        get
        {
            try
            {
                return File.Exists(FilePath);
            }
            catch
            {
                return false;
            }
        }
    }

    public static PersistedSession? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;

            byte[] cipher = File.ReadAllBytes(FilePath);
            byte[] plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize(plain, SessionJsonContext.Default.PersistedSession);
        }
        catch (Exception ex)
        {
            // A blob from another user profile, a corrupt file, a changed schema: all mean
            // "sign in again", never a crash.
            LogService.Warn("SessionStore", $"Could not load saved session: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    // Save and Clear share one file (and one .tmp beside it), so they take turns. The
    // generation moves on every Clear, the moment it is called: a save that was queued before
    // a sign-out sees the change and drops its tokens instead of bringing the account back.
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _generation;
    private static long _lastSaveSequence;
    private static long _lastWrittenSequence;

    // A write that fails (an antivirus scanner holding the file, a full disk) is tried again a few
    // times before giving up. Once a refresh has rotated the tokens the old refresh token is
    // spent, so a save that is dropped quietly signs the user out at the next launch.
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    // The newest session that could not be written, kept for FlushAsync (the Exit path) and
    // dropped once anything newer reaches the file or the session is cleared. Guarded by Gate.
    private static PersistedSession? _unsaved;
    private static int _unsavedGeneration;
    private static long _unsavedSequence;

    /// <summary>True when the newest session is only in memory because writing it failed.</summary>
    public static bool HasUnsavedSession => Volatile.Read(ref _unsaved) is not null;

    /// <summary>
    /// Writes <paramref name="session"/>. Returns false only when it could not be written after
    /// retrying; a save dropped on purpose (signed out since, or a newer one is on its way) returns true.
    /// </summary>
    public static async Task<bool> Save(PersistedSession session)
    {
        int generation = Volatile.Read(ref _generation);
        long sequence = Interlocked.Increment(ref _lastSaveSequence);

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await WriteAsync(session, generation, sequence).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Tries once more to write a session an earlier save could not. Called on the way out, so the
    /// rotated tokens aren't lost with the process. True when nothing is left unsaved.
    /// </summary>
    public static async Task<bool> FlushAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_unsaved is not { } session)
                return true;

            LogService.Info("SessionStore", "Writing the session an earlier save could not");
            return await WriteAsync(session, _unsavedGeneration, _unsavedSequence).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    // Holds Gate. Not cancellable on purpose: once a refresh has swapped tokens with the server,
    // the old refresh token is spent, and a half-done save would sign the user out next launch.
    private static async Task<bool> WriteAsync(PersistedSession session, int generation, long sequence)
    {
        for (int attempt = 0; ; attempt++)
        {
            // Checked before every try: a retry must not undo a sign-out, or step back over newer tokens.
            if (generation != Volatile.Read(ref _generation))
            {
                LogService.Info("SessionStore", "Skipped a save that was queued before sign-out");
                return true;
            }

            // The lock does not queue in order, so an older token pair can arrive after a newer
            // one has been written. Never step back.
            if (sequence < _lastWrittenSequence)
                return true;

            // A newer save is waiting for the lock and will write fresher tokens than these.
            if (attempt > 0 && sequence < Volatile.Read(ref _lastSaveSequence))
                return true;

            try
            {
                byte[] plain = JsonSerializer.SerializeToUtf8Bytes(session, SessionJsonContext.Default.PersistedSession);
                byte[] cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);

                string path = FilePath;
                string tmp = path + ".tmp";
                await File.WriteAllBytesAsync(tmp, cipher).ConfigureAwait(false);
                File.Move(tmp, path, overwrite: true);
                _lastWrittenSequence = sequence;
                if (_unsaved is not null && _unsavedSequence <= sequence)
                    Volatile.Write(ref _unsaved, null);

                LogService.Info("SessionStore", $"Saved session for {session.Did}");
                return true;
            }
            catch (Exception ex) when (attempt < RetryDelays.Length)
            {
                LogService.Warn("SessionStore", $"Could not save session (try {attempt + 1}), retrying: {ex.GetType().Name}: {ex.Message}");
            }
            catch (Exception ex)
            {
                LogService.Error("SessionStore", "Could not save session", ex);
                if (sequence >= _unsavedSequence)
                {
                    _unsavedGeneration = generation;
                    _unsavedSequence = sequence;
                    Volatile.Write(ref _unsaved, session);
                }
                return false;
            }

            await Task.Delay(RetryDelays[attempt]).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes the saved session. Any save that has not reached the file yet is dropped as soon
    /// as this is called, so fire-and-forget callers are safe; await it when the file must be
    /// gone before carrying on.
    /// </summary>
    public static async Task Clear()
    {
        Interlocked.Increment(ref _generation);

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _unsaved, null);

            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
                LogService.Info("SessionStore", "Cleared saved session");
            }
        }
        catch (Exception ex)
        {
            LogService.Warn("SessionStore", $"Could not clear session: {ex.Message}");
        }
        finally
        {
            Gate.Release();
        }
    }
}
