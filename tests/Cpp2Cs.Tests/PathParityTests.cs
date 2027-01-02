using System.Reflection.Metadata.Ecma335;
using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [CatalogTheory]
    [InlineData("VALUE_ORIGIN_PATH_MISMATCH")]
    [InlineData("PREDICATE_EFFECT_MISMATCH")]
    [InlineData("COLLECTION_ORDER_MISMATCH")]
    [InlineData("CONTROL_EXIT_MISMATCH")]
    public void CompareAlignedPathsAndRejectIncompleteEvidence(string code)
    {
        using var pe = Compile("""
            using System.Collections.Generic;
            class Sample {
                public bool enabled;
                public Sample first, second;
                public List<Sample> items;
                public Sample Find(string name) => this;
                public bool Read() => enabled;
                public void Send(Sample value) {}
                public void Chain() { Find("outer").Find("inner"); }
                public void Siblings() { Find("outer"); Find("inner"); }
                public void On() { if (enabled) Send(first); }
                public void Off() { if (!enabled) Send(first); }
                public void Forward() { items.Add(first); items.Add(second); }
                public void Reverse() { items.Add(second); items.Add(first); }
                public bool Safe(Sample value) { if (value == null) return false; return value.Read(); }
                public bool Unsafe(Sample value) => value.Read();
            }
            """);
        var (from, to) = code switch
        {
            "VALUE_ORIGIN_PATH_MISMATCH" => ("Chain", "Siblings"),
            "PREDICATE_EFFECT_MISMATCH" => ("On", "Off"),
            "COLLECTION_ORDER_MISMATCH" => ("Forward", "Reverse"),
            _ => ("Safe", "Unsafe")
        };
        var original = CandidateBody(pe, from).Contract;
        Finding? Check(MethodContract native, string name)
        {
            var (candidate, body) = CandidateBody(pe, name);
            return code switch
            {
                "VALUE_ORIGIN_PATH_MISMATCH" => ValueOriginParity.Compare(native, candidate, 0),
                "PREDICATE_EFFECT_MISMATCH" => PredicateEffectParity.Compare(native, candidate, body, 0),
                "COLLECTION_ORDER_MISMATCH" => CollectionOrderParity.Compare(native, candidate, 0),
                _ => ControlExitParity.Compare(native, candidate, body, 0)
            };
        }
        Assert.Equal(code, Check(original, to)?.Code);
        Assert.Null(Check(original, from));
        Assert.Null(Check(original with { CompleteExtent = false }, to));
    }

    [Fact]
    public void ArgumentPathsFollowCopiesButNotAmbiguousJoins()
    {
        using var pe = Compile("""
            class Sample {
                public Sample a, b;
                void Send(Sample value) {}
                void Original(bool flag) { var item = a; Send(item); }
                void Other(bool flag) { Send(b); }
                void Joined(bool flag) { Send(flag ? b : a); }
            }
            """);
        var original = CandidateBody(pe, "Original").Contract;
        Finding? Check(string name) => ValueOriginParity.Compare(original, CandidateBody(pe, name).Contract, 0);
        Assert.Equal("VALUE_ORIGIN_PATH_MISMATCH", Check("Other")?.Code);
        Assert.Null(Check("Joined"));
    }

    [Theory]
    [InlineData("flag", "!flag")]
    [InlineData("a || b", "a && b")]
    [InlineData("a || b", "b")]
    [InlineData("n < 4", "n <= 4")]
    [InlineData("a", "b")]
    public void ComparePredicatesAtTheEffect(string before, string after)
    {
        using var pe = Compile($$"""
            class Sample {
                public bool a, b;
                void Notify() {}
                void Original(int n, bool flag) { if ({{before}}) Notify(); }
                void Replacement(int n, bool flag) { if ({{after}}) Notify(); }
                void Same(int n, bool flag) { if (!({{before}})) return; Notify(); }
            }
            """);
        var original = CandidateBody(pe, "Original").Contract;
        Finding? Check(string name)
        {
            var (candidate, body) = CandidateBody(pe, name);
            return PredicateEffectParity.Compare(original, candidate, body, 0);
        }
        Assert.Equal(before == "a" ? "VALUE_ORIGIN_PATH_MISMATCH" : "PREDICATE_EFFECT_MISMATCH", Check("Replacement")?.Code);
        Assert.Null(Check("Same"));
    }

    [Fact]
    public void AlignedConsumerDistinguishesTheArgumentFromAComputedCopy()
    {
        using var pe = Compile("""
            class Sample {
                static int Next(int i) => i + 1;
                static void Send(int value) {}
                static void Original(int i) { var j = Next(i); Send(j); }
                static void Other(int i) { Next(i); Send(i); }
                static void Unmatched(int i) { Send(i); }
            }
            """);
        var original = CandidateBody(pe, "Original").Contract;
        Assert.Equal("VALUE_ORIGIN_PATH_MISMATCH", ValueOriginParity.Compare(original, CandidateBody(pe, "Other").Contract, 0)?.Code);
        Assert.Null(ValueOriginParity.Compare(original, CandidateBody(pe, "Unmatched").Contract, 0));
    }

    [Fact]
    public void WidenedVectorBoundaryNeedsASeparatingSingleAndTheSameLane()
    {
        using var pe = Compile("""
            namespace Geometry {
                public struct SamplePoint { public float x, y, z; }
                public struct Pair {
                    public float z, y;
                    public static implicit operator Pair(SamplePoint p) => new Pair { z = p.z, y = p.y };
                }
                class Sample {
                    Pair location;
                    SamplePoint ReadPoint() => default;
                    void Send() {}
                    void Update() {
                        location = ReadPoint();
                        if (location.z >= 1f && location.z <= 2f) Send();
                    }
                }
            }
            """);
        var (cil, decoded) = CandidateBody(pe, "Update");
        var first = DecodeAt(128, "E800000000F20F1010F20F101D000000000F57E4F30F5AE20F28C2F30F115320660F2FE30FC6C055F30F1143247610");
        var second = DecodeAt(first[^1].NextIP, "F20F100D00000000660F2FCC7600");
        second[^1].NearBranch64 = first[^1].NearBranchTarget;
        var write = cil.Fields.Single(f => f.IsWrite);
        var native = RangeBody(first, second) with
        {
            Layout = new([], [], [new(write with { Site = first[6].IP }, "z", "System.Single")]),
            Calls = [cil.Calls[0] with { Site = 128, Result = new("Geometry.SamplePoint", Register.RAX, true, null) }],
            Fields = [write with { Site = first[6].IP }],
            Literals = [new(first[2].IP, 8, BitConverter.DoubleToUInt64Bits(1), "1d"), new(second[0].IP, 8, BitConverter.DoubleToUInt64Bits(2), "2d")]
        };
        Assert.Equal("PREDICATE_EFFECT_MISMATCH", VectorRangeParity.Compare(native, cil, decoded, 0, null)?.Code);
        var inside = native with { Literals = [native.Literals[0] with { Bits = BitConverter.DoubleToUInt64Bits(double.BitDecrement(1)) },
            native.Literals[1] with { Bits = BitConverter.DoubleToUInt64Bits(double.BitIncrement(2)) }] };
        Assert.Null(VectorRangeParity.Compare(inside, cil, decoded, 0, null));
        first[6].Op1Register = Register.XMM5;
        Assert.Null(VectorRangeParity.Compare(native, cil, decoded, 0, null));
    }

    [Fact]
    public void MissingSortChecksCandidateHelpers()
    {
        using var pe = Compile("""
            using System.Collections.Generic;
            class Sample {
                static void SortItems(List<int> values) => values.Sort();
                static int First(List<int> values) { values.Sort(); return values[0]; }
                static int Unsorted(List<int> values) => values[0];
                static int Delegated(List<int> values) { SortItems(values); return values[0]; }
                static int External(List<int> values) { System.GC.KeepAlive(values); return values[0]; }
                static System.Action<List<int>> Create() => SortItems;
            }
            """);
        var original = CandidateBody(pe, "First").Contract;
        Finding? Check(string name) => CollectionOrderParity.Compare(original, CandidateBody(pe, name).Contract, 0, pe,
            MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        Assert.Equal("COLLECTION_ORDER_MISMATCH", Check("Unsorted")?.Code);
        Assert.Null(Check("Delegated"));
        Assert.Null(Check("External"));
        var root = MetadataTokens.MethodDefinitionHandle(Token(pe, "Create") & 0xffffff);
        Assert.Contains(CilClosure.Read(pe, root, new HashSet<string>(), inspectDelegates: true),
            b => b.Path.Length == 1 && b.Contract.Calls.Any(c => c.Candidates.Single().Contains("::Sort(")));
    }

    [Fact]
    public void IteratorExitExcludesDispatchDefaultAndRequiresTheYieldState()
    {
        using var pe = Compile("""
            class Sample {
                public bool done;
                public System.Collections.Generic.IEnumerable<int> Loop() { for (;;) yield return 1; }
            }
            """);
        var (loop, body) = CandidateBody(pe, "MoveNext");
        var dispatch = StateDispatch.TryExtractCil(loop, body, false)!;
        Assert.NotNull(dispatch);
        using var edited = Compile("""
            class Sample {
                public bool done;
                public System.Collections.Generic.IEnumerable<int> Loop() {
                    for (;;) { if (done) yield break; yield return 1; }
                }
            }
            """);
        var (altered, changed) = CandidateBody(edited, "MoveNext");
        var after = StateDispatch.TryExtractCil(altered, changed, false)!;
        Assert.NotNull(after);
        Assert.Equal("CONTROL_EXIT_MISMATCH", ControlExitParity.Retry(loop, dispatch, altered, after, 0)?.Code);
        Assert.Null(ControlExitParity.Retry(loop, dispatch, loop, dispatch, 0));
        Assert.Null(ControlExitParity.Retry(loop with { Fields = [] }, dispatch, altered, after, 0));
    }
}
