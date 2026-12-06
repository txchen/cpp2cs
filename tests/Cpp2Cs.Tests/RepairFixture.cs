namespace Cpp2Cs.Tests;

static class RepairFixture
{
    public static (BinarySample Sample, string Declarations) Create(int version = 27, int stride = 32, bool loop = false, bool table = false, bool renumber = false)
    {
        bool family = version == 27;
        string declarations = string.Join(" ", Enumerable.Range(0, 31).Select(n => $"public static int Read{n}({(n < 2 ? "int value" : "")}) " + (n == 0 ? "{ return Local(); static int Local() => -1; }" : "=> 0;")));
        var sample = new BinarySample(version, stride);
        sample.Word(48, 32); sample.Pointer(56, 1024);
        sample.Data(264, 0, 0, 8 << 16);
        sample.Set(19, 64, 32);
        sample.Set(19, 84, 0x02000002);
        var row = sample.Tables[5].ToArray(); sample.Tables[5].Clear();
        for (int n = 0; n < 32; n++)
        {
            sample.Tables[5].AddRange(row);
            sample.Set(5, n * stride, sample.Name(family && n == 31 ? renumber ? "<Read0>g__Local|8_0" : "<Read0>g__Local|0_0" : "Read" + n));
            sample.Set(5, (n + 1) * stride - 12, 0x06000001 + n);
            int entry = n < 2 ? n * 64 : 128 + 8 * (n - 2);
            sample.Word(1024 + 8 * n, BinarySample.Base + 4096 + (uint)entry);
            byte[] body = [0xb8, .. BinarySample.Words(n), 0xc3];
            if (n < 2)
            {
                sample.Set(5, (n + 1) * stride - 20, n);
                sample.Set(5, (n + 1) * stride - 4, 0x1ffff);
                sample.Tables[10].AddRange(BinarySample.Words(sample.Name("value"), 0x08000001 + n, 0));
                body = loop ? [0x89, 0xc8, 0x83, 0xf8, 0, 0x7e, 8, 0x83, 0xe8, 1, 0x83, 0xf8, 0, 0x7f, 0xf8, 0xc3] : [0x85, 0xc9, 0x74, 16, 0x83, 0xf9, 1, 0x74, 17, 0x83, 0xf9, 2, 0x74, 18, 0x89, 0xc8, 0x83, 0xc0, 1, 0xc3, 0xb8, 7, 0, 0, 0, 0xc3, 0xb8, 8, 0, 0, 0, 0xc3, 0xb8, 9, 0, 0, 0, 0xc3];
            }
            if (table && n < 2)
            {
                int rows = 2048 + n * 64;
                body = [0x89, 0xc8, 0x83, 0xf8, 2, 0x77, 25, 0x48, 0x8d, 0x15, .. BinarySample.Words(-0x100e - entry), 0x8b, 0x8c, 0x82, .. BinarySample.Words(8192 + rows), 0x48, 1, 0xd1, 0xff, 0xe1, 0, 0, 0, 0, 0, 0, 0xb8, 7, 0, 0, 0, 0xc3, 0xb8, 8, 0, 0, 0, 0xc3, 0xb8, 9, 0, 0, 0, 0xc3];
                sample.Data(rows, 4096 + entry + 38, 4096 + entry + 44, 4096 + entry + 38);
            }
            if (family && n == 31) sample.Set(5, (n + 1) * stride - 8, 0x93);
            if (family && n == 0) body = [0x48, 0x83, 0xec, 40, 0xe8, .. BinarySample.Words(128 + 8 * 29 - 9), 0x48, 0x83, 0xc4, 40, 0xc3];
            body.CopyTo(sample.Image, 512 + entry);
        }
        return (sample, declarations);
    }
}
