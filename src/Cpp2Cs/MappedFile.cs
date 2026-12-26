using System.IO.MemoryMappedFiles;

namespace Cpp2Cs;

sealed unsafe class MappedFile : IDisposable
{
    readonly MemoryMappedFile mapping;
    readonly MemoryMappedViewAccessor view;
    byte* pointer;
    public int Length { get; }
    public ReadOnlySpan<byte> Bytes => new(pointer, Length);

    public MappedFile(string path, bool snapshot = false)
    {
        using var file = File.OpenRead(path);
        if (file.Length is 0 or > int.MaxValue)
            throw new InvalidDataException("Unsupported input size.");
        Length = (int)file.Length;
        mapping = snapshot ? MemoryMappedFile.CreateNew(null, Length) : MemoryMappedFile.CreateFromFile(
            file,
            null,
            0,
            MemoryMappedFileAccess.Read,
            HandleInheritability.None,
            true
        );
        if (snapshot)
        {
            using var copy = mapping.CreateViewStream(0, Length, MemoryMappedFileAccess.Write);
            file.CopyTo(copy);
            if (copy.Position != Length) throw new IOException("The input size changed.");
        }
        view = mapping.CreateViewAccessor(0, Length, MemoryMappedFileAccess.Read);
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        pointer += view.PointerOffset;
    }

    public void Dispose()
    {
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        mapping.Dispose();
    }
}
