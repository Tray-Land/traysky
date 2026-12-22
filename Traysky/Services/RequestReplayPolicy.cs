using System;
using System.Net;

namespace Traysky.Services;

/// <summary>
/// When a request Bluesky turned away for its access token may be sent once more. idunno renews the
/// session on such an answer but never repeats the request, so that is decided here. Pure .NET, so
/// tests cover it.
/// </summary>
public static class RequestReplayPolicy
{
    /// <summary>A read changes nothing, so once the session has been renewed it can always be repeated.</summary>
    public static bool CanReplayRead(bool succeeded, bool sessionRenewed) => !succeeded && sessionRenewed;

    /// <summary>
    /// A write is only repeated when the answer proves it wasn't applied. <c>ExpiredToken</c> does: the
    /// server checks the token before it does anything else. OAuth's <c>invalid_token</c> challenge alone doesn't.
    /// </summary>
    public static bool CanReplayWrite(bool succeeded, bool sessionRenewed, HttpStatusCode status, string? error) =>
        !succeeded && sessionRenewed && ProvesNotApplied(status, error);

    /// <summary>Whether a failed answer proves the request was turned away before it did anything.</summary>
    public static bool ProvesNotApplied(HttpStatusCode status, string? error) =>
        status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized &&
        string.Equals(error, "ExpiredToken", StringComparison.Ordinal);
}
