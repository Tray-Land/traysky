using idunno.AtProto;
using idunno.Bluesky;
using System;
using System.Threading.Tasks;

namespace Traysky.Services;

/// <summary>
/// Sends a request and, when its access token had expired, sends it once more with the renewed one.
/// Access tokens are opaque, so the first sign of an expired one (after sleep, say) is Bluesky's
/// answer: idunno then renews the session, shares that renewal between concurrent requests, and hands
/// back the original failure. See <see cref="RequestReplayPolicy"/> for what may be repeated.
/// </summary>
public static class AgentRequests
{
    /// <summary>For reads, and for anything else that does no harm done twice (uploading a blob).</summary>
    public static async Task<AtProtoHttpResult<T>> ReadAsync<T>(this BlueskyAgent agent, Func<BlueskyAgent, Task<AtProtoHttpResult<T>>> send)
    {
        AtProtoHttpResult<T> first;
        try
        {
            first = await send(agent).ConfigureAwait(false);
        }
        catch (SessionNotSavedException)
        {
            // Renewed, just not saved (the user has been told), so the new token works.
            return await send(agent).ConfigureAwait(false);
        }

        return RequestReplayPolicy.CanReplayRead(first.Succeeded, first.CredentialRefresh is { Succeeded: true })
            ? await send(agent).ConfigureAwait(false)
            : first;
    }

    /// <summary>
    /// For writes. <paramref name="send"/> must build the same request each time. A
    /// <see cref="SessionNotSavedException"/> is left to the caller: nothing says whether the write was applied.
    /// </summary>
    public static async Task<AtProtoHttpResult<T>> WriteAsync<T>(this BlueskyAgent agent, Func<BlueskyAgent, Task<AtProtoHttpResult<T>>> send)
    {
        AtProtoHttpResult<T> first = await send(agent).ConfigureAwait(false);

        return RequestReplayPolicy.CanReplayWrite(
                first.Succeeded, first.CredentialRefresh is { Succeeded: true }, first.StatusCode, first.AtErrorDetail?.Error)
            ? await send(agent).ConfigureAwait(false)
            : first;
    }
}
