using System.Reflection.Metadata.Ecma335;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void MatchOnlyInterchangeableScalarMathOverloadsAndUnclaimedSites()
    {
        using var pe = Compile("""
            using System;
            using UnityEngine;
            namespace UnityEngine {
                static class Mathf {
                    public static int Min(int a, int b) => a < b ? a : b;
                    public static int Min(params int[] values) => values[0];
                    public static int Max(int a, int b) => a > b ? a : b;
                    public static float Max(float a, float b) => a > b ? a : b;
                    public static int Abs(int x) => x < 0 ? -x : x;
                    public static float Abs(float x) => x < 0 ? -x : x;
                    public static int Clamp(int x, int lo, int hi) => x < lo ? lo : x > hi ? hi : x;
                    public static float Round(float x) => x;
                    public static int FloorToInt(float x) => (int)x;
                    public static int CeilToInt(float x) => (int)x;
                }
            }
            class Sample {
                int a = 1, b = 2;
                int GetLimit() => b;
                int UFields() => Mathf.Min(a, a);
                int BFields() => Math.Min(a, a);
                int BLimit() => Math.Min(a, GetLimit());
                int UFieldAbs() => Mathf.Abs(a) + b;
                int BFieldAbs() => Math.Abs(b) + a;
                int UResult() => Mathf.Abs(GetLimit());
                int BResult() => Math.Abs(GetLimit());
                static int UMin(int x) => Mathf.Min(3, x);
                static int BMin(int x) => Math.Min(x, 3);
                static int Changed(int x) => Math.Min(x, 4);
                static int ArrayMin(int[] xs) => Mathf.Min(xs);
                static int Twice(int x) => Mathf.Min(3, x) + Mathf.Min(3, x);
                static int Mixed(int x) => Mathf.Min(3, x) + Math.Min(3, x);
                static int UMax(int x) => Mathf.Max(x, 3);
                static int BMax(int x) => Math.Max(x, 3);
                static long Wide(long x) => Math.Max(x, 3);
                static int Product(int x) => 3 * x;
                static float UFloat(float x) => Mathf.Max(x, 3f);
                static float BFloat(float x) => Math.Max(x, 3f);
                static float UKnown() => Mathf.Max(3f, 4f);
                static float BKnown() => Math.Max(3f, 4f);
                static float UZero() => Mathf.Max(-0f, 0f);
                static float BZero() => Math.Max(-0f, 0f);
                static int UAbs(int x) => Mathf.Abs(x);
                static int BAbs(int x) => Math.Abs(x);
                static float USingle(float x) => Mathf.Abs(x);
                static float BSingle(float x) => Math.Abs(x);
                static int UClamp(int x) => Mathf.Clamp(x, 0, 3);
                static int BClamp(int x) => Math.Clamp(x, 0, 3);
                static int UReversed(int x) => Mathf.Clamp(x, 3, 0);
                static int BReversed(int x) => Math.Clamp(x, 3, 0);
                static int UUnknown(int x, int y) => Mathf.Clamp(x, y, 3);
                static int BUnknown(int x, int y) => Math.Clamp(x, y, 3);
                static decimal Away(decimal x) => Math.Round(x, 0, MidpointRounding.AwayFromZero);
                static decimal Even(decimal x) => Math.Round(x);
                static float URound(float x) => Mathf.Round(x);
                static double BRound(float x) => Math.Round(x);
                static int UFloor(float x) => Mathf.FloorToInt(x);
                static int BFloor(float x) => (int)Math.Floor(x);
                static int UCeil(float x) => Mathf.CeilToInt(x);
                static int BCeil(float x) => (int)Math.Ceiling(x);
            }
            """, "UnityEngine.CoreModule");
        void Check(string original, string candidate, bool missing)
        {
            var body = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, original) & 0xffffff));
            var findings = IlCalls.Compare(body, 0, pe, Token(pe, candidate));
            Assert.True(missing == findings.Any(f => f.Code == "CALLEE_MISSING"), $"{original} -> {candidate}");
        }
        foreach (string suffix in new[] { "Min", "Max", "Abs", "Single", "Known", "Clamp" })
        {
            Check("U" + suffix, "B" + suffix, false);
            Check("B" + suffix, "U" + suffix, false);
        }
        foreach (string suffix in new[] { "Float", "Zero", "Reversed", "Unknown", "Round", "Floor", "Ceil" })
            Check("U" + suffix, "B" + suffix, true);
        foreach (string name in new[] { "ArrayMin", "Twice", "Mixed", "UMax" }) Check(name, "BMin", true);
        Check("UFields", "BFields", false);
        Check("UFields", "BLimit", true);
        Check("UFieldAbs", "BFieldAbs", true);
        Check("UResult", "BResult", true);
        Check("UMin", "Changed", true);
        Check("UMax", "Wide", true);
        Check("UMax", "Product", true);
        Check("UFloat", "BMax", true);
        Check("UAbs", "BSingle", true);
        Check("Away", "Even", true);
        Check("Away", "URound", true);
    }
}
