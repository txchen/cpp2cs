using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Cpp2Cs.Tests;

static class ProviderShim
{
    internal static string Host => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    public static int Main(string[] args)
    {
        if (args is ["hold"]) { Thread.Sleep(TimeSpan.FromSeconds(30)); return 0; }
        if (args is ["spawn"])
        {
            using var child = Process.Start(new ProcessStartInfo(Host) { ArgumentList = { typeof(ProviderShim).Assembly.Location, "hold" } });
            Console.Write("complete");
            return child == null ? 1 : 0;
        }
        if (args is ["rotate", string gate])
        {
            string auth = Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME")!, "auth.json");
            int generation = JsonDocument.Parse(File.ReadAllText(auth)).RootElement.GetProperty("generation").GetInt32();
            File.WriteAllText(auth, JsonSerializer.Serialize(new { generation = generation + 1 }));
            if (gate != "-")
            {
                File.WriteAllText(gate + ".ready", "");
                if (!SpinWait.SpinUntil(() => File.Exists(gate), TimeSpan.FromSeconds(10))) return 1;
            }
            return 0;
        }
        if (args.Length == 0) return 1;
        string path = args[0];
        if (Directory.EnumerateFileSystemEntries(".").Any() || Console.In.ReadToEnd().Length == 0) return 8;
        if (!File.Exists(path + ".reply")) return 9;
        if (!args.Skip(1).SequenceEqual(JsonSerializer.Deserialize<string[]>(File.ReadAllText(path + ".args"))!)) return 8;
        if (Path.GetFileName(path) == "codex")
        {
            string home = Environment.GetEnvironmentVariable("CODEX_HOME")!;
            if (!File.Exists(args[4]) || File.Exists(Path.Combine(home, "AGENTS.md")) || !File.Exists(Path.Combine(home, "auth.json"))) return 8;
            File.Copy(Path.Combine(home, "config.toml"), path + ".config", true);
        }
        string response = File.ReadAllText(path + ".reply");
        if (response == "wait")
        {
            using var lease = new FileStream(path + ".lock", FileMode.Create, FileAccess.Write, FileShare.None);
            File.WriteAllText(path + ".starting", Environment.CurrentDirectory);
            File.Move(path + ".starting", path + ".active");
            Thread.Sleep(TimeSpan.FromSeconds(30));
        }
        Console.Write(response);
        return 0;
    }
}
