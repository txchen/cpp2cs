import hashlib
import json
from http.server import BaseHTTPRequestHandler, HTTPServer
import os
from pathlib import Path
import platform
import sqlite3
import shutil
import statistics
import sys
import subprocess
import tempfile
import time
from threading import Thread
from xml.etree import ElementTree as xml
from zipfile import ZipFile


root = Path(__file__).resolve().parents[1]


def run(args, env=None):
    result = subprocess.run(args, cwd=root, capture_output=True, text=True, env=env)
    if result.returncode:
        print(result.stdout, file=sys.stderr)
        print(result.stderr, file=sys.stderr)
        result.check_returncode()
    return result.stdout


def timed(args, env):
    start = time.monotonic()
    output = run(args, env)
    return time.monotonic() - start, output.count("provider call")


def measure(work, published=None):
    fixture = work / "fixture"
    fixture.mkdir()
    run(["dotnet", "test", "-c", "Release", "--filter", "FullyQualifiedName~ModelRepairTests"], dict(os.environ, CPP2CS_MODEL_FIXTURE=str(fixture)))
    small = fixture / "small"
    project = root / "src" / "Cpp2Cs"
    suffix = ".exe" if os.name == "nt" else ""
    binary = work / ("Cpp2Cs" + suffix)
    if published:
        shutil.copy2(published, binary)
    else:
        feed = work / "feed"
        run(["dotnet", "pack", project, "-c", "Release", "-o", feed])
        with ZipFile(next(feed.glob("*.nupkg"))) as package:
            assert {"LICENSE", "THIRD-PARTY-NOTICES.txt"} <= set(package.namelist())
            assert not any(name.endswith("/Cpp2Cs.pdb") for name in package.namelist())
        config = xml.Element("configuration")
        sources = xml.SubElement(config, "packageSources")
        xml.SubElement(sources, "clear")
        xml.SubElement(sources, "add", key="local", value=str(feed))
        config_file = work / "NuGet.Config"
        xml.ElementTree(config).write(config_file)
        tool = work / "tool"
        run(["dotnet", "tool", "install", "Cpp2Cs", "--version", "0.3.0", "--tool-path", tool, "--configfile", config_file], dict(os.environ, NUGET_PACKAGES=str(work / "tool-cache")))
        print(run([tool / ("cpp2cs" + suffix), "--help"]).strip())
        config_file.unlink()
        for rid in ("osx-arm64", "linux-x64", "win-x64"):
            run(["dotnet", "publish", project, "-c", "Release", "-r", rid, "--self-contained", "true", "-p:PublishSingleFile=true", "-p:EnableCompressionInSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-o", work / rid])
            assert not (work / rid / "Cpp2Cs.pdb").exists()
            print("Published", rid)
        host = {("Darwin", "arm64"): "osx-arm64", ("Linux", "x86_64"): "linux-x64", ("Windows", "AMD64"): "win-x64"}[(platform.system(), platform.machine())]
        (work / host / binary.name).rename(binary)
    adapter = work / "adapter"
    adapter.mkdir()
    (adapter / "Adapter.csproj").write_text('''<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><PackageReference Include="Microsoft.Extensions.AI.Abstractions" Version="11.0.0" /></ItemGroup></Project>''')
    (adapter / "Adapter.cs").write_text('''using Microsoft.Extensions.AI;
public sealed class Adapter : IChatClient
{
    public static IChatClient Create() => new Adapter();
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Console.WriteLine("provider call");
        bool owner = messages.ElementAt(1).Text.Contains("generated child", StringComparison.Ordinal);
        string body = messages.Count() switch { 2 => "{ return missing; }", 4 when owner => "{ return Local(); static int Local() => 0; }", 4 => "{ return 0; }", 6 when owner => "{ return Local(); static int Local() => 31; }", 6 => "{ return @value == 0 ? 7 : @value == 1 ? 8 : @value == 2 ? 9 : @value + 1; }", _ => throw new InvalidOperationException() };
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, body)) { FinishReason = ChatFinishReason.Stop });
    }
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type type, object? key = null) => null;
    public void Dispose() { }
}''')
    run(["dotnet", "build", adapter, "-c", "Release"])
    selector = str(adapter / "bin" / "Release" / "net11.0" / "Adapter.dll") + "#Adapter"
    env = {k: v for k, v in os.environ.items() if not k.startswith("DOTNET_ROOT")}
    env.update(PATH="", DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(work / "extract"))
    for verb in ("lift", "verify"):
        run([binary, verb, "--binary", small / "small.dll", "--metadata", small / "global-metadata.dat", "--reference", small / "refs", "--dummy", small / "dummy", "--out", work / "small-work"], env)
    args = [binary, "lift", "--binary", fixture / "repair.dll", "--metadata", fixture / "global-metadata.dat", "--reference", small / "refs", "--dummy", fixture / "family" / "dummy", "--tier", "2", "--attempts", "3", "--model", "script", "--chat-client", selector]
    if published:
        assert run([binary, "--version"], env).strip() == "0.3.0"
        workspace = work / "repair-work"
        assert run([*args, "--out", workspace], env).count("provider call") == 6
        assert (workspace / "verified" / "Sample.dll").is_file()
        db = sqlite3.connect(workspace / "cache.sqlite")
        try:
            assert db.execute("SELECT count(*) FROM responses").fetchone() == (6,)
        finally:
            db.close()
        assert any(p.is_file() and "e_sqlite3" in p.name for p in (work / "extract").rglob("*"))
        print("Small, Repair and native SQLite extraction passed.")
        return
    run([tool / ("cpp2cs" + suffix), *args[1:], "--out", work / "tool-work"])
    requests = []

    class Endpoint(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def do_POST(self):
            request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            assert self.path == "/v1/chat/completions" and self.headers["Authorization"] is None
            assert request["model"] == "script"
            requests.append(len(request["messages"]))
            owner = "generated child" in request["messages"][1]["content"]
            response = {2: "{ return missing; }", 4: "{ return Local(); static int Local() => 0; }" if owner else "{ return 0; }", 6: "{ return Local(); static int Local() => 31; }" if owner else "{ return @value == 0 ? 7 : @value == 1 ? 8 : @value == 2 ? 9 : @value + 1; }"}[requests[-1]]
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(json.dumps({"choices": [{"message": {"content": response}, "finish_reason": "stop"}]}).encode())

    with HTTPServer(("127.0.0.1", 0), Endpoint) as server:
        thread = Thread(target=server.serve_forever)
        thread.start()
        try:
            host_url = f"http://127.0.0.1:{server.server_port}"
            for client in ("openai", "ollama"):
                run([*args[:-1], client, "--out", work / client], dict(env, OPENAI_BASE_URL=host_url + "/v1", OLLAMA_HOST=host_url, OPENAI_API_KEY="", http_proxy="http://127.0.0.1:1", no_proxy="", NO_PROXY=""))
        finally:
            server.shutdown()
            thread.join()
    assert requests == [2, 2, 4, 4, 6, 6] * 2
    cold, warm = [], []
    for n in range(6):
        cache = work / f"cache{n}.sqlite"
        for series, calls, label in ((cold, 6, "cold"), (warm, 0, "warm")):
            workspace = work / f"{label}{n}"
            elapsed, actual = timed([*args, "--cache", cache, "--out", workspace], env)
            assert actual == calls and (workspace / "verified" / "Sample.dll").is_file()
            series.append(elapsed)
        with sqlite3.connect(cache) as db:
            assert db.execute("SELECT count(*) FROM responses").fetchone() == (6,)
        db.close()
    assert any("sqlite" in p.name.lower() for p in (work / "extract").rglob("*"))
    print(host, "cold", cold[1:], "warm", warm[1:])
    print("Median", statistics.median(cold[1:]), statistics.median(warm[1:]))
    for file in (fixture / "repair.dll", fixture / "global-metadata.dat", fixture / "family" / "dummy" / "Sample.dll"):
        print(file.name, hashlib.sha256(file.read_bytes()).hexdigest())


if __name__ == "__main__":
    if len(sys.argv) > 2:
        sys.exit("Usage: measure-m4.py [PUBLISHED_BINARY]")
    with tempfile.TemporaryDirectory() as directory:
        measure(Path(directory), Path(sys.argv[1]).resolve() if len(sys.argv) == 2 else None)
