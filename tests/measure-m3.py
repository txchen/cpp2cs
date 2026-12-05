"""Measure the Release verifier on macOS. Run from the solution directory."""

from hashlib import sha256
import json
import os
from pathlib import Path
import re
from statistics import median
import subprocess
from tempfile import TemporaryDirectory


test = ["dotnet", "test", "Cpp2Cs.slnx", "-c", "Release", "--no-build", "--filter"]
cli = ["dotnet", "src/Cpp2Cs/bin/Release/net11.0/Cpp2Cs.dll"]
with TemporaryDirectory() as temporary:
    root = Path(temporary)
    subprocess.run([*test, "FullyQualifiedName~ScaleTests"], check=True,
                   env={**os.environ, "CPP2CS_SCALE_FIXTURE": temporary})
    workspace = root / "work"
    options = ["--binary", root / "scale.dll", "--metadata", root / "global-metadata.dat",
               "--reference", root / "refs", "--out", workspace]
    if subprocess.run([*cli, "lift", *options]).returncode != 2:
        raise RuntimeError("Scale lift must report open methods")
    for file, expected in [(root / "scale.dll", "4f45bf29de7ba9267df2356f7ad6219556cbc789d9fa5ef77b21cc108a0298e1"),
                           (root / "global-metadata.dat", "cb5a56cfd584a29e23dc212619b2d1b6fe8fab6123d7ebff0e50c7946b4496bc"),
                           (workspace / "build/Sample.dll", "f82009a487cd76705de85913ae2e3b54da7e86315d9cebff08f3b2c83555171d")]:
        if sha256(file.read_bytes()).hexdigest() != expected:
            raise RuntimeError(file.name + " fixture digest changed")
    for label, extra, budget in [("source", [], 8), ("prebuilt", ["--assemblies", workspace / "build"], 4)]:
        samples = []
        peaks = []
        for i in range(6):
            result = subprocess.run(["/usr/bin/time", "-l", *cli, "verify", *options, *extra], capture_output=True, text=True)
            report = json.loads((workspace / "needs-review.json").read_bytes())
            if result.returncode != 2 or (report["checked"], report["passed"], len(report["items"])) != (3000, 2700, 300):
                raise RuntimeError("Scale coverage changed")
            if i:
                samples.append(float(re.search(r"([\d.]+) real", result.stderr)[1]))
                peaks.append(int(re.search(r"(\d+)\s+maximum resident set size", result.stderr)[1]))
        print(label, samples, median(samples), "seconds; peak", max(peaks), "bytes", flush=True)
        if median(samples) > budget or max(peaks) > 1024**3:
            raise RuntimeError(label + " exceeds its budget")
subprocess.run([*test, "FullyQualifiedName~RepairTests", "--logger", "console;verbosity=detailed"], check=True,
               env={**os.environ, "CPP2CS_MEASURE_REPAIR": "1"})
