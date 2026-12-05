using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class RepairTests
{
    [Fact]
    public void ReplaceTypeAndCompareEmittedMethods()
    {
        bool measure = Environment.GetEnvironmentVariable("CPP2CS_MEASURE_REPAIR") == "1";
        string before = "public static class Repair {" + string.Concat(Enumerable.Range(0, 29).Select(i => $"public static int Read{i}() => {i};")) +
            "public static int Family(int x) { static int Left(int v) => v + 1; static int Right(int v) => v - 1; return Left(x) + Right(x); } }";
        string after = before.Replace("Read1() => 1;", "Read1() => 2;").Replace("Right(int v) => v - 1", "Right(int v) => v - 2");
        var tree = CSharpSyntaxTree.ParseText(before);
        var compilation = CSharpCompilation.Create("Repair", [tree], [MetadataReference.CreateFromFile(Path.Combine(AppContext.BaseDirectory, "reference", "System.Runtime.dll"))], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, optimizationLevel: OptimizationLevel.Release));
        static byte[] Emit(CSharpCompilation compilation)
        {
            using var stream = new MemoryStream();
            Assert.True(compilation.Emit(stream).Success);
            return stream.ToArray();
        }
        byte[] bytes = Emit(compilation);
        Assert.Equal("3b831eb9039b0a63b64d9d29cef0080a5401fbf9c7c00fe4aa0e435690b9071f", Reports.Hash(bytes));
        using var original = new PEReader(new MemoryStream(bytes));
        var reader = original.GetMetadataReader();
        Assert.Equal(32, reader.MethodDefinitions.Count);
        List<double> times = [];
        for (int i = 0; i < (measure ? 35 : 1); i++)
        {
            long start = Stopwatch.GetTimestamp();
            var edited = compilation.ReplaceSyntaxTree(tree, CSharpSyntaxTree.ParseText(after));
            using var candidate = new PEReader(new MemoryStream(Emit(edited)));
            var metadata = candidate.GetMetadataReader();
            foreach (var h in reader.MethodDefinitions)
            {
                string name = reader.GetString(reader.GetMethodDefinition(h).Name);
                if (name != "Read1" && !name.Contains("Family", StringComparison.Ordinal)) continue;
                var peer = metadata.MethodDefinitions.Single(m => metadata.GetString(metadata.GetMethodDefinition(m).Name) == name);
                bool same = IntegerParity.Matches(original, MetadataTokens.GetToken(h), candidate, MetadataTokens.GetToken(peer));
                Assert.Equal(name != "Read1" && !name.Contains("g__Right", StringComparison.Ordinal), same);
            }
            if (i >= 5) times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        if (measure)
        {
            double p95 = times.Order().ElementAt(28);
            Console.WriteLine($"Repair: {Reports.Hash(bytes)}; p95 {p95:F3} ms");
            Assert.True(p95 <= 200);
        }
    }
}
