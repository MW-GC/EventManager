using MW_GC.EventManager.Web.Shared;

namespace MW_GC.EventManager.Web.Tests;

// #287.1, #225.3: the one whole-number reader of the Activity fields (#215) and the Filter boxes (#95, #98). Trimmed,
// an optional sign, invariant digits; empty or blank reads as null. Anything else does not read, including whole
// numbers written as a decimal, an exponent, with a thousands separator, in brackets or in hex.
[TestClass]
public sealed class WholeNumberReaderTests
{
    [TestMethod]
    [DataRow("3", 3)]
    [DataRow(" 3 ", 3)]
    [DataRow("\t3\t", 3)]
    [DataRow("+3", 3)]
    [DataRow("03", 3)]
    [DataRow("-2", -2)]
    public void TryRead_AcceptsATrimmedSignedWholeNumber(string text, int expected)
    {
        Assert.IsTrue(WholeNumberReader.TryRead(text, out var value));
        Assert.AreEqual(expected, value);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("\t")]
    public void TryRead_ReadsEmptyOrBlankAsNull(string text)
    {
        Assert.IsTrue(WholeNumberReader.TryRead(text, out var value));
        Assert.IsNull(value);
    }

    [TestMethod]
    [DataRow("abc")]
    [DataRow("2.5")]
    [DataRow("2.0")]
    [DataRow("1e1")]
    [DataRow("1,0")]
    [DataRow("(5)")]
    [DataRow("0x5")]
    [DataRow("99999999999")]
    public void TryRead_RefusesAnythingElse(string text)
    {
        Assert.IsFalse(WholeNumberReader.TryRead(text, out var value));
        Assert.IsNull(value);
    }

    // Both edges of the range are accepted, so a mutation that tightens it fails here.
    [TestMethod]
    [DataRow("", null)]
    [DataRow("1", 1)]
    [DataRow(" 10 ", 10)]
    public void TryReadInRange_AcceptsEmptyAndOneToMax(string text, int? expected)
    {
        Assert.IsTrue(WholeNumberReader.TryReadInRange(text, 10, out var value));
        Assert.AreEqual(expected, value);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("11")]
    [DataRow("abc")]
    public void TryReadInRange_RefusesOutsideOneToMax_WithNoValue(string text)
    {
        Assert.IsFalse(WholeNumberReader.TryReadInRange(text, 10, out var value));
        Assert.IsNull(value);
    }
}
