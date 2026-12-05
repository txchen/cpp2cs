"""Measure a Release build on macOS. Run from the solution directory."""

from hashlib import sha256
import json
import os
from pathlib import Path
import re
from statistics import median
import subprocess
from tempfile import TemporaryDirectory


with TemporaryDirectory() as temporary:
    root = Path(temporary)
    dispatch = root / "dispatch"
    scale = root / "scale"
    dispatch.mkdir()
    scale.mkdir()
    subprocess.run([
        "dotnet", "test", "Cpp2Cs.slnx", "-c", "Release", "--no-build", "--filter",
        "FullyQualifiedName~DispatchWorkloadTests|FullyQualifiedName~ScaleTests",
    ], env={**os.environ, "CPP2CS_DISPATCH_FIXTURE": str(dispatch), "CPP2CS_SCALE_FIXTURE": str(scale)}, check=True)
    for path, digest in [(dispatch / "dispatch.dll", "4a749dd8b9f1c5f718c17d124baf19e2849bd9f716644b7e511e3156cf9d3ca1"),
                         (dispatch / "global-metadata.dat", "76c0ba5bb600fa75d29c0e61de61a3a2ae013bc080d58bbc5a57a23197bafff8"),
                         (scale / "scale.dll", "4f45bf29de7ba9267df2356f7ad6219556cbc789d9fa5ef77b21cc108a0298e1"),
                         (scale / "global-metadata.dat", "cb5a56cfd584a29e23dc212619b2d1b6fe8fab6123d7ebff0e50c7946b4496bc")]:
        if sha256(path.read_bytes()).hexdigest() != digest:
            raise RuntimeError(path.name + " fixture digest changed")
    for verb, fixture, budget in [("inspect", dispatch, 1), ("slice", dispatch, 1),
                                  ("scaffold", scale, 5), ("lift", scale, 15)]:
        times = []
        peaks = []
        first = None
        for run in range(6):
            options = ["--binary", fixture / (fixture.name + ".dll"), "--metadata", fixture / "global-metadata.dat", "--reference", fixture / "refs"]
            if fixture == dispatch:
                options += ["--dummy", fixture / "dummy"]
            if verb == "slice":
                options += ["--method", "Dispatch.dll!0x06000001"]
            if fixture == scale:
                workspace = root / (verb + str(run))
                options += ["--out", workspace]
            if verb == "lift":
                options += ["--tier", "0"]
            result = subprocess.run(["/usr/bin/time", "-l", "dotnet", "src/Cpp2Cs/bin/Release/net11.0/Cpp2Cs.dll", verb, *options], capture_output=True, text=True)
            if result.returncode != (2 if verb == "lift" else 0):
                raise RuntimeError(result.stderr)
            if first is None:
                first = result.stdout
            elif result.stdout != first:
                raise RuntimeError(verb + " output changed")
            if fixture == scale:
                report = json.loads((workspace / "needs-review.json").read_bytes())
                eligible = {name: int(count) for name, count in re.findall(r"(T0\w|unclassified) (\d+)/3000", result.stdout)}
                if eligible != {"T0c": 1499, "T0d": 1, "T0g": 900, "T0h": 300, "unclassified": 300}:
                    raise RuntimeError("Scale eligibility changed")
                if report["checked"] != 3000 or report["passed"] != (2700 if verb == "lift" else 0) or not (workspace / "build/Sample.dll").is_file():
                    raise RuntimeError(verb + " did not compile and check Scale")
            if run:
                times.append(float(re.search(r"([\d.]+) real", result.stderr)[1]))
                peaks.append(int(re.search(r"(\d+)\s+maximum resident set size", result.stderr)[1]))
        print(f"{verb}: {median(times):.2f} s median; {max(peaks)} bytes peak", flush=True)
        if median(times) > budget or max(peaks) > 1024**3:
            raise RuntimeError(verb + " exceeds its budget")
