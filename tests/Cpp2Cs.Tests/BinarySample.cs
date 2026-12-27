using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Cpp2Cs.Tests;

sealed class BinarySample
{
    public const ulong Base = 0x180000000;
    public byte[] Image;
    public List<byte>[] Tables;
    public int Version;
    public int[]? SectionCounts;
    public static int Int(byte[] bytes, int p) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p));
    public static void Put(byte[] bytes, int p, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(p), value);
    public static byte[] Words(params int[] words)
    {
        var bytes = new byte[4 * words.Length];
        for (int i = 0; i < words.Length; i++)
            Put(bytes, 4 * i, words[i]);
        return bytes;
    }
    public BinarySample(int version = 27, int stride = 32)
    {
        Version = version;
        var data = Small.Metadata();
        Tables = Enumerable.Range(0, 31).Select(i => data.AsSpan(Int(data, 8 + 8 * i), Int(data, 12 + 8 * i)).ToArray().ToList()).ToArray();
        if (stride == 36)
            Tables[5].InsertRange(12, Words(0));
        Image = Small.Binary();
        Array.Resize(ref Image, 5120);
        Put(Image, 432 + 8, 4096);
        Put(Image, 432 + 16, 4096);
    }
    public byte[] Metadata()
    {
        int sectionSize = SectionCounts == null ? 8 : 12;
        int offset = 8 + sectionSize * Tables.Length;
        var data = new byte[offset + Tables.Sum(t => t.Count)];
        Put(data, 0, unchecked((int)0xFAB11BAF));
        Put(data, 4, Version);
        for (int i = 0; i < Tables.Length; i++)
        {
            int p = 8 + sectionSize * i;
            Put(data, p, offset);
            Put(data, p + 4, Tables[i].Count);
            if (SectionCounts != null) Put(data, p + 8, SectionCounts[i]);
            Tables[i].CopyTo(data, offset);
            offset += Tables[i].Count;
        }
        return data;
    }
    public void Word(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Image.AsSpan(1024 + offset), value);
    public void Pointer(int offset, int target) => Word(offset, Base + 8192 + (uint)target);
    public void Data(int offset, params int[] values) => Words(values).CopyTo(Image, 1024 + offset);
    public void Set(int table, int offset, int value)
    {
        byte[] b = Words(value);
        for (int i = 0; i < 4; i++)
            Tables[table][offset + i] = b[i];
    }
    public int Name(string name)
    {
        int index = Tables[2].Count;
        Tables[2].AddRange(Encoding.UTF8.GetBytes(name + "\0"));
        return index;
    }
    public void Generic(int stride, int offset, bool ambiguous)
    {
        Tables[14].AddRange(Words(0, 1, 0, 0, 0, 1, 1, 1));
        Tables[12].AddRange(Words(0, Name("TItem"), 65535, 0, 1, Name("TResult"), 65535, 0));
        Set(19, 24, 0);
        Set(5, Tables[5].Count - 16, 1);
        Set(5, 8, 3);
        Set(5, Tables[5].Count - 20, 0);
        Tables[5][^2] = 1;
        Tables[10].AddRange(Words(Name("items"), 0x08000001, 4));
        Word(176, 5);
        Pointer(184, 1840);
        Pointer(1840, 264);
        Pointer(1848, 368);
        Pointer(1856, 384);
        Pointer(1864, 1904);
        Pointer(1872, 1920);
        Data(1904, 1, 0, 0x1e0000);
        Pointer(1920, 1936);
        Data(1928, 0x1d0000);
        Data(1936, 0, 0, 0x130000);
        Word(16, 0);
        Word(960, 1);
        Pointer(968, 32);
        int decoy = offset == 104 ? 88 : 104;
        Word(960 - decoy, ambiguous ? 5u : 4u);
        Pointer(968 - decoy, 1200);
        Word(960 - offset, 5);
        Pointer(968 - offset, 1200);
        for (int i = 0; i < 5; i++)
            Word(1200 + i * 8, Base + 4096);
        Word(144, 2);
        Pointer(152, 640);
        Pointer(640, 672);
        Pointer(648, 688);
        Word(672, 1);
        Pointer(680, 704);
        Pointer(704, 264);
        Word(688, 1);
        Pointer(696, 712);
        Pointer(712, 368);
        Word(160, 2);
        Pointer(168, 768);
        Data(768, 0, 3, 0);
        Data(768 + stride, 1, 4, 1);
        if (stride == 16)
        {
            Data(780, -1);
            Data(796, -1);
        }
        Word(192, 2);
        Pointer(200, 800);
        Data(800, 0, 0, 1, 0, 1, -1);
        Tables[0].AddRange(Words(3, 0));
        Tables[1].AddRange([65, 0, 66]);
        Word(1280, 0x60000001);
        Word(1288, 0xa0000001);
        Word(1296, 0xc0000001);
        Word(1304, 0x100000001);
    }

    public static BinarySample NestedGeneric()
    {
        var sample = new BinarySample();
        sample.Generic(16, 88, false);
        sample.Set(19, 0, sample.Name("Outer`1"));
        sample.Set(19, 64, 0);
        sample.Set(19, 72, 1);
        sample.Tables[15].AddRange(BinarySample.Words(1));
        sample.Tables[19].AddRange(BinarySample.Words(sample.Name("Inner`1"), 0, 5, 1, 2, -1, 2, 0x182,
            0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0x02000002));
        sample.Set(20, 12, 2);
        sample.Tables[14].AddRange(BinarySample.Words(1, 2, 0, 2));
        sample.Tables[12].AddRange(BinarySample.Words(2, sample.Name("TItem"), 65535, 0, 2, sample.Name("TKey"), 65535, 1));
        sample.Set(5, 4, 1);
        sample.Tables[5][30] = 2;
        sample.Tables[10].AddRange(BinarySample.Words(sample.Name("key"), 0x08000002, 6));
        sample.Pointer(1880, 1952);
        sample.Data(1952, 1, 0, 0x120000);
        sample.Pointer(1888, 1968);
        sample.Data(1968, 3, 0, 0x130000);
        return sample;
    }

    public static void CheckDummy(BinarySample sample, Action<MetadataReader> check)
    {
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, Registrations.Find(pe, m));
            using var output = new PEReader(new MemoryStream(NativeAssembly.Emit(m.Images[0], m, runtime)));
            check(output.GetMetadataReader());
            return 0;
        });
    }

    public MethodContract Root() => Read((pe, metadata) =>
    {
        var registration = Registrations.Find(pe, metadata);
        return Slice.Extract(pe, metadata, registration, new(pe, metadata, registration), Small.Key)[0];
    });

    public T Read<T>(Func<PeImage, Metadata, T> read) => Files((pe, meta) =>
    {
        using var mapped = new MappedFile(pe);
        using var metadata = new MappedFile(meta);
        return read(new PeImage(mapped), new Metadata(metadata));
    });

    public T Files<T>(Func<string, string, T> use)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string pe = Path.Combine(dir, "image"), meta = Path.Combine(dir, "metadata");
            File.WriteAllBytes(pe, Image);
            File.WriteAllBytes(meta, Metadata());
            return use(pe, meta);
        }
        finally { Directory.Delete(dir, true); }
    }
}
