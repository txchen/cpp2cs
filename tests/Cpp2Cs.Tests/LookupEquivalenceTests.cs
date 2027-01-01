using System.Reflection.Metadata.Ecma335;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void RequireTheSameGuardedDictionaryReadAndLiveOutput()
    {
        using var pe = Compile("""
            using System.Collections.Generic;
            using Map = System.Collections.Generic.Dictionary<int, int>;
            class Sample {
                Map first, second;
                Map Items => first;
                int Pair(int key) => first.ContainsKey(key) ? first[key] : -1;
                int Lookup(int key) => first.TryGetValue(key, out var value) ? value : -1;
                int ViaGetter(int key) => Items.TryGetValue(key, out var value) ? value : -1;
                int OtherReceiver(int key) => second.TryGetValue(key, out var value) ? value : -1;
                int OtherKey(int key, int other) => first.TryGetValue(other, out var value) ? value : -1;
                int Ignored(int key) { first.TryGetValue(key, out var value); return value; }
                int Discard(int key) => first.TryGetValue(key, out _) ? 10 : -1;
                int Inverted(int key) => !first.TryGetValue(key, out var value) ? value : -1;
                int Overwrite(int key) { if (!first.TryGetValue(key, out var value)) return -1; value = key; return value; }
                int Both(int key) => first.TryGetValue(key, out var value) ? value : value + 1;
                int ChangedFallback(int key) => first.TryGetValue(key, out var value) ? value : -2;
                int Twice(int key) => first.TryGetValue(key, out var x) && first.TryGetValue(2, out var y) ? x + y : -1;
                int Plain(int key) => first[key];
                int Test(int key) => first.ContainsKey(key) ? 10 : -1;
                int Opposite(int key) => first.ContainsKey(key) ? -1 : first[key];
                int WrongFetch(int key) => first.ContainsKey(key) ? second[key] : -1;
                int WrongIndex(int key) => first.ContainsKey(key) ? first[0] : -1;
                int Extra(int key) => first.ContainsKey(key) ? first[key] : first[0];
                int Mutate(int key) { if (!first.ContainsKey(key)) return -1; first.Clear(); return first[key]; }
                int AfterJoin(int key) { if (!first.ContainsKey(key)) first.Add(key, 1); return first[key]; }
                int Constant() => first.ContainsKey(3) ? first[3] : -1;
                int Same() => first.TryGetValue(3, out var value) ? value : -1;
                int Changed() => first.TryGetValue(4, out var value) ? value : -1;
                static int Nested(Dictionary<int, List<int>> map, int key) => map.ContainsKey(key) ? map[key].Count : -1;
                static int Match(Dictionary<int, List<int>> map, int key) => map.TryGetValue(key, out var value) ? value.Count : -1;
                static int ValueType(Dictionary<int, List<long>> map, int key) => map.TryGetValue(key, out var value) ? value.Count : -1;
                static int KeyType(Dictionary<long, List<int>> map, long key) => map.TryGetValue(key, out var value) ? value.Count : -1;
                static int Interface(IDictionary<int, List<int>> map, int key) => map.TryGetValue(key, out var value) ? value.Count : -1;
            }
            """);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        Finding[] Missing(string original, string candidate, ParityOptions? options = null) =>
            IlCalls.Compare(Read(original), 0, pe, Token(pe, candidate), options: options).Where(f => f.Code == "CALLEE_MISSING" &&
                (f.Expected.Contains("::ContainsKey(") || f.Expected.Contains("::get_Item("))).ToArray();

        Assert.Empty(Missing("Pair", "Lookup"));
        Assert.Empty(Missing("Pair", "ViaGetter"));
        Assert.Empty(Missing("Constant", "Same"));
        Assert.Empty(Missing("Nested", "Match"));
        foreach (string name in new[] { "OtherReceiver", "OtherKey", "Ignored", "Discard", "Inverted", "Overwrite", "Both", "ChangedFallback", "Twice" })
            Assert.Equal(2, Missing("Pair", name).Length);
        foreach (string name in new[] { "Opposite", "WrongFetch", "WrongIndex", "Extra", "Mutate", "AfterJoin" })
            Assert.Equal(2, Missing(name, "Lookup").Length);
        foreach (string name in new[] { "ValueType", "KeyType", "Interface" })
            Assert.Equal(2, Missing("Nested", name).Length);
        Assert.Equal(2, Missing("Constant", "Changed").Length);
        Assert.Single(Missing("Plain", "Lookup"));
        Assert.Single(Missing("Test", "Lookup"));
        Assert.Contains("::ContainsKey(", Assert.Single(Missing("Pair", "Plain")).Expected);
        Assert.Contains("::get_Item(", Assert.Single(Missing("Pair", "Test")).Expected);
        var critical = Read("Pair").Calls.SelectMany(c => c.Candidates).ToArray();
        var findings = Missing("Pair", "Lookup", new(false, false, [], critical, [], [], [], []));
        Assert.Equal(2, findings.Length);
        Assert.All(findings, f => Assert.Equal("HIGH", f.Severity));
    }

    [Fact]
    public void ReverseLookupNeedsTheNativeOutputOnTheSuccessArm()
    {
        using var pe = Compile("""
            using Map = System.Collections.Generic.Dictionary<int, Sample>;
            class Sample {
                int count;
                static int Lookup(Map map, int k) => map.TryGetValue(k, out var item) ? item.count : 0;
                static int Pair(Map map, int k) => map.ContainsKey(k) ? map[k].count : 0;
                static int Wrong(Map map, int k) => map.ContainsKey(k) ? 0 : map[k].count;
                static int Plain(Map map, int k) => map[k].count;
            }
            """);
        var body = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Lookup") & 0xffffff));
        var call = Assert.Single(body.Calls);
        var args = call.Arguments.ToArray();
        args[2] = args[2] with { Value = new("buffer", "stack[-24]") };
        var guard = Assert.Single(body.BoolGuardBranches);
        var read = Assert.Single(body.Fields) with { Receiver = $"out:{call.Site:X}:1" };
        var native = body with { Calls = [call with { Arguments = args }], Fields = [read] };
        bool Missing(MethodContract contract, string method) => IlCalls.Compare(contract, 0, pe, Token(pe, method)).Any(f => f.Code == "CALLEE_MISSING");
        Assert.False(Missing(native, "Pair"));
        Assert.True(Missing(native, "Plain"));
        Assert.True(Missing(native, "Wrong"));
        Assert.True(Missing(native with { Fields = [] }, "Pair"));
        Assert.True(Missing(native with { Fields = [read with { Site = guard.FalseTarget }] }, "Pair"));
    }
}
