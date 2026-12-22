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

[TestClass]
public class RequestReplayTests
{
    [TestMethod]
    public void AReadIsRepeatedOnlyAfterTheSessionWasRenewed()
    {
        Assert.IsTrue(RequestReplayPolicy.CanReplayRead(succeeded: false, sessionRenewed: true));
        Assert.IsFalse(RequestReplayPolicy.CanReplayRead(succeeded: false, sessionRenewed: false));
        Assert.IsFalse(RequestReplayPolicy.CanReplayRead(succeeded: true, sessionRenewed: true));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.BadRequest)]
    [DataRow(HttpStatusCode.Unauthorized)]
    public void AWriteIsRepeatedWhenItsTokenHadExpired(HttpStatusCode status)
    {
        Assert.IsTrue(RequestReplayPolicy.CanReplayWrite(false, true, status, "ExpiredToken"));
        Assert.IsFalse(RequestReplayPolicy.CanReplayWrite(false, false, status, "ExpiredToken"), "nothing was renewed");
        Assert.IsFalse(RequestReplayPolicy.CanReplayWrite(true, true, status, "ExpiredToken"), "it worked");
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, "invalid_token")]
    [DataRow(HttpStatusCode.Unauthorized, "InvalidToken")]
    [DataRow(HttpStatusCode.Unauthorized, null)]
    [DataRow(HttpStatusCode.InternalServerError, "ExpiredToken")]
    [DataRow(HttpStatusCode.RequestTimeout, "ExpiredToken")]
    [DataRow((HttpStatusCode)0, null)]
    public void AWriteThatMayHaveBeenAppliedIsNeverRepeated(HttpStatusCode status, string? error)
    {
        Assert.IsFalse(RequestReplayPolicy.CanReplayWrite(false, true, status, error));
    }
}
