using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.Core.Diffs;

namespace Parley.Core.Tests;

[TestClass]
public sealed class LineDiffTests
{
    [TestMethod]
    public void PreservesLineNumbersAndMergesTouchingContext()
    {
        var left = LineDiff.Split("a\r\nb\nc\nd\ne\n");
        var right = LineDiff.Split("a\nx\nc\nd\ny\n");
        var lines = LineDiff.Compute(left, right);
        var removed = lines.First(line => line.Kind == ChangeKind.Removed);
        Assert.AreEqual(("b", 2, 0), (removed.Text, removed.OldNumber, removed.NewNumber));
        Assert.AreEqual(6, lines.Last().NewNumber);
        Assert.AreEqual(1, LineDiff.Hunks(lines, line => line.Kind != ChangeKind.Context, 1).Count);
        Assert.AreEqual(2, LineDiff.Hunks(lines, line => line.Kind != ChangeKind.Context, 0).Count);
    }

    [TestMethod]
    public void HandlesUnchangedAndLargeReplacements()
    {
        var same = LineDiff.Split("same");
        var lines = LineDiff.Compute(same, same);
        Assert.AreEqual(0, LineDiff.Hunks(lines, line => line.Kind != ChangeKind.Context).Count);
        var many = Enumerable.Repeat("x", 16001).ToArray();
        var result = LineDiff.Compute(same, many);
        Assert.AreEqual(ChangeKind.Removed, result[0].Kind);
        Assert.AreEqual(16001, result.Last().NewNumber);
    }
}
