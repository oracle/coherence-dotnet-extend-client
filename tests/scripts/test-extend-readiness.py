# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Check readiness across storage recovery and reconnect to an older proxy."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "tests/test-server"
CLIENT = ROOT / "tests/ExtendReadiness"


def classpath(version, folder):
    output = folder / f"{version}.txt"
    subprocess.run([
        "mvn", "--batch-mode", "-q", "-U", "-s", ".mvn/settings.xml",
        f"-Drevision={version}", "org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath",
        f"-Dmdep.outputFile={output}",
    ], cwd=SERVER, check=True)
    return output.read_text().strip()


def main():
    resolver = ROOT / "tests/scripts/coherence-releases.py"
    releases = json.loads(subprocess.check_output([sys.executable, resolver]))
    latest = next(row["version"] for row in releases if row["version"].endswith("-SNAPSHOT"))
    legacy = next(row["version"] for row in releases if row["version"].startswith("14.1.1-"))
    with tempfile.TemporaryDirectory() as work:
        paths = [classpath(version, Path(work)) for version in (latest, legacy)]
        subprocess.run(["dotnet", "build", "-c", "Release", "-m:1"], cwd=CLIENT, check=True)
        for tfm in ("net10.0", "net11.0"):
            print(f"Testing {tfm} against {latest} and {legacy}", flush=True)
            app = CLIENT / "bin/Release" / tfm / "ExtendReadiness.dll"
            subprocess.run(["dotnet", app, *paths], cwd=CLIENT, check=True)


if __name__ == "__main__":
    main()
