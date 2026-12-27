using V380Decoder.src;
using Xunit;

namespace V380Decoder.Tests;

public class RelayRefreshOptionsTests
{
    [Theory]
    [InlineData(null, null, 5)]
    [InlineData("8", null, 8)]
    [InlineData("0", null, 0)]
    [InlineData("8", "2", 2)]
    [InlineData("8", "0", 0)]
    [InlineData("invalid", "2", 2)]
    [InlineData(null, "2147483647", int.MaxValue)]
    public void ReadsMinutesWithCommandLinePrecedence(string environment, string option, int expected)
    {
        string[] args = option == null ? [] : ["--relay-refresh-minutes", option];
        Assert.Equal(expected, ArgParser.GetRelayRefreshMinutes(args, environment));
    }

    [Theory]
    [InlineData("-1", null)]
    [InlineData("1.5", null)]
    [InlineData("5", "-1")]
    [InlineData("5", "")]
    [InlineData(null, "2147483648")]
    [InlineData(null, "1e2")]
    public void RejectsInvalidMinutes(string environment, string option)
    {
        string[] args = option == null ? [] : ["--relay-refresh-minutes", option];
        Assert.Throws<ArgumentException>(() => ArgParser.GetRelayRefreshMinutes(args, environment));
    }

    [Fact]
    public void MissingCliValueDoesNotFallBackToEnvironment() =>
        Assert.Throws<ArgumentException>(() => ArgParser.GetRelayRefreshMinutes(["--relay-refresh-minutes"], "5"));
}
