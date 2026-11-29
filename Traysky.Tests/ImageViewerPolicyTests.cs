using Microsoft.VisualStudio.TestTools.UnitTesting;
using Traysky.Services;

namespace Traysky.Tests;

[TestClass]
public sealed class ImageViewerPolicyTests
{
    [TestMethod]
    [DataRow(4, true, 5)]
    [DataRow(4, false, 3)]
    [DataRow(8, true, 0)]
    [DataRow(0, false, 8)]
    public void CyclesInEitherDirection(int index, bool forward, int expected)
    {
        Assert.IsTrue(ImageViewerPolicy.TryMove(index, 9, forward, out int nextIndex));
        Assert.AreEqual(expected, nextIndex);
    }

    [TestMethod]
    public void ASingleImageCannotBeCycled()
    {
        Assert.IsFalse(ImageViewerPolicy.TryMove(0, 1, forward: true, out _));
    }
}
