using DrishtiRemote.Core.Security;

namespace DrishtiRemote.Tests.Security;

public class OneTimeCodeTests
{
    [Fact]
    public void Generate_ReturnsFormattedUnambiguousCode()
    {
        var code = OneTimeCode.Generate();

        Assert.Equal(9, code.Length);
        Assert.Equal('-', code[4]);
        Assert.Equal(8, OneTimeCode.Normalize(code).Length);
        Assert.All(code.Where(c => c != '-'), c => Assert.Contains(c, OneTimeCode.Alphabet));
    }

    [Fact]
    public void Generate_DoesNotRepeatAcrossCalls()
    {
        var codes = Enumerable.Range(0, 64).Select(_ => OneTimeCode.Generate()).ToHashSet();
        Assert.True(codes.Count > 60);
    }

    [Theory]
    [InlineData("abcd-efgh", "ABCDEFGH")]
    [InlineData(" ABCD EFGH ", "ABCDEFGH")]
    [InlineData("ab-cd-23-45", "ABCD2345")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Normalize_StripsSeparatorsAndUppercases(string? input, string expected)
    {
        Assert.Equal(expected, OneTimeCode.Normalize(input));
    }

    [Fact]
    public void Format_OnlyFormatsEightCharacters()
    {
        Assert.Equal("ABCD-2345", OneTimeCode.Format("ABCD2345"));
        Assert.Equal("ABC", OneTimeCode.Format("ABC"));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("a", "A")]
    [InlineData("abcd", "ABCD")]
    [InlineData("abcd2", "ABCD-2")]
    [InlineData("abcd2345", "ABCD-2345")]
    [InlineData("abcd23456", "ABCD-2345")]
    [InlineData("abcd-2345", "ABCD-2345")]
    [InlineData(" abcd 2345 ", "ABCD-2345")]
    [InlineData("ab!cd@2345", "ABCD-2345")]
    [InlineData("-abcd--2345-", "ABCD-2345")]
    [InlineData(null, "")]
    public void FormatInput_InsertsHyphenAndLimitsToEightCharacters(string? input, string expected)
    {
        Assert.Equal(expected, OneTimeCode.FormatInput(input));
    }
}
