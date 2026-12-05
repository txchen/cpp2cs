"""Run after the Release build. Pass the native Codex 0.166.0 executable."""

import base64
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Thread
from urllib.parse import parse_qs, urlsplit


root = Path(__file__).resolve().parents[1]


def jwt(exp):
    def part(value):
        return base64.urlsafe_b64encode(json.dumps(value).encode()).rstrip(b"=").decode()
    return part({"alg": "none"}) + "." + part({"exp": exp, "sub": "fixture"}) + ".fixture"


def completion(request, number):
    owner = "generated child" in json.dumps(request["input"])
    code = "{ return Local(); static int Local() => 31; }" if owner else "{ return @value == 0 ? 7 : @value == 1 ? 8 : @value == 2 ? 9 : @value + 1; }"
    part = {"type": "output_text", "text": json.dumps({"code": code}), "annotations": []}
    item = {"id": f"msg_{number}", "type": "message", "role": "assistant", "status": "completed", "content": [part]}
    response = {"id": f"resp_{number}", "object": "response", "model": request["model"], "status": "completed", "output": [item]}
    events = [("response.created", {"response": dict(response, status="in_progress", output=[])}),
              ("response.output_item.added", {"output_index": 0, "item": dict(item, status="in_progress", content=[])}),
              ("response.output_text.delta", {"output_index": 0, "item_id": item["id"], "content_index": 0, "delta": part["text"]}),
              ("response.output_item.done", {"output_index": 0, "item": item}),
              ("response.completed", {"response": response})]
    return "".join(f"event: {kind}\ndata: {json.dumps(dict(data, type=kind, sequence_number=i))}\n\n" for i, (kind, data) in enumerate(events)).encode()


def check(work, codex):
    assert subprocess.check_output([codex, "--version"], text=True).strip() == "codex-cli 0.166.0"
    version = subprocess.check_output(["dotnet", "--version"], cwd=root, text=True).strip()
    sdk = next(line.split(" [", 1)[1][:-1] for line in subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines() if line.startswith(version + " ["))
    dotnet = Path(sdk).parent / ("dotnet.exe" if os.name == "nt" else "dotnet")
    fixture = work / "fixture"
    fixture.mkdir()
    subprocess.run(["dotnet", "test", "-c", "Release", "--no-build", "--filter", "FullyQualifiedName~RecoverTwoBodies"],
                   cwd=root, env=dict(os.environ, CPP2CS_MODEL_FIXTURE=str(fixture)), check=True)
    checkout = work / "checkout"
    subprocess.run(["git", "init", "--quiet", checkout], check=True)
    (checkout / "AGENTS.md").write_text("ANCESTOR_MARKER_719")
    temp = checkout / "tmp"
    temp.mkdir()
    home = work / "profile"
    skill = home / ".agents/skills/fixture"
    skill.mkdir(parents=True)
    (skill / "SKILL.md").write_text("---\nname: fixture\ndescription: SKILL_MARKER_719\n---\nSynthetic skill.")
    settings = home / ".codex"
    settings.mkdir()
    (settings / "AGENTS.md").write_text("INSTRUCTION_MARKER_719")
    auth = settings / "auth.json"
    expired = json.dumps({"auth_mode": "chatgpt", "last_refresh": "2000-01-01T00:00:00Z", "tokens": {
        "id_token": jwt(1), "access_token": jwt(1), "account_id": "fixture", "refresh_token": "initial"}})
    concurrent = json.dumps({"OPENAI_API_KEY": "concurrent-fixture"})
    auth.write_text(expired)
    refreshes = []
    requests = []
    conflict = False

    class Endpoint(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *args):
            pass

        def do_GET(self):
            self.send_error(426 if self.headers.get("Upgrade") else 404)

        def do_POST(self):
            data = self.rfile.read(int(self.headers["Content-Length"]))
            if self.headers.get("Content-Encoding") == "zstd":
                data = subprocess.check_output(["zstd", "-dq"], input=data)
            request = json.loads(data)
            url = urlsplit(self.path)
            if url.path == "/oauth/token":
                refreshes.append(request["refresh_token"])
                if conflict:
                    auth.write_text(concurrent)
                self.send_response(200)
                self.send_header("Connection", "close")
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(json.dumps({"access_token": jwt(4102444800), "refresh_token": "rotated"}).encode())
            elif url.path in ("/configured/responses", "/v1/responses"):
                requests.append((request, url, self.headers))
                if url.path == "/configured/responses" and self.headers.get("Authorization") != "Bearer " + jwt(4102444800):
                    self.send_error(401)
                    return
                body = completion(request, len(requests))
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            else:
                self.send_error(404)

    with ThreadingHTTPServer(("127.0.0.1", 0), Endpoint) as server:
        base = f"http://127.0.0.1:{server.server_port}"
        default = f'model = "configured-model"\nopenai_base_url = "{base}/configured"\nchatgpt_base_url = "{base}/backend"\n'
        env = {k: os.environ[k] for k in ("SystemRoot", "TEMP", "TMP", "DOTNET_ROOT") if k in os.environ}
        env.update(PATH=str(codex.parent) + os.pathsep + os.defpath, HOME=str(home), USERPROFILE=str(home), CODEX_HOME=str(settings), FIXTURE_REGION="test-region",
                   TMPDIR=str(temp), TEMP=str(temp), TMP=str(temp),
                   CODEX_REFRESH_TOKEN_URL_OVERRIDE=base + "/oauth/token", HTTPS_PROXY=base, HTTP_PROXY=base, NO_PROXY="127.0.0.1")

        def lift(name, config, *options):
            (settings / "config.toml").write_text(config)
            return subprocess.run([dotnet, root / "src/Cpp2Cs/bin/Release/net11.0/Cpp2Cs.dll", "lift",
                                   "--binary", fixture / "repair.dll", "--metadata", fixture / "global-metadata.dat", "--reference", fixture / "small/refs",
                                   "--dummy", fixture / "family/dummy", "--out", work / name, "--tier", "2", "--chat-client", "codex", *options],
                                  cwd=work, env=env, timeout=60, text=True, capture_output=True)

        thread = Thread(target=server.serve_forever)
        thread.start()
        try:
            result = lift("default", default)
            assert result.returncode == 0, result.stderr
            assert (work / "default/verified/Sample.dll").is_file()
            assert refreshes == ["initial"] and json.loads(auth.read_text())["tokens"]["refresh_token"] == "rotated"
            assert requests and all(url.path == "/configured/responses" for _, url, _ in requests)
            first = len(requests)
            custom = f'''model = "configured-model"
model_provider = "local"
[model_providers.local]
name = "Local"
base_url = "{base}/v1"
wire_api = "responses"
query_params = {{ deployment = "test-deployment" }}
http_headers = {{ X-Workspace = "test-workspace" }}
[model_providers.local.env_http_headers]
X-Region = "FIXTURE_REGION"
'''
            cache = work / "route-cache.sqlite"
            result = lift("custom", custom, "--cache", cache)
            assert result.returncode == 0, result.stderr
            assert (work / "custom/verified/Sample.dll").is_file() and len(requests) > first
            for _, url, headers in requests[first:]:
                assert url.path == "/v1/responses" and parse_qs(url.query) == {"deployment": ["test-deployment"]}
                assert headers.get("X-Workspace") == "test-workspace" and headers.get("X-Region") == "test-region"
            count = len(requests)
            result = lift("same-route", custom, "--cache", cache)
            assert result.returncode == 0 and len(requests) == count, result.stderr
            for name, region in (("changed-route", "other-test-region"), ("absent-route", None), ("literal-route", "<unset>")):
                if region is None:
                    del env["FIXTURE_REGION"]
                else:
                    env["FIXTURE_REGION"] = region
                count = len(requests)
                result = lift(name, custom, "--cache", cache)
                assert result.returncode == 0 and len(requests) > count, result.stderr
                assert all(url.path == "/v1/responses" and headers.get("X-Region") == region for _, url, headers in requests[count:])
            assert b"test-region" not in cache.read_bytes()
            conflict = True
            auth.write_text(expired)
            result = lift("conflict", default, "--method", "Sample.dll!0x06000001")
            assert result.returncode == 3 and "Codex auth.json changed during refresh" in result.stderr, result.stderr
            assert not any(secret in result.stderr for secret in ("concurrent-fixture", "rotated", str(work)))
            assert not (work / "conflict/cache.sqlite").exists() and not (work / "conflict/verified").exists()
            assert auth.read_text() == concurrent
            saved, = settings.glob("auth-recovery-*.json")
            assert json.loads(saved.read_text())["tokens"]["refresh_token"] == "rotated"
            if os.name != "nt":
                assert stat.S_IMODE(saved.stat().st_mode) == 0o600
        finally:
            server.shutdown()
            thread.join()
    for request, _, _ in requests:
        assert request["model"] == "configured-model" and not request.get("tools"), (request["model"], [t.get("name", t["type"]) for t in request.get("tools", [])])
        assert all(marker not in json.dumps(request) for marker in ("SKILL_MARKER_719", "INSTRUCTION_MARKER_719", "ANCESTOR_MARKER_719"))
    assert not list(settings.glob(".cpp2cs-*"))
    print("Whole-workspace publication, provider routing, skill isolation and login recovery passed.")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("Usage: check-codex.py NATIVE_CODEX_EXECUTABLE")
    with TemporaryDirectory() as directory:
        check(Path(directory), Path(sys.argv[1]).resolve())
