using Xunit;

namespace Cpp2Cs.Tests;

[CollectionDefinition("Console", DisableParallelization = true)]
public class ConsoleCollection;

[Collection("Console")]
public class VersionTests
{
    [Theory]
    [InlineData("slice", false)]
    [InlineData("lift", false)]
    [InlineData("verify", true)]
    [InlineData("check-method", true)]
    public void OnlyVerificationHelpListsParityChecks(string verb, bool visible)
    {
        var previous = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Assert.Equal(0, Program.Main([verb, "--help"]));
        }
        finally { Console.SetOut(previous); }
        foreach (string code in new[] { "VALUE_ORIGIN_PATH_MISMATCH", "COLLECTION_ORDER_MISMATCH", "CALL_ORIGIN_SWAP" })
            Assert.Equal(visible, output.ToString().Contains(code, StringComparison.Ordinal));
    }

    [Fact]
    public void PrintReleaseVersion()
    {
        var previous = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Assert.Equal(0, Program.Main(["--version"]));
            Assert.Equal("0.46.0" + Environment.NewLine, output.ToString());
        }
        finally
        {
            Console.SetOut(previous);
        }
    }
}
