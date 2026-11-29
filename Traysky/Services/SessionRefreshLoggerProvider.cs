using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Net;

namespace Traysky.Services;

/// <summary>
/// Hears why an app-password refresh failed. When idunno 8 refreshes a saved session it has no account
/// for yet (a restore at launch), it raises no <c>TokenRefreshFailed</c> and returns only <c>false</c>, so
/// the status code is in its log alone. Without it, "the token was refused" and "the server was down"
/// look the same. Delete this, like <see cref="OAuthRefreshLoggerProvider"/>, once the SDK returns a
/// structured refresh result.
/// </summary>
public sealed partial class SessionRefreshLoggerProvider(Action<HttpStatusCode> refreshFailed) : ILoggerProvider
{
    /// <summary>idunno's <c>LoggerFactory.CreateLogger&lt;AtProtoAgent&gt;()</c> category.</summary>
    public const string AgentCategory = "idunno.AtProto.AtProtoAgent";

    /// <summary>idunno 8's "RefreshSession API failed for #{tokenHash} on {service} with {statusCode}".</summary>
    public const int RefreshSessionApiCallFailed = 42;

    public ILogger CreateLogger(string categoryName) =>
        categoryName == AgentCategory ? new RefreshLogger(refreshFailed) : NullLogger.Instance;

    public void Dispose()
    {
    }

    /// <summary>The status code carried by the log entry, or null when it has none.</summary>
    public static HttpStatusCode? ReadStatus(object? state)
    {
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
        {
            foreach (KeyValuePair<string, object?> value in values)
            {
                if (value.Key == "statusCode" && value.Value is HttpStatusCode status)
                    return status;
            }
        }

        return null;
    }

    private sealed class RefreshLogger(Action<HttpStatusCode> refreshFailed) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // Only the status is read; the formatted message carries a token hash and is never built.
            if (IsEnabled(logLevel) && eventId.Id == RefreshSessionApiCallFailed && ReadStatus(state) is { } status)
                refreshFailed(status);
        }
    }
}
