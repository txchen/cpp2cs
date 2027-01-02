using Iced.Intel;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "COMPARE_DIRECTION_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "COMPARE_DIRECTION_MISMATCH")]
    public void CallBoundaryMatchesSelectedFieldAndOrderedArm(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                float limit, other;
                static float Read() => 3f;
                static void Save() {}
                void Strict() { float n = limit; if (Read() < n) Save(); }
                void Same() { float n = limit; if (n >= Read()) Save(); }
                void Unordered() { float n = limit; if (!(Read() >= n)) Save(); }
                void Different() { float n = other; if (Read() < n) Save(); }
                void Bypass() { float n = limit; if (Read() < n || other > 0) Save(); }
                void Range() { float n = limit; if (n < 0) n = 1; if (Read() < n) Save(); }
                void Open() { float n = limit; if (n <= 0) n = 1; if (Read() < n) Save(); }
            }
            """, optimization: mode);
        MethodContract Source(string bytes) => WithCalls(pe, "Strict", bytes + "E8000000000F2FF07205E800000000C3") with
        {
            Fields = [new(128, "this", "limit", "System.Single", OpAccess.Read, null) { DeclaringType = "Sample" }]
        };
        var native = Source("F30F107110");
        Assert.Single(ComparePayload(native, pe, "Strict"), f => f.Code == code);
        foreach (var method in new[] { "Same", "Unordered", "Different", "Range", "Bypass" })
            Assert.DoesNotContain(ComparePayload(native, pe, method), f => f.Code == code);
        var selected = Source("F30F1049100F57C00F2FC872050F28F1EB030F57F6");
        Assert.Single(ComparePayload(selected, pe, "Range"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(selected, pe, "Strict"), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(selected, pe, "Open"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "EFFECT_ORDER_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "EFFECT_ORDER_MISMATCH")]
    public void DelegateClearNeedsTheSameCapturedFieldAndProvedZero(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                System.Action callback, another;
                void First() { var f = callback; callback = null; f?.Invoke(); }
                void Same() { if (callback != null) { callback(); callback = null; } }
                void Different() { var f = callback; another = null; f?.Invoke(); }
                void Reload() { callback = null; callback?.Invoke(); }
                void Unrelated(bool active) { var f = callback; callback = null; if (active) f(); }
            }
            """, optimization: mode);
        MethodContract Source(string setup)
        {
            var body = WithCalls(pe, "First", setup + "488BD9488B4B104885C9740B33D2E80000000048897B10C3");
            var call = body.Calls.Single();
            return body with
            {
                Calls = [call with { Candidates = [call.Candidates[0], "Example.dll!Listener::Invoke()->System.Void"], Arguments = [] }],
                Fields = [new(call.Site - 11, "this", "callback", "System.Action", OpAccess.Read, null) { DeclaringType = "Sample" },
                    new(call.Site + 5, "this", "callback", "System.Action", OpAccess.Write, null) { DeclaringType = "Sample" }]
            };
        }
        var native = Source("33FF");
        Assert.Single(ComparePayload(native, pe, "First"), f => f.Code == code);
        foreach (var name in new[] { "Same", "Different", "Reload", "Unrelated" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(Source(""), pe, "First"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "EFFECT_ORDER_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "EFFECT_ORDER_MISMATCH")]
    public void ResultStoreMustReachTheSameConsumer(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                object owner;
                static Sample Create() => new Sample();
                static void Publish(Sample value) {}
                static void Lost() { var x = Create(); if (x != null) Publish(x); }
                static void Kept() { var x = Create(); if (x != null) { x.owner = null; Publish(x); } }
                static void Inverted() { var x = Create(); if (x == null) Publish(x); }
                static void Other(Sample y) { var x = Create(); if (x != null) Publish(y); }
                static void ViaHelper() { var x = Create(); if (x != null) { Prepare(x); Publish(x); } }
                static void Prepare(Sample x) { x.owner = null; }
            }
            """, optimization: mode);
        MethodContract Source(string move) => WithCalls(pe, "Lost", "E800000000488BD84885C0740C48897B10" + move + "E800000000C3") with
        {
            Fields = [new(141, "result:80", "owner", "System.Object", OpAccess.Write, null) { DeclaringType = "Sample" }]
        };
        var native = Source("488BCB");
        Assert.Single(ComparePayload(native, pe, "Lost"), f => f.Code == code);
        foreach (var name in new[] { "Kept", "Other", "ViaHelper", "Inverted" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
        Assert.DoesNotContain(ComparePayload(Source("488BCE"), pe, "Lost"), f => f.Code == code);
    }

    [CatalogTheory]
    [InlineData(OptimizationLevel.Debug, "EFFECT_ORDER_MISMATCH")]
    [InlineData(OptimizationLevel.Release, "EFFECT_ORDER_MISMATCH")]
    public void GuardedOrderNeedsAnExclusiveEffectAndNoReturnPath(OptimizationLevel mode, string code)
    {
        using var pe = Compile("""
            class Sample {
                static int state;
                static bool Ready() => state > 0;
                static void Update() { state++; }
                static void Notify() { state *= 2; }
                static void Same() { if (Ready()) Update(); Notify(); }
                static void Moved() { Notify(); if (Ready()) Update(); }
                static void Opposite() { Notify(); if (!Ready()) Update(); }
                static void Shared() { Notify(); if (Ready()) {} Update(); }
            }
            """, optimization: mode);
        var native = WithCalls(pe, "Same", "E80000000084C07405E800000000E800000000C3");
        native = native with { Predicates = [new(135, null, Mnemonic.Je, 142, 137, native.Flow[0].Edges)
            { BoolCall = native.Calls[0].Candidates[0] }] };
        Assert.Single(ComparePayload(native, pe, "Moved"), f => f.Code == code);
        var loop = WithCalls(pe, "Same", "E80000000084C07405E800000000E800000000EBEB");
        Assert.DoesNotContain(ComparePayload(loop with { Predicates = native.Predicates }, pe, "Moved"), f => f.Code == code);
        foreach (var name in new[] { "Same", "Opposite", "Shared" })
            Assert.DoesNotContain(ComparePayload(native, pe, name), f => f.Code == code);
    }
}
