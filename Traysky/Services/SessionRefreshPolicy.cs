using System.Net;

namespace Traysky.Services;

/// <summary>
/// Tells a refused refresh token from every other way a session refresh can fail. Only a positive
/// rejection ends a session: losing a saved session to a network blip signs the user out for nothing,
/// while keeping a dead one costs a retry and a banner. Pure .NET, so tests cover it.
/// </summary>
public static class SessionRefreshPolicy
{
    /// <summary>
    /// Whether the server said the refresh token itself is no good: <c>invalid_grant</c> for a browser
    /// (OAuth) sign-in, <c>InvalidToken</c> or <c>ExpiredToken</c> for an app password. The status alone
    /// isn't enough: rate limiting and a bad request are also 4xx and say nothing about the token.
    /// </summary>
    public static bool IsTokenRejected(HttpStatusCode? status, string? error) =>
        (int?)status is >= 400 and < 500 && error is "invalid_grant" or "InvalidToken" or "ExpiredToken";
}
