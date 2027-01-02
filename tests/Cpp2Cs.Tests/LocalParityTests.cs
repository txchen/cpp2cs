using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "COLLECTION_ORDER_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "COLLECTION_ORDER_MISMATCH")]
    public void PositionNeedsOneListAndTheSameItem(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            using System.Collections.Generic;
            class Sample {
                static void Start(List<int> list, int item, List<int> other) => list.Insert(0, item);
                static void Next(List<int> list, int item, List<int> other) => list.Insert(1, item);
                static void End(List<int> list, int item, List<int> other) => list.Add(item);
                static void Elsewhere(List<int> list, int item, List<int> other) => other.Add(item);
                static void Changed(List<int> list, int item, List<int> other) => list.Add(item + 1);
                static void Twice(List<int> list, int item, List<int> other) { list.Add(item); list.Add(item); }
            }
            """, optimization: mode);
        const string list = "System.Collections.Generic.List`1<System.Int32>";
        Win64Input[] args = [new(Register.RCX, list, "arg0"), new(Register.RDX, "System.Int32", "arg1"), new(Register.R8, list, "arg2")];
        var native = WithCalls(pe, "Start", "448BC233D2E800000000C3", args);
        foreach (var name in new[] { "Next", "End" })
            Assert.Single(ComparePayload(native, pe, name), f => f.Code == code);
        foreach (var name in new[] { "Start", "Elsewhere", "Changed", "Twice" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
        var append = WithCalls(pe, "End", "E800000000C3", args);
        Assert.Single(ComparePayload(append, pe, "Start"), f => f.Code == code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void IndexedWriteTracksTheAllocatedItemAndKey(OptimizationLevel mode)
    {
        using var pe = Compile("""
            using System.Collections.Generic;
            class Sample {
                int key, other;
                static void Append(Dictionary<int,List<Sample>> buckets) {
                    var item = new Sample();
                    if (!buckets.ContainsKey(item.key)) buckets.Add(item.key, new List<Sample>());
                    buckets[item.key].Add(item);
                }
                static void Different(Dictionary<int,List<Sample>> buckets) {
                    var item = new Sample();
                    if (!buckets.ContainsKey(item.key)) buckets.Add(item.key, new List<Sample>());
                    buckets[item.other].Add(item);
                }
            }
            """, optimization: mode);
        const string list = "System.Collections.Generic.List`1<Sample>";
        var body = ExpressionBody("488BF9E800000000488BF0488BC8E800000000488BCF8B5610E80000000084C0751E" +
            "E800000000488BD8488BC8E8000000004C8BC3488BCF8B5610E800000000" +
            "488BCF8B5610E800000000488BC833D24C8BC6E800000000C3",
            new Win64Input(Register.RCX, "System.Collections.Generic.Dictionary`2<System.Int32," + list + ">", "arg0"));
        var ops = body.Blocks.SelectMany(b => b.Instructions).ToArray();
        var sites = ops.Where(i => i.Mnemonic == Mnemonic.Call).Select(i => i.IP).ToArray();
        var calls = CandidateBody(pe, "Append").Contract.Calls.OrderBy(c => c.Site).ToArray();
        CallSite Allocate(int i) => new(sites[i], []) { IsRuntimeHelper = true };
        CallSite Constructor(int i, int managed, string type) => calls[managed] with
        {
            Site = sites[i + 1],
            Arguments = [new(0, "receiver", type, new("receiver", type, Origin: $"new:{sites[i]:X}"))]
        };
        var native = body with
        {
            Fields = [.. ops.Where(i => i.MemoryBase == Register.RSI).Select(i =>
                new FieldAccess(i.IP, "item", "key", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" })],
            Calls = [Allocate(0), Constructor(0, 0, "Sample"), calls[1] with { Site = sites[2] },
                Allocate(3), Constructor(3, 2, list), calls[3] with { Site = sites[5] }, calls[4] with { Site = sites[6] },
                calls[5] with { Site = sites[7], Candidates = [$"mscorlib.dll!{list}::Insert(System.Int32,Sample)->System.Void"],
                    Arguments = [new(0, "receiver", list, null), new(1, "index", "System.Int32", null), new(2, "item", "Sample", null)] }]
        };
        const string code = "COLLECTION_ORDER_MISMATCH";
        Assert.Single(ComparePayload(native, pe, "Append"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(native, pe, "Different"), f => f.Code == code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void SharedComparatorsNeedOneBoundedPrimarySign(OptimizationLevel mode)
    {
        using var pe = Compile("""
            using System;
            class Sample {
                static int First(int x, int y) => x.CompareTo(y);
                static int Second(int x, int y) => y.CompareTo(x);
                static int Both(int x, int y) => y.CompareTo(x) - 3 * x.CompareTo(y);
                static Comparison<int> a, b;
                static void Bind() {
                    a = new Comparison<int>(First);
                    b = new Comparison<int>(Second);
                }
            }
            """, optimization: mode);
        var managed = CandidateBody(pe, "Bind").Contract;
        var calls = managed.Delegates.Select((d, i) => new CallSite(128UL + 5UL * (ulong)i, [d.Constructor])
        {
            Arguments = [new(0, "receiver", "?", null), new(1, "target", "System.Object", null),
                new(2, "method", "System.IntPtr", new("method", d.Method))]
        }).ToArray();
        Assert.Equal(2, calls.Length);
        var parent = ExpressionBody("E800000000E800000000C3") with { Calls = calls };
        var method = Imported(pe).GetTypeByMetadataName("Sample")!.GetMembers("Bind").OfType<IMethodSymbol>().Single();
        Finding[] Check(string weight, bool shared)
        {
            var native = WithCalls(pe, "Both", "8BD98BF2E8000000006BF8" + weight + "8BCE8BD3E8000000002BC7C3",
                new(Register.RCX, "System.Int32", "arg0"), new(Register.RDX, "System.Int32", "arg1"));
            return MethodParity.Compare(parent, 0, pe, method, null, Reports.Policy(null), null, (_, _) => false,
                resolveOriginal: name => native with { Signature = name, Entry = shared || name == managed.Delegates[0].Method ? 128UL : 256UL });
        }
        const string code = "COMPARE_DIRECTION_MISMATCH";
        Assert.Single(Check("03", true), f => f.Code == code);
        Assert.DoesNotContain(Check("01", true), f => f.Code == code);
        Assert.DoesNotContain(Check("03", false), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "RETURN_CONST_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "RETURN_CONST_MISMATCH")]
    public void SharedTestKeepsTheCallResultOnItsIncomingPath(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                static bool Check(int n) => n > 0;
                static bool Other(int n) => n < 0;
                static bool Either(int n) => n == 0 ? Other(n) : Check(n);
                static bool Same(int n) { if (Check(n)) return true; while (n > 0) n--; return n == 0; }
                static bool Changed(int n) { if (Check(n)) return false; while (n > 0) n--; return n == 0; }
                static bool Different(int n) { if (Check(4)) return false; return n == 0; }
            }
            """, optimization: mode);
        var input = new Win64Input(Register.RCX, "System.Int32", "arg0");
        var native = WithCalls(pe, "Either", "85C97407E800000000EB05E80000000084C07403B001C332C0C3", input);
        Assert.Single(ComparePayload(native, pe, "Changed"), f => f.Code == code);
        foreach (var name in new[] { "Same", "Different" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void EarlyExitDistinguishesAConstantFromAProvenEffect(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static void Emit() {}
                static int Original(object x) { if (x == null) return 7; Emit(); return 4; }
                static int Changed(object x) { if (x == null) return 0; Emit(); return 4; }
                static int Continue(object x) { if (x != null) return 7; Emit(); return 4; }
                static int Unknown(object x) { if (x == null) return x.GetHashCode(); Emit(); return 4; }
            }
            """, optimization: mode);
        var native = WithCalls(pe, "Original", "4885C97506B807000000C3E800000000B804000000C3",
            new Win64Input(Register.RCX, "System.Object", "arg0"));
        Assert.Single(ComparePayload(native, pe, "Changed"), f => f.Code == "RETURN_CONST_MISMATCH");
        Assert.Contains(ComparePayload(native, pe, "Continue"), f => f.Code == "PREDICATE_EFFECT_MISMATCH" && (f.Expected + f.Actual).Contains("return 7"));
        foreach (var name in new[] { "Original", "Unknown" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == "RETURN_CONST_MISMATCH");
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ComparatorTracksBothParameterRoles(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static int Original(int x, int y) => x.CompareTo(y);
                static int Reverse(int x, int y) => y.CompareTo(x);
                static int Sign(int x, int y) { if (x > y) return -1; if (x < y) return 1; return 0; }
                static int Difference(int x, int y) => y - x;
                static int Unchanged(int x, int y) => x - y;
                static int Constant(int x, int y) => 7 - x;
            }
            """, optimization: mode);
        const string code = "COMPARE_DIRECTION_MISMATCH";
        Win64Input[] args = [new(Register.RCX, "System.Int32", "arg0"), new(Register.RDX, "System.Int32", "arg1")];
        var call = WithCalls(pe, "Original", "E800000000C3", args);
        Assert.Single(ComparePayload(call, pe, "Reverse"), f => f.Code == code);
        var sign = ExpressionBody("3BCA7E06B801000000C37D06B8FFFFFFFFC333C0C3", args);
        Assert.Contains(ComparePayload(sign, pe, "Sign"), f => f.Code == code);
        var difference = ExpressionBody("8BC12BC2C3", args);
        Assert.Single(ComparePayload(difference, pe, "Difference"), f => f.Code == code);
        foreach (var name in new[] { "Unchanged", "Constant" })
            Assert.DoesNotContain(ComparePayload(difference, pe, name), f => f.Code == code);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void LoopArgumentsNeedOneProducerOnAllIncomingPaths(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                static void Send(string key) {}
                static void Save(int value) {}
                static void Text(int n) { do { Send("a"); } while (--n > 0); }
                static void Changed(int n) { do { Send("b"); } while (--n > 0); }
                static void Choice(int n) { do { Send(n == 2 ? "b" : "c"); } while (--n > 0); }
                static void Number(int n) { do { Save(7); } while (--n > 0); }
                static void Other(int n) { do { Save(8); } while (--n > 0); }
                int left, right;
                int First => left + 1;
                int Second => right + 1;
                void Read(int n) { do { Save(First); } while (--n > 0); }
                void Replaced(int n) { do { Save(Second); } while (--n > 0); }
                void Field(int n) { do { Save(right); } while (--n > 0); }
            }
            """, optimization: mode);
        var input = new Win64Input(Register.RCX, "System.Int32", "arg0");
        var text = WithCalls(pe, "Text", "8BD9488B0D00000000E800000000FFCB7FF0C3", input) with
        {
            Usages = [new(130, new(5, 1, "a"))]
        };
        Assert.Single(ComparePayload(text, pe, "Changed"), f => f.Code == "CALL_STRING_ARG_MISMATCH");
        foreach (var name in new[] { "Text", "Choice" })
            Assert.DoesNotContain(ComparePayload(text, pe, name), f => f.Code == "CALL_STRING_ARG_MISMATCH");
        var number = WithCalls(pe, "Number", "8BD9B907000000E800000000FFCB7FF2C3", input);
        Assert.Single(ComparePayload(number, pe, "Other"), f => f.Code == "CALL_SMALL_INT_ARG_MISMATCH");
        var count = new Win64Input(Register.RDX, "System.Int32", "arg0");
        var getter = WithCalls(pe, "Read", "8BDA488BF1488BCEE8000000008BC8E800000000FFCB7FEDC3", count);
        Assert.Single(ComparePayload(getter, pe, "Replaced"), f => f.Code == "FIELD_IDENTITY_MISMATCH");
        var field = WithCalls(pe, "Field", "8BDA488BF18B4E10E800000000FFCB7FF4C3", count) with
        {
            Fields = [new(133, "this", "left", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" }]
        };
        Assert.Single(ComparePayload(field, pe, "Field"), f => f.Code == "FIELD_IDENTITY_MISMATCH");
    }
}
