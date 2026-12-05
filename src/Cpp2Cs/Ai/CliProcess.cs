using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cpp2Cs;

static partial class CliProcess
{
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int access(string path, int mode);

    [LibraryImport("libc")]
    private static partial int kill(int pid, int signal);

    [LibraryImport("libc")]
    private static partial int setsid();

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW")]
    private static partial SafeFileHandle CreateJobObject(nint attributes, nint name);

    [LibraryImport("kernel32.dll")]
    private static partial int SetInformationJobObject(SafeFileHandle job, int kind, nint info, uint size);

    [LibraryImport("kernel32.dll")]
    private static partial int AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    static unsafe SafeFileHandle CreateJob()
    {
        var job = CreateJobObject(0, 0);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION starts with two time limits and LimitFlags.
        int size = Environment.Is64BitProcess ? 144 : 112;
        Span<byte> info = stackalloc byte[size];
        info.Clear();
        BitConverter.TryWriteBytes(info[16..], 0x2000u);
        fixed (byte* pointer = info)
            if (!job.IsInvalid && SetInformationJobObject(job, 9, (nint)pointer, (uint)size) != 0) return job;
        job.Dispose();
        throw new IOException("Cannot create the CLI job.");
    }

    internal const string JobChild = "--internal-cli-job";

    internal static int RunJobChild(string[] args)
    {
        if (!OperatingSystem.IsWindows() && setsid() < 0) return 3;
        // Wait for the parent to attach the Windows job before starting a descendant.
        if (!Console.IsInputRedirected || Console.OpenStandardInput().ReadByte() != 1) return 3;
        var child = new ProcessStartInfo(args[1]) { UseShellExecute = false };
        foreach (string arg in args.Skip(2)) child.ArgumentList.Add(arg);
        using var process = Process.Start(child) ?? throw new IOException();
        process.WaitForExit();
        return process.ExitCode;
    }

    internal static async Task<string> Run(ProcessStartInfo start, string prompt, CancellationToken token)
    {
        using var job = OperatingSystem.IsWindows() ? CreateJob() : null;
        start.ArgumentList.Insert(0, start.FileName);
        start.ArgumentList.Insert(0, JobChild);
        string entry = Path.Combine(AppContext.BaseDirectory, "Cpp2Cs.dll");
        start.FileName = Environment.ProcessPath!;
        if (File.Exists(entry) && (Assembly.GetEntryAssembly() != typeof(Program).Assembly || Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)))
        {
            start.FileName = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
            start.ArgumentList.Insert(0, entry);
        }
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        try
        {
            if (job != null && AssignProcessToJobObject(job, process.SafeHandle) == 0) throw new IOException();
            process.StandardInput.BaseStream.WriteByte(1);
            process.StandardInput.BaseStream.Flush();
            using var cancel = token.Register(StopGroup);
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.WriteAsync(prompt.AsMemory(), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            StopGroup();
            await stderr.WaitAsync(token);
            string result = await stdout.WaitAsync(token);
            if (process.ExitCode != 0) throw new IOException();
            return result;
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync();
            }
            finally { StopGroup(); }
        }
        void StopGroup()
        {
            if (job != null) job.Dispose();
            else kill(-process.Id, 9);
        }
    }
}
