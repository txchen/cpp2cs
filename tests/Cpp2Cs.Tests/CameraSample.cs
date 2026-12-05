namespace Cpp2Cs.Tests;

static class CameraSample
{
    public static MethodContract Read()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Camera"));
        sample.Set(5, 0, sample.Name("Run"));
        sample.Set(5, 8, 3);
        var method = sample.Tables[5].ToArray();
        sample.Tables[5].AddRange(method); sample.Tables[5].AddRange(method);
        sample.Set(5, 32, sample.Name("Active")); sample.Set(5, 40, 4); sample.Set(5, 52, 0x06000002);
        sample.Set(5, 64, sample.Name("Apply")); sample.Set(5, 76, 0); sample.Set(5, 84, 0x06000003); sample.Tables[5][94] = 5;
        int[] formals = [0, 0, 5, 0, 4];
        for (int i = 0; i < formals.Length; i++) sample.Tables[10].AddRange(BinarySample.Words(sample.Name("p" + i), 0x08000001 + i, formals[i]));
        sample.Tables[19].AddRange(sample.Tables[19].ToArray()); sample.Tables[19][64] = 3;
        sample.Set(19, 88, sample.Name("Mode")); sample.Set(19, 96, 5); sample.Set(19, 108, 0); sample.Set(19, 124, 3); sample.Tables[19][152] = 0; sample.Set(19, 168, 3); sample.Set(19, 172, 0x02000002);
        sample.Set(20, 12, 2);
        sample.Word(176, 6); sample.Pointer(184, 800);
        foreach (var (n, offset) in new[] {264,368,384,900,920,940}.Index()) sample.Pointer(800 + 8*n, offset);
        sample.Data(272, 8 << 16); sample.Data(900, 0, 0, 1 << 16); sample.Data(920, 0, 0, 2 << 16); sample.Data(940, 1, 0, 0x11 << 16);
        sample.Word(208, 2); sample.Pointer(216, 1024); sample.Word(224, 2); sample.Pointer(232, 1056); sample.Pointer(1056, 1088); sample.Pointer(1064, 1104); sample.Data(1104, 20);
        sample.Word(48, 3); sample.Pointer(56, 1504);
        foreach (var (n, offset) in new[] {0,256,288}.Index()) sample.Word(1504 + 8*n, BinarySample.Base + 4096 + (uint)offset);
        List<byte> code = [0x48,0x83,0xec,0x28];
        void Call(int offset) { code.Add(0xe8); code.AddRange(BinarySample.Words(offset - code.Count - 4)); }
        void Apply(byte mode, byte keep)
        {
            code.AddRange([0x31,0xc9,0x31,0xd2,0x41,0xb8,mode,0,0,0,0x45,0x31,0xc9,0xc6,0x44,0x24,0x20,keep]); Call(288);
        }
        Call(256); code.AddRange([0x84,0xc0,0x74,0]); int branch = code.Count - 1;
        Apply(0,1); code.AddRange([0xeb,0]); int end = code.Count - 1;
        code[branch] = (byte)(code.Count - branch - 1); Apply(1,0); code[end] = (byte)(code.Count - end - 1);
        code.AddRange([0x48,0x83,0xc4,0x28,0xc3]); code.ToArray().CopyTo(sample.Image, 512);
        sample.Image[768] = sample.Image[800] = 0xc3;
        return sample.Root();
    }
}
