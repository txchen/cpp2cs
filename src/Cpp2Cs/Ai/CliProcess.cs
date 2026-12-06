using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Cpp2Cs;

static partial class CliProcess
{
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int access(string path, int mode);

    [LibraryImport("libc")]
    private static partial int kill(int pid, int signal);

    [LibraryImport("libc")]
    private static partial int setsid();

    internal const string SessionChild = "--internal-cli-session";

    internal static int RunSessionChild(string[] args)
    {
        if (setsid() < 0) return 3;
        var child = new ProcessStartInfo(args[1]) { UseShellExecute = false };
        foreach (string arg in args.Skip(2)) child.ArgumentList.Add(arg);
        using var process = Process.Start(child) ?? throw new IOException();
        process.WaitForExit();
        return process.ExitCode;
    }

    internal static async Task<string> Run(ProcessStartInfo start, string prompt, CancellationToken token)
    {
        start.ArgumentList.Insert(0, start.FileName);
        start.ArgumentList.Insert(0, SessionChild);
        string entry = Path.Combine(AppContext.BaseDirectory, "Cpp2Cs.dll");
        start.FileName = Environment.ProcessPath!;
        if (File.Exists(entry) && (Assembly.GetEntryAssembly() != typeof(Program).Assembly || Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)))
        {
            start.FileName = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));
            start.ArgumentList.Insert(0, entry);
        }
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        try
        {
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
        void StopGroup() => kill(-process.Id, 9);
    }
}
