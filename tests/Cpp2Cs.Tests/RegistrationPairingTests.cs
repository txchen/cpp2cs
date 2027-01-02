using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static CilFamily RegistrationFamily(PEReader pe) => CilFamilies.Read(pe).Single(f => f.Owner.Contains("::Bind("));

    static MethodContract WithDelegateAllocations(CilFamily family)
    {
        var body = family.Bodies.Single(b => b.Identity.OwnerKey == null);
        var origins = body.Delegates.ToDictionary(d => $"call:{d.Site}", d => $"new:{d.Site:X}");
        CallSite Native(CallSite call)
        {
            if (body.Delegates.FirstOrDefault(d => d.Site == call.Site) is { } binding)
            {
                var child = family.Bodies.Single(b => b.Signature == binding.Method);
                var pointer = new FrameValue("method", $"{child.Signature} [0x{child.Identity.Token:X8}]");
                return call with { Arguments = [new(0, "receiver", "", new("receiver", binding.Constructor.Split('!')[1].Split("::")[0], Origin: origins[$"call:{call.Site}"])),
                    call.Arguments[0] with { Position = 1 }, call.Arguments[1] with { Position = 2, Value = pointer }] };
            }
            return call with { Arguments = [.. call.Arguments.Select(a => a.Value is { } value && origins.TryGetValue(value.Origin, out var origin)
                ? a with { Value = new("receiver", a.Type, Origin: origin) } : a)] };
        }
        return body with
        {
            Calls = [.. body.Calls.Select(Native)], Delegates = [],
            Fields = [.. body.Fields.Select(f => f.StoredOrigin != null && origins.TryGetValue(f.StoredOrigin, out var origin)
                ? f with { Value = origin, StoredOrigin = null } : f)]
        };
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void RegistrationPairsReorderedSiblingsByFieldOrCallSlot(OptimizationLevel mode)
    {
        CilFamily Read(string body)
        {
            using var pe = Compile($$"""
                class Sample {
                    int state;
                    System.Action first, second;
                    void Set(System.Action action) {}
                    void Reset(System.Action action) {}
                    void Bind(bool active) { if (active) { {{body}} } }
                }
                """, optimization: mode);
            return RegistrationFamily(pe);
        }
        foreach (var (left, right) in new[]
        {
            ("first = () => state++; second = () => state--;", "second = () => state--; first = () => state++;"),
            ("Set(() => state++); Reset(() => state--);", "Reset(() => state--); Set(() => state++);")
        })
        {
            var source = Read(left);
            var target = Read(right);
            var parent = WithDelegateAllocations(source);
            var children = source.Bodies.Where(b => b.Identity.OwnerKey != null).ToArray();
            Assert.Empty(GeneratedPairing.Match(source.Generated, target.Generated));
            var comparison = FamilyParity.Compare(parent, children, source.Generated, target);
            Assert.Equal(2, comparison.Pairs.Count);
            var expected = target.Bodies.Single(b => b.Identity.OwnerKey == null).Delegates;
            Assert.Equal(expected[1].Method, comparison.Pairs[children[0].Key].Signature);
            Assert.Equal(expected[0].Method, comparison.Pairs[children[1].Key].Signature);
            Assert.Empty(FamilyParity.Compare(parent, children, source.Generated, target, _ => false).Pairs);
            Assert.Empty(FamilyParity.Compare(parent with { CompleteExtent = false }, children, source.Generated, target).Pairs);
        }
        var ambiguous = Read("Set(() => state++); Set(() => state--);");
        Assert.Empty(FamilyParity.Compare(WithDelegateAllocations(ambiguous),
            [.. ambiguous.Bodies.Where(b => b.Identity.OwnerKey != null)], ambiguous.Generated, ambiguous).Pairs);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void SharedConstructorRequiresAPairedStateAndExactAllocation(OptimizationLevel mode)
    {
        using var pe = Compile("""
            class Sample {
                int state;
                void Set(System.Action action) {}
                async System.Threading.Tasks.Task Bind() {
                    Set(() => state++);
                    await System.Threading.Tasks.Task.Yield();
                }
            }
            """, optimization: mode);
        var target = RegistrationFamily(pe);
        var owner = target.Bodies.Single(b => b.Identity.OwnerKey == null);
        var state = target.Generated.Single(g => g.Kind == "state");
        var step = target.Bodies.Single(b => b.Key == state.Key);
        var child = target.Bodies.Single(b => b.Key == target.Generated.Single(g => g.Kind == "lambda").Key);
        var binding = Assert.Single(step.Delegates);
        var call = step.Calls.Single(c => c.Candidates.Single().Contains("::Set("));
        var allocate = new CallSite(128, []) { IsRuntimeHelper = true, RuntimeHelper = "helper il2cpp_object_new(System.Action)" };
        var ctor = new CallSite(146, [binding.Constructor, "Example.dll!Other::.ctor(System.Object,System.IntPtr)->System.Void"]);
        var consume = call with
        {
            Site = 151, Arguments = [call.Arguments[0], call.Arguments[1] with { Value = new("receiver", "System.Action", Origin: "new:80") }]
        };
        var source = ExpressionBody("E8000000004C8B0500000000488BD3488BC8E800000000E800000000C3") with
        {
            Key = step.Key, Identity = step.Identity, Signature = step.Signature,
            Calls = [allocate, ctor, consume],
            Usages = [new(133, new(3, 0, $"{child.Signature} [0x{child.Identity.Token:X8}]"))]
        };
        var expected = target.Generated.Select(g => g.Kind == "lambda" ? g with { Kind = "local" } : g).ToArray();
        FamilyComparison Compare(MethodContract body) => FamilyParity.Compare(owner, [body, child], expected, target);
        Assert.Equal(child.Key, Compare(source).Pairs[child.Key].Key);
        Assert.False(Compare(source with { Usages = [] }).Pairs.ContainsKey(child.Key));
        var wrong = allocate with { RuntimeHelper = "helper il2cpp_object_new(Other)" };
        Assert.False(Compare(source with { Calls = [wrong, ctor, consume] }).Pairs.ContainsKey(child.Key));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void RegistrationRequiresOnePrivateHelperAndComparesItsBody(OptimizationLevel mode)
    {
        PEReader Read(string body, string extra = "") => Compile($$"""
            class Sample {
                int state;
                void Set(System.Func<int, int, bool> test) {}
                void Reset(System.Func<int, int, bool> test) {}
                void Bind() { {{body}} }
                bool Limit(int a, int b) => a <= b;
                {{extra}}
            }
            """, optimization: mode);
        using var pe = Read("Set((a, b) => { _ = state; return a < b; });");
        var source = RegistrationFamily(pe);
        var parent = WithDelegateAllocations(source);
        var child = source.Bodies.Single(b => b.Identity.OwnerKey != null);
        FamilyComparison Match(PEReader candidate, bool claimed = false)
        {
            var target = RegistrationFamily(candidate);
            var helpers = GeneratedPairing.PrivateHelpers(candidate, [target], _ => claimed);
            return FamilyParity.Compare(parent, [child], source.Generated, target, helper: name => helpers.GetValueOrDefault(name));
        }
        using var changed = Read("Set(Limit);");
        var comparison = Match(changed);
        var body = Assert.Single(comparison.Pairs).Value;
        var method = Imported(changed).GetTypeByMetadataName("Sample")!.GetMembers().OfType<IMethodSymbol>()
            .Single(m => m.MetadataToken == body.Identity.Token);
        var native = ExpressionBody("413BD00F9CC0C3", new(Register.RDX, "System.Int32", "arg0"),
            new(Register.R8, "System.Int32", "arg1")) with { Identity = child.Identity, Key = child.Key, Signature = child.Signature };
        Assert.Single(MethodParity.Compare(native, 0, changed, method, null, Reports.Policy(null), comparison, (_, _) => false),
            f => f.Code == "COMPARE_DIRECTION_MISMATCH");
        Assert.Empty(Match(changed, claimed: true).Pairs);
        using var other = Read("Reset(Limit);");
        using var shared = Read("Set(Limit);", "void Again() => Set(Limit);");
        using var unused = Read("");
        foreach (var candidate in new[] { other, shared, unused }) Assert.Empty(Match(candidate).Pairs);
    }
}
