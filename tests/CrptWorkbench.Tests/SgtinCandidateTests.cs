using CrptWorkbench.Application;
using Xunit;

namespace CrptWorkbench.Tests;

public sealed class SgtinCandidateTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(13)]
    [InlineData(20)]
    public void SupportsVariableSerialLength(int length)
    {
        var serial = new string('A', length);
        Assert.Equal("010460000000000021" + serial,
            MarkingCodeInput.TryAddApplicationIdentifiers("04600000000000" + serial));
    }

    [Theory]
    [InlineData("010460000000000021SERIAL")]
    [InlineData("(01)04600000000000(21)SERIAL")]
    [InlineData("04600000000000(21)SERIAL")]
    [InlineData("04600000000000ABC")]
    [InlineData("04600000000000AAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("04600000000000ABC DEF")]
    [InlineData("04600000000000ABC\u001d93TAIL")]
    [InlineData("ABCDEFGHIJKLMNSERIAL")]
    public void ExcludesInvalidAndAlreadyFormattedInputs(string code) =>
        Assert.Null(MarkingCodeInput.TryAddApplicationIdentifiers(code));

    [Fact]
    public void IdentifierDigitsInsideSerialArePreserved() =>
        Assert.Equal("010460000000000021AB0121CD", MarkingCodeInput.TryAddApplicationIdentifiers("04600000000000AB0121CD"));
}
