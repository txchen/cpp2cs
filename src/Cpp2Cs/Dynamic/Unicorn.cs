using System.Runtime.InteropServices;

namespace Cpp2Cs;

sealed unsafe class Unicorn : IDisposable
{
    const string Install = "Install Unicorn 2 (brew install unicorn on macOS) or set --unicorn PATH to its shared library.";
    readonly nint library;
    internal readonly delegate* unmanaged[Cdecl]<int, int, nint*, int> Open;
    internal readonly delegate* unmanaged[Cdecl]<nint, int> Close;
    internal readonly delegate* unmanaged[Cdecl]<nint, ulong, ulong, uint, int> Map;
    internal readonly delegate* unmanaged[Cdecl]<nint, ulong, void*, ulong, int> Read;
    internal readonly delegate* unmanaged[Cdecl]<nint, ulong, void*, ulong, int> Write;
    internal readonly delegate* unmanaged[Cdecl]<nint, int, void*, int> ReadRegister;
    internal readonly delegate* unmanaged[Cdecl]<nint, int, void*, int> WriteRegister;
    internal readonly delegate* unmanaged[Cdecl]<nint, ulong, ulong, ulong, nuint, int> Start;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint*, int, nint, nint, ulong, ulong, int> Hook;
    internal readonly delegate* unmanaged[Cdecl]<nint, int> Stop;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint*, int> Allocate;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, int> Save;
    internal readonly delegate* unmanaged[Cdecl]<nint, nint, int> Restore;
    internal readonly delegate* unmanaged[Cdecl]<nint, int> Free;
    readonly delegate* unmanaged[Cdecl]<int, nint> errorText;

    static string[] Names(string? path)
    {
        path ??= Environment.GetEnvironmentVariable("CPP2CS_UNICORN_LIBRARY");
        if (path != null) return string.IsNullOrWhiteSpace(path) ? [] : [path];
        if (OperatingSystem.IsWindows()) return ["unicorn.dll"];
        if (!OperatingSystem.IsMacOS()) return ["libunicorn.so.2", "libunicorn.so"];
        return [.. from prefix in new[] { "", "/opt/homebrew/lib/", "/usr/local/lib/" }
                   from name in new[] { "libunicorn.2.dylib", "libunicorn.dylib" }
                   select prefix + name];
    }

    public Unicorn(string? path)
    {
        foreach (string name in Names(path))
            if (NativeLibrary.TryLoad(name, out library)) break;
        if (library == 0) throw new InvalidDataException("Cannot load libunicorn. " + Install);
        nint Export(string name) => NativeLibrary.GetExport(library, name);
        try
        {
            var version = (delegate* unmanaged[Cdecl]<uint*, uint*, uint>)Export("uc_version");
            uint major, minor;
            version(&major, &minor);
            if (major != 2) throw new InvalidDataException(Install);
            Open = (delegate* unmanaged[Cdecl]<int, int, nint*, int>)Export("uc_open");
            Close = (delegate* unmanaged[Cdecl]<nint, int>)Export("uc_close");
            Map = (delegate* unmanaged[Cdecl]<nint, ulong, ulong, uint, int>)Export("uc_mem_map");
            Read = (delegate* unmanaged[Cdecl]<nint, ulong, void*, ulong, int>)Export("uc_mem_read");
            Write = (delegate* unmanaged[Cdecl]<nint, ulong, void*, ulong, int>)Export("uc_mem_write");
            ReadRegister = (delegate* unmanaged[Cdecl]<nint, int, void*, int>)Export("uc_reg_read");
            WriteRegister = (delegate* unmanaged[Cdecl]<nint, int, void*, int>)Export("uc_reg_write");
            Start = (delegate* unmanaged[Cdecl]<nint, ulong, ulong, ulong, nuint, int>)Export("uc_emu_start");
            Hook = (delegate* unmanaged[Cdecl]<nint, nint*, int, nint, nint, ulong, ulong, int>)Export("uc_hook_add");
            Stop = (delegate* unmanaged[Cdecl]<nint, int>)Export("uc_emu_stop");
            Allocate = (delegate* unmanaged[Cdecl]<nint, nint*, int>)Export("uc_context_alloc");
            Save = (delegate* unmanaged[Cdecl]<nint, nint, int>)Export("uc_context_save");
            Restore = (delegate* unmanaged[Cdecl]<nint, nint, int>)Export("uc_context_restore");
            Free = (delegate* unmanaged[Cdecl]<nint, int>)Export("uc_context_free");
            errorText = (delegate* unmanaged[Cdecl]<int, nint>)Export("uc_strerror");
        }
        catch (Exception ex)
        {
            Dispose();
            throw new InvalidDataException("Incompatible libunicorn. " + Install, ex);
        }
    }

    public void Check(int error)
    {
        if (error != 0) throw new InvalidOperationException("Unicorn: " + Marshal.PtrToStringUTF8(errorText(error)));
    }

    public void Dispose() => NativeLibrary.Free(library);
}
