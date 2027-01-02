using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "CALL_ORIGIN_SWAP")]
    [InlineData(OptimizationLevel.Release, "CALL_ORIGIN_SWAP")]
    public void RequireAsymmetricParameterUses(OptimizationLevel level, string code)
    {
        using var pe = Compile("""
            class Sample {
                static int Difference(int a, int b) => a - b;
                static int Sum(int a, int b) => a + b;
                static int Before(int a, int b) => Difference(a, b);
                static int After(int a, int b) { var second = b; return Difference(second, a); }
                static int Duplicate(int a, int b) => Difference(b, b);
                static int Add(int a, int b) => Sum(a, b);
                static int Reverse(int a, int b) => Sum(b, a);
                static int Repeated(int a, int b) => Difference(b, a) + Difference(a, b);
            }
            """, optimization: level);
        Finding[] Check(string before, string after)
        {
            var (body, il) = CandidateBody(pe, after);
            return [.. ExpressionParity.OrderedArguments(CandidateBody(pe, before).Contract, body, il, pe, 0)];
        }
        Assert.Equal(code, Assert.Single(Check("Before", "After")).Code);
        foreach (string name in new[] { "Before", "Duplicate", "Repeated" }) Assert.Empty(Check("Before", name));
        Assert.Empty(Check("Add", "Reverse"));
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "VALUE_ORIGIN_PATH_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "VALUE_ORIGIN_PATH_MISMATCH")]
    public void RequireReferenceSlotAndDefiniteObject(OptimizationLevel level, string code)
    {
        using var pe = Compile("""
            class Sample {
                static void Accept(object input) { }
                static void Before() => Accept(null);
                static void After() { var provider = new object(); Accept(provider); }
                static object Create() => new object();
                static object Optional(bool empty) => empty ? null : new object();
                static void Provided() => Accept(Create());
                static void Uncertain(bool empty) => Accept(Optional(empty));
                static void Unknown(object item) => Accept(item);
                static void Choice(bool skip) => Accept(skip ? null : new object());
            }
            """, optimization: level);
        var original = CandidateBody(pe, "Before").Contract;
        var site = Assert.Single(original.Calls);
        var native = original with { Calls = [site with { Arguments = [site.Arguments[0] with { Value = new("integer", "0") }] }] };
        Finding[] Check(string name)
        {
            var (body, il) = CandidateBody(pe, name);
            return [.. ExpressionParity.OrderedArguments(native, body, il, pe, 0)];
        }
        Assert.Equal(code, Assert.Single(Check("After")).Code);
        Assert.Equal(code, Assert.Single(Check("Provided")).Code);
        foreach (string name in new[] { "Before", "Unknown", "Choice", "Uncertain" }) Assert.Empty(Check(name));
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "ARITHMETIC_OP_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "ARITHMETIC_OP_MISMATCH")]
    public void DetectOneLostVariableFactorInsideASum(OptimizationLevel level, string code)
    {
        using var pe = Compile("""
            class Sample {
                static float Same(float x, float y, float z) => z + y * x;
                static float Lost(float x, float y, float z) => x + z;
                static float Other(float x, float y, float z) => x + x;
            }
            """, optimization: level);
        var native = ExpressionBody("F30F59C1F30F58C2C3", new(Iced.Intel.Register.XMM0, "System.Single", "arg0"),
            new(Iced.Intel.Register.XMM1, "System.Single", "arg1"), new(Iced.Intel.Register.XMM2, "System.Single", "arg2"));
        Assert.Equal(code, Assert.Single(Expressions(native, pe, "Lost")).Code);
        Assert.Empty(Expressions(native, pe, "Same"));
        Assert.Empty(Expressions(native, pe, "Other"));
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "ARITHMETIC_OP_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "ARITHMETIC_OP_MISMATCH")]
    public void MatchFieldOperandsAcrossNativeAndCilSites(OptimizationLevel level, string code)
    {
        using var pe = Compile("""
            class Sample {
                float offset, rate, scale, other;
                float Same() => offset + rate * scale;
                float Lost() => offset + rate;
                float Swapped() => scale + offset;
                float Different() => other + rate;
            }
            """, optimization: level);
        var native = ExpressionBody("F30F104914F30F594918F30F104110F30F58C1C3") with
        {
            Fields = [
                new(128, "this", "rate", "System.Single", Iced.Intel.OpAccess.Read, null) { DeclaringType = "Sample" },
                new(133, "this", "scale", "System.Single", Iced.Intel.OpAccess.Read, null) { DeclaringType = "Sample" },
                new(138, "this", "offset", "System.Single", Iced.Intel.OpAccess.Read, null) { DeclaringType = "Sample" }
            ]
        };
        Assert.Equal(code, Assert.Single(Expressions(native, pe, "Lost")).Code);
        Assert.Equal(code, Assert.Single(Expressions(native, pe, "Swapped")).Code);
        Assert.Empty(Expressions(native, pe, "Same"));
        Assert.Empty(Expressions(native, pe, "Different"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void PairOnlyUnavoidableDelegateCreations(OptimizationLevel level)
    {
        CilFamily Callbacks(bool extra)
        {
            using var pe = Compile($$"""
                class Sample {
                    int x;
                    {{(extra ? "void Extra() {}" : "")}}
                    void Take(System.Func<int> action) { }
                    void Run() { Take(() => x + 1); Take(() => x + 2); }
                }
                """, optimization: level);
            return CilFamilies.Read(pe).Single(f => f.Owner.Contains("::Run("));
        }
        var source = Callbacks(false);
        var target = Callbacks(true);
        var owner = source.Bodies.Single(b => b.Identity.OwnerKey == null);
        var children = source.Bodies.Where(b => b.Identity.OwnerKey != null).ToArray();
        GeneratedPair[] Pairs(MethodContract parent) => [.. GeneratedPairing.Creations(parent, children, source.Generated, target, [])];
        Assert.Equal(2, Pairs(owner).Length);
        MethodContract WithTokens(bool invalid)
        {
            CallSite Native(CallSite call)
            {
                if (owner.Delegates.SingleOrDefault(d => d.Site == call.Site) is not { } d) return call;
                var child = children.Single(c => c.Signature == d.Method);
                uint token = invalid ? 0 : child.Identity.Token;
                var pointer = new FrameValue("method", $"{child.Signature} [0x{token:X8}]");
                return call with
                {
                    Candidates = [CalleeEquivalence.NormalizeBcl(d.Constructor)],
                    Arguments = [new(0, "receiver", "", null), call.Arguments[0], call.Arguments[1] with { Value = pointer }]
                };
            }
            return owner with { Calls = [.. owner.Calls.Select(Native)], Delegates = [] };
        }
        Assert.Equal(2, Pairs(WithTokens(false)).Length);
        Assert.Empty(Pairs(WithTokens(true)));
        Assert.Empty(Pairs(owner with { Delegates = [owner.Delegates[0]] }));
        Assert.Empty(Pairs(owner with { Flow = [] }));
        Assert.Empty(Pairs(owner with { Delegates = [owner.Delegates[0], owner.Delegates[1] with { Method = owner.Delegates[0].Method }] }));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void RejectConflictingTargetsAcrossDelegateConstructors(OptimizationLevel level)
    {
        using var pe = Compile("""
            class Sample {
                delegate int Read();
                int x;
                void Take(System.Func<int> first, Read second) { }
                void Run() => Take(() => x + 1, () => x + 2);
            }
            """, optimization: level);
        var family = CilFamilies.Read(pe).Single(f => f.Owner.Contains("::Run("));
        var owner = family.Bodies.Single(b => b.Identity.OwnerKey == null);
        var children = family.Bodies.Where(b => b.Identity.OwnerKey != null).ToArray();
        var first = owner.Delegates[0];
        var second = owner.Delegates[1];
        Assert.NotEqual(first.Constructor, second.Constructor);
        Assert.Equal(2, FamilyParity.Compare(owner, children, family.Generated, family).Pairs.Count);

        var call = owner.Calls.Single(c => c.Site == second.Site);
        var pointer = call.Arguments[1] with { Value = new("method", first.Method) };
        var repeated = call with { Arguments = [new(0, "receiver", "", null), call.Arguments[0], pointer] };
        var conflict = owner with
        {
            Delegates = [first],
            Calls = [.. owner.Calls.Select(c => c == call ? repeated : c)]
        };
        Assert.Empty(FamilyParity.Compare(conflict, children, family.Generated, family).Pairs);

        var duplicate = owner with { Delegates = [first, second with { Method = first.Method }] };
        var candidate = family with { Bodies = [duplicate, .. children] };
        Assert.Empty(FamilyParity.Compare(owner, children, family.Generated, candidate).Pairs);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void MatchEncodedFieldsOnlyOnThePairedOwner(OptimizationLevel level)
    {
        const string state = "<Run>d__4";
        const string field = "<>1__state";
        string id = Declarations.Identifier(field);
        using var pe = Compile($$"""
            class Sample {
                class {{Declarations.Identifier(state)}} {
                    int {{id}}, other;
                    int Read() => {{id}};
                    int Wrong() => other;
                }
            }
            """, optimization: level);
        Finding[] Check(string type, string method)
        {
            var source = Body(1);
            string owner = "Sample+" + type;
            return FieldParity.Compare(source with
            {
                Identity = source.Identity with { DeclaringType = owner },
                Fields = [new(128, "this", field, "System.Int32", Iced.Intel.OpAccess.Read, null) { DeclaringType = owner }]
            }, 128, pe, Token(pe, method));
        }
        Assert.Empty(Check(state, "Read"));
        Assert.Equal("FIELD_MISSING", Assert.Single(Check(state, "Wrong")).Code);
        Assert.Equal("FIELD_MISSING", Assert.Single(Check("<Run>d__7", "Read")).Code);
    }

    static IAssemblySymbol Imported(PEReader pe)
    {
        var reference = MetadataReference.CreateFromImage(pe.GetEntireImage().GetContent());
        var compilation = CSharpCompilation.Create("Reader", references: [Core, reference],
            options: Options.WithMetadataImportOptions(MetadataImportOptions.All));
        return (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(reference)!;
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void RequireCreationOfEncodedCallbackAndIterator(OptimizationLevel level)
    {
        using var original = Compile("""
            class Sample {
                public System.Func<int, int> Bind(int x) => y => x + y;
                public System.Collections.IEnumerator Run() { yield return 1; }
            }
            """, optimization: level);
        var types = Imported(original).GetTypeByMetadataName("Sample")!.GetTypeMembers();
        var members = types.SelectMany(t => t.GetMembers().OfType<IMethodSymbol>()).ToArray();
        var callback = members.Single(m => m.MetadataName.Contains(">b__"));
        var next = members.Single(m => m.MetadataName == "MoveNext");
        string display = Declarations.Identifier(callback.ContainingType.MetadataName);
        string iterator = Declarations.Identifier(next.ContainingType.MetadataName);
        string name = Declarations.Identifier(callback.MetadataName);
        Dictionary<int, IMethodSymbol> Resolve(bool active)
        {
            using var target = Compile($$"""
                class Sample {
                    class {{display}} { public int {{name}}(int y) => y; }
                    class {{iterator}} : System.Collections.Generic.IEnumerator<object> {
                        public {{iterator}}(int state) {}
                        bool global::System.Collections.IEnumerator.MoveNext() => false;
                        object global::System.Collections.Generic.IEnumerator<object>.Current => null;
                        object global::System.Collections.IEnumerator.Current => null;
                        void global::System.Collections.IEnumerator.Reset() {}
                        void global::System.IDisposable.Dispose() {}
                    }
                    {{display}} cached;
                    public System.Func<int, int> Bind(int x) => {{(active ? $"cached.{name}" : "null")}};
                    public System.Collections.IEnumerator Run() => {{(active ? $"new {iterator}(0)" : "null")}};
                }
                """, optimization: level);
            return RewrittenMembers.Resolve(members.Select(m => (m.MetadataToken,
                "Sample+" + m.ContainingType.MetadataName, m, new MethodSignature(m.MetadataName,
                    [.. m.Parameters.Select(p => DeclarationJoin.OpenName(p.Type))], DeclarationJoin.OpenName(m.ReturnType), []))),
                Imported(target), target, new Dictionary<string, string>(), []);
        }
        Assert.Equal(members.Select(m => m.MetadataToken).Order(), Resolve(true).Keys.Order());
        Assert.Empty(Resolve(false));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void RequireExternalUseOfEncodedSingleton(OptimizationLevel level)
    {
        using var original = Compile("class Sample { public System.Func<int> Run() => () => 1; }", optimization: level);
        var singleton = Imported(original).GetTypeByMetadataName("Sample+<>c")!;
        string type = Declarations.Identifier(singleton.MetadataName);
        int Paired(string expression)
        {
            using var target = Compile($$"""
                class Sample {
                    class {{type}} { public static readonly {{type}} Instance = new(); }
                    public object Use() => {{expression}};
                }
                """, optimization: level);
            return RewrittenMembers.Resolve(singleton.Constructors.Select(m =>
                (m.MetadataToken, "Sample+<>c", m, new MethodSignature(m.MetadataName, [], "System.Void", []))),
                Imported(target), target, new Dictionary<string, string>(), []).Count;
        }
        Assert.Equal(0, Paired("null"));
        Assert.Equal(2, Paired($"{type}.Instance"));
        Assert.Equal(2, Paired($"new {type}()"));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void PreserveInterfaceInstantiationAndRejectCompetingSuffixes(OptimizationLevel level)
    {
        const string prefix = "namespace N { interface I<T> { void Read(); } ";
        using var originalPe = Compile(prefix + "class Sample : I<int> { void I<int>.Read() {} public void Run() {} } }", optimization: level);
        var original = Imported(originalPe);
        var source = original.GetTypeByMetadataName("N.Sample")!.GetMembers().OfType<IMethodSymbol>()
            .Where(m => !m.IsImplicitlyDeclared && m.MethodKind != MethodKind.Constructor).ToArray();
        Dictionary<int, IMethodSymbol> Resolve(string type, string extra = "")
        {
            using var target = Compile(prefix + $$"""
                class Sample : I<{{type}}> {
                    void global::N.I<{{type}}>.Read() {}
                    public void Run__metadata_ab12() {}
                    {{extra}}
                } }
                """, optimization: level);
            return RewrittenMembers.Resolve(source.Select(m => (m.MetadataToken, "N.Sample", m,
                new MethodSignature(m.MetadataName, [], "System.Void", []))), Imported(target), target, new Dictionary<string, string>(), []);
        }
        Assert.Equal(2, Resolve("int").Count);
        Assert.Empty(Resolve("string", "public void Run__metadata_23() {}"));
        Assert.Empty(Resolve("string", "public void Run() {}"));
    }
}
