# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Check Extend's trace carriers with the Java CE OpenTelemetry implementation."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile


ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "tests/test-server"
TESTS = ROOT / "tests/Coherence.Tests/Coherence.Tests.csproj"


def main():
    resolver = ROOT / "tests/scripts/coherence-releases.py"
    releases = json.loads(os.environ.get("COHERENCE_RELEASES") or subprocess.check_output([sys.executable, resolver]))
    subprocess.run(["dotnet", "build", TESTS, "-c", "Release", "-m:1"], check=True)
    with tempfile.TemporaryDirectory() as folder:
        for row in releases[-2:]:
            version = row["version"]
            output = Path(folder) / f"{version}.txt"
            subprocess.run([
                shutil.which("mvn") or "mvn", "--batch-mode", "-q", "-U", "-s", ".mvn/settings.xml",
                "-PTracing", f"-Drevision={version}", "org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath",
                f"-Dmdep.outputFile={output}",
            ], cwd=SERVER, check=True)
            results = Path(folder) / version
            results.mkdir()
            print(f"Testing .NET and Java Extend trace propagation with CE {version}", flush=True)
            subprocess.run([
                "dotnet", "test", TESTS, "--no-build", "-c", "Release", "-m:1",
                "--filter", "FullyQualifiedName~ExtendTracingTests",
            ], check=True, env={
                **os.environ,
                "COHERENCE_TRACE_SOURCE": str(ROOT / "tests/scripts/TraceInterop.java"),
                "COHERENCE_TRACE_CLASSPATH": output.read_text().strip(),
                "COHERENCE_TRACE_RESULTS": str(results),
            })
            for tfm in ("net10.0", "net11.0"):
                frames = int((results / tfm).read_text())
                if frames < 60:
                    raise RuntimeError(f"Missing trace carriers on {tfm} with CE {version}")
                print(f"Verified {frames} traced and untraced frames on {tfm} with CE {version}", flush=True)


if __name__ == "__main__":
    main()
