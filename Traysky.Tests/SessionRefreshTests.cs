using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using Traysky.Services;

namespace Traysky.Tests;

[TestClass]
public class SessionRefreshTests
{
    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest, "invalid_grant")]
    [DataRow(HttpStatusCode.Unauthorized, "invalid_grant")]
    [DataRow(HttpStatusCode.BadRequest, "ExpiredToken")]
    [DataRow(HttpStatusCode.BadRequest, "InvalidToken")]
    [DataRow(HttpStatusCode.Unauthorized, "InvalidToken")]
    public void ARefusedTokenEndsTheSession(HttpStatusCode status, string error)
    {
        Assert.IsTrue(SessionRefreshPolicy.IsTokenRejected(status, error));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.TooManyRequests, "RateLimitExceeded")]
    [DataRow(HttpStatusCode.TooManyRequests, null)]
    [DataRow(HttpStatusCode.BadRequest, null)]
    [DataRow(HttpStatusCode.Unauthorized, null)]
    [DataRow(HttpStatusCode.BadRequest, "InvalidRequest")]
    [DataRow(HttpStatusCode.BadRequest, "use_dpop_nonce")]
    [DataRow(HttpStatusCode.Unauthorized, "invalid_client")]
    [DataRow(HttpStatusCode.Forbidden, "AccountTakedown")]
    [DataRow(HttpStatusCode.BadGateway, null)]
    [DataRow(HttpStatusCode.ServiceUnavailable, "ExpiredToken")]
    public void AnyOtherFailureKeepsTheSession(HttpStatusCode status, string? error)
    {
        Assert.IsFalse(SessionRefreshPolicy.IsTokenRejected(status, error));
    }

    [TestMethod]
    public void NoAnswerKeepsTheSession()
    {
        Assert.IsFalse(SessionRefreshPolicy.IsTokenRejected(null, null));
        Assert.IsFalse(SessionRefreshPolicy.IsTokenRejected(null, "invalid_grant"));
    }
}
