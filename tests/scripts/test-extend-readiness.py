# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Check readiness across storage recovery and reconnect to an older proxy."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "tests/test-server"
CLIENT = ROOT / "tests/ExtendReadiness"


def classpath(version, folder):
    output = folder / f"{version}.txt"
    subprocess.run([
        shutil.which("mvn") or "mvn", "--batch-mode", "-q", "-U", "-s", ".mvn/settings.xml",
        f"-Drevision={version}", "org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath",
        f"-Dmdep.outputFile={output}",
    ], cwd=SERVER, check=True)
    return output.read_text().strip()


def main():
    java = shutil.which("java")
    if not java:
        raise SystemExit("Java 21 is required to start the readiness fixture")
    resolver = ROOT / "tests/scripts/coherence-releases.py"
    releases = json.loads(os.environ.get("COHERENCE_RELEASES") or subprocess.check_output([sys.executable, resolver]))
    stable, snapshot = (row["version"] for row in releases[-2:])
    legacy = next(row["version"] for row in releases if row["version"].startswith("14.1.1-"))
    with tempfile.TemporaryDirectory() as work:
        older = classpath(legacy, Path(work))
        subprocess.run(["dotnet", "build", "-c", "Release", "-m:1"], cwd=CLIENT, check=True)
        for version in (stable, snapshot):
            current = classpath(version, Path(work))
            for tfm in ("net10.0", "net11.0"):
                print(f"Testing {tfm} against {version} and {legacy}", flush=True)
                app = CLIENT / "bin/Release" / tfm / "ExtendReadiness.dll"
                subprocess.run(["dotnet", app, current, older, Path(java).absolute()], cwd=CLIENT, check=True)


if __name__ == "__main__":
    main()
