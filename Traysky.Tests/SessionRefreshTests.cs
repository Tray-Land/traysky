using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Traysky.Services;

namespace Traysky.Tests;

[TestClass]
public class SessionRefreshTests
{
    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, RefreshFailure.Rejected)]
    [DataRow(HttpStatusCode.Unauthorized, RefreshFailure.Rejected)]
    [DataRow(HttpStatusCode.TooManyRequests, RefreshFailure.Transient)]
    [DataRow(HttpStatusCode.InternalServerError, RefreshFailure.Transient)]
    [DataRow(HttpStatusCode.BadGateway, RefreshFailure.Transient)]
    [DataRow(HttpStatusCode.ServiceUnavailable, RefreshFailure.Transient)]
    [DataRow(HttpStatusCode.GatewayTimeout, RefreshFailure.Transient)]
    [DataRow(HttpStatusCode.RequestTimeout, RefreshFailure.Transient)]
    [DataRow(HttpStatusCode.Forbidden, RefreshFailure.Transient)]
    public void OnlyARefusedTokenEndsAPasswordSession(HttpStatusCode status, RefreshFailure expected)
    {
        Assert.AreEqual(expected, SessionRefreshPolicy.FromStatus(status));
    }

    [TestMethod]
    [DataRow("invalid_grant", RefreshFailure.Rejected)]
    [DataRow("server_error", RefreshFailure.Transient)]
    [DataRow("temporarily_unavailable", RefreshFailure.Transient)]
    [DataRow("use_dpop_nonce", RefreshFailure.Transient)]
    [DataRow("unknown_error", RefreshFailure.Transient)]
    [DataRow(null, RefreshFailure.Transient)]
    public void OnlyARejectedGrantEndsAnOAuthSession(string? error, RefreshFailure expected)
    {
        Assert.AreEqual(expected, SessionRefreshPolicy.FromOAuthError(error));
    }

    [TestMethod]
    public void NoAnswerIsWorthTryingAgain()
    {
        Assert.IsTrue(SessionRefreshPolicy.IsTransient(new HttpRequestException("No such host is known."), callerCancelled: false));
        Assert.IsTrue(SessionRefreshPolicy.IsTransient(new TimeoutException(), callerCancelled: false));
        Assert.IsTrue(SessionRefreshPolicy.IsTransient(new IOException(), callerCancelled: false));
        Assert.IsTrue(SessionRefreshPolicy.IsTransient(new TaskCanceledException(), callerCancelled: false), "HttpClient's timeout");
    }

    [TestMethod]
    public void CancellingOrABugIsNotANetworkBlip()
    {
        Assert.IsFalse(SessionRefreshPolicy.IsTransient(new OperationCanceledException(), callerCancelled: true));
        Assert.IsFalse(SessionRefreshPolicy.IsTransient(new InvalidOperationException(), callerCancelled: false));
        Assert.IsFalse(SessionRefreshPolicy.IsTransient(new ArgumentException(), callerCancelled: false));
    }

    [TestMethod]
    public void ARefreshedSessionMustBeTheSavedAccount()
    {
        Assert.IsTrue(SessionRefreshPolicy.IsSavedAccount("did:plc:alice", "did:plc:alice"));
        Assert.IsFalse(SessionRefreshPolicy.IsSavedAccount("did:plc:alice", "did:plc:mallory"));
        Assert.IsFalse(SessionRefreshPolicy.IsSavedAccount("did:plc:alice", null), "no DID back is not a match");
        Assert.IsFalse(SessionRefreshPolicy.IsSavedAccount("did:plc:alice", "DID:PLC:ALICE"), "DIDs compare exactly");
    }

    [TestMethod]
    public void ASavedSessionWithoutADidCannotBeChecked()
    {
        Assert.IsTrue(SessionRefreshPolicy.IsSavedAccount(null, "did:plc:alice"));
        Assert.IsTrue(SessionRefreshPolicy.IsSavedAccount(string.Empty, "did:plc:alice"));
    }

    [TestMethod]
    public void BridgesThePasswordRefreshStatusWithoutFormattingTheMessage()
    {
        List<HttpStatusCode> statuses = [];
        using SessionRefreshLoggerProvider provider = new(statuses.Add);
        ILogger logger = provider.CreateLogger(SessionRefreshLoggerProvider.AgentCategory);

        logger.Log(LogLevel.Error, new EventId(SessionRefreshLoggerProvider.RefreshSessionApiCallFailed), State(HttpStatusCode.BadRequest), null,
            (_, _) => throw new InvalidOperationException("The formatter must never be invoked."));

        CollectionAssert.AreEqual(new[] { HttpStatusCode.BadRequest }, statuses);
    }

    [TestMethod]
    public void IgnoresOtherCategoriesLevelsAndEvents()
    {
        List<HttpStatusCode> statuses = [];
        using SessionRefreshLoggerProvider provider = new(statuses.Add);
        ILogger logger = provider.CreateLogger(SessionRefreshLoggerProvider.AgentCategory);
        ILogger other = provider.CreateLogger("idunno.AtProto.Authentication.OAuthClient");

        logger.Log(LogLevel.Information, new EventId(42), State(HttpStatusCode.BadRequest), null, (_, _) => "secret");
        logger.Log(LogLevel.Error, new EventId(43), State(HttpStatusCode.BadRequest), null, (_, _) => "secret");
        other.Log(LogLevel.Error, new EventId(42), State(HttpStatusCode.BadRequest), null, (_, _) => "secret");

        Assert.IsEmpty(statuses);
    }

    [TestMethod]
    public void ReadsOnlyTheStatusCode()
    {
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, SessionRefreshLoggerProvider.ReadStatus(State(HttpStatusCode.ServiceUnavailable)));
        Assert.IsNull(SessionRefreshLoggerProvider.ReadStatus(null));
        Assert.IsNull(SessionRefreshLoggerProvider.ReadStatus("RefreshSession API failed with 400"));
        Assert.IsNull(SessionRefreshLoggerProvider.ReadStatus(new[] { new KeyValuePair<string, object?>("statusCode", "400") }));
    }

    // The shape of idunno's LoggerMessage state for event 42.
    private static KeyValuePair<string, object?>[] State(HttpStatusCode status) =>
    [
        new("service", new Uri("https://bsky.social")),
        new("tokenHash", "ABCDEF0123456789"),
        new("statusCode", status),
        new("{OriginalFormat}", "RefreshSession API failed for #{tokenHash} on {service} with {statusCode}")
    ];
}
