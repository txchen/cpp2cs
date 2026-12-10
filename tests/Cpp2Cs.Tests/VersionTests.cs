using Xunit;

namespace Cpp2Cs.Tests;

[CollectionDefinition("Console", DisableParallelization = true)]
public class ConsoleCollection;

[Collection("Console")]
public class VersionTests
{
    [Fact]
    public void PrintReleaseVersion()
    {
        var previous = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Assert.Equal(0, Program.Main(["--version"]));
            Assert.Equal("0.6.14" + Environment.NewLine, output.ToString());
        }
        finally
        {
            Console.SetOut(previous);
        }
    }
}
