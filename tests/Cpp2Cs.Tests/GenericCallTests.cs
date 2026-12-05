using Xunit;

namespace Cpp2Cs.Tests;

public class GenericCallTests
{
    [Fact]
    public void ClosedCallBindsDurationAndCapturedDelegate()
    {
        var s = new BinarySample(); s.Generic(16, 88, false);
        s.Set(5, 0, s.Name("Schedule")); s.Tables[5][30] = 3;
        s.Tables[10].Clear();
        void Parameter(string name, int type) => s.Tables[10].AddRange(BinarySample.Words(s.Name(name), 0x08000001 + s.Tables[10].Count / 12, type));
        Parameter("mode", 8); Parameter("duration", 5); Parameter("callback", 6); Parameter("target", 2); Parameter("method", 10);
        void Method(string name, int owner, int parameters, int count)
        {
            int n = s.Tables[5].Count / 32;
            s.Tables[5].AddRange(BinarySample.Words(s.Name(name), owner, 11, parameters, -1, 0x06000001 + n, 0x86, 65535 | count << 16));
        }
        Method("Configure", 0, -1, 0); Method("OnFinish", 0, -1, 0); Method(".ctor", 1, 3, 2);
        s.Tables[19][64] = 3;
        void Type(string name, string ns, int self, int parent, int start, int count, int bits)
        {
            int n = s.Tables[19].Count / 88;
            s.Tables[19].AddRange(BinarySample.Words(s.Name(name), s.Name(ns), self, -1, parent, bits == 3 ? 9 : -1, -1, 1, 0, start, 0, 0, 0, 0, 0, 0, count, 0, 0, 0, bits, 0x02000001 + n));
        }
        Type("Completion", "", 6, 7, 3, 1, 0); Type("MulticastDelegate", "System", 7, 2, 4, 0, 0); Type("Mode", "", 8, 2, 4, 0, 3);
        s.Set(20, 12, 4);
        s.Word(176, 12); s.Pointer(184, 2000);
        foreach (var (n, offset) in new[] { 264, 368, 384, 1904, 1920, 2112, 2128, 2144, 2160, 2176, 2192, 2208 }.Index()) s.Pointer(2000 + 8 * n, offset);
        foreach (var (n, kind) in new[] { 12, 0x12, 0x12, 0x11, 8, 24, 1 }.Index()) s.Data(2112 + 16 * n, n is 1 or 2 or 3 ? n : 0, 0, kind << 16);
        s.Word(208, 4); s.Pointer(216, 2256); s.Word(224, 4); s.Pointer(232, 2296);
        for (int n = 0; n < 4; n++) s.Pointer(2296 + 8 * n, 2344 + 16 * n);
        s.Data(2392, 20); s.Word(48, 4); s.Pointer(56, 2464);
        int[] rvas = [0x1050, 0x1000, 0x1090, 0x1080];
        for (int n = 0; n < 4; n++) s.Word(2464 + 8 * n, BinarySample.Base + (uint)rvas[n]);
        for (int n = 0; n < 5; n++) s.Word(1200 + 8 * n, BinarySample.Base + 0x1050);
        s.Data(2600, 0x3f000000);
        List<byte> code = [0x48, 0x89, 0xcb];
        void Relative(byte[] opcode, int rva)
        {
            code.AddRange(opcode); code.AddRange(BinarySample.Words(rva - (0x1000 + code.Count + 4)));
        }
        Relative([0xe8], 0x1100);
        code.AddRange([0x48, 0x89, 0xc6, 0x48, 0x89, 0xc1, 0x48, 0x89, 0xda]);
        int pointerEnd = code.Count + 7;
        Relative([0x4c, 0x8d, 5], 0x1090); Relative([0xe8], 0x1080);
        code.AddRange([0xb9, 2, 0, 0, 0]); Relative([0xf3, 0x0f, 0x10, 0x0d], 0x2000 + 2600);
        code.AddRange([0x49, 0x89, 0xf0]); Relative([0x4c, 0x8b, 0x0d], 0x2000 + 1296); Relative([0xe8], 0x1050);
        code.Add(0xc3); code.ToArray().CopyTo(s.Image, 512);
        var body = s.Read((pe, m) => { var r = Registrations.Find(pe, m); return Slice.Extract(pe, m, r, new(pe, m, r), "Sample.dll!0x06000002")[0]; });
        var binding = Assert.Single(body.Delegates);
        Assert.Equal("this", binding.Target!.Origin);
        var call = body.Calls[^1];
        Assert.Contains("Schedule<DoubleConstReturnSample>", Assert.Single(call.Candidates));
        Assert.Equal(new[] { "System.Double", "DoubleConstReturnSample" }, call.GenericArguments);
        Assert.Equal(new[] { "2", "0.5f", binding.Method }, call.Arguments.Select(a => a.Value?.Text));
        s.Word(1296, 0);
        s.Word(2464, 0);
        s.Word(1200 + 4 * 8, BinarySample.Base + 0x1090);
        BinarySample.Put(s.Image, 512 + pointerEnd - 4, 0x1050 - (0x1000 + pointerEnd));
        var unresolved = s.Read((pe, m) => { var r = Registrations.Find(pe, m); return Slice.Extract(pe, m, r, new(pe, m, r), "Sample.dll!0x06000002")[0]; });
        Assert.DoesNotContain("Schedule<DoubleConstReturnSample>", Assert.Single(unresolved.Delegates).Method);
        var unknown = unresolved.Calls[^1];
        Assert.DoesNotContain("Schedule<DoubleConstReturnSample>", Assert.Single(unknown.Candidates));
        Assert.Empty(unknown.GenericArguments);
        Assert.Null(unknown.Result);
    }
}
