using System;

namespace Traysky.Services;

/// <summary>
/// Renewed tokens are live but could not be written to disk. Thrown from the agent's
/// <c>CredentialsUpdatedAsync</c>, so it surfaces from whichever call renewed the session. The session
/// itself works: never answer this by renewing again or rolling back, since the old refresh token is spent.
/// </summary>
public sealed class SessionNotSavedException() : Exception("The renewed session could not be saved.");
