# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Exercise typed Topics with a separate Java peer and fresh group state for each case."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "tests/TopicInterop"


def run(*args, **kwargs):
    subprocess.run(args, cwd=ROOT, check=True, **kwargs)


def classpath(version, out, grpc):
    project = "GrpcFixture" if grpc else "test-server"
    prop = "coherence.version" if grpc else "revision"
    path = out / "classpath.txt"
    run(shutil.which("mvn") or "mvn", "-B", "-ntp", "-U", "-s", "tests/test-server/.mvn/settings.xml",
        "-f", f"tests/{project}/pom.xml", f"-D{prop}={version}",
        "org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath", f"-Dmdep.outputFile={path}")
    return path.read_text(encoding="utf-8").strip()


def exercise(cp, version, target, provider, work):
    supported = not version.startswith(("14.1.1-0-", "14.1.2-0-"))
    mode = "supported" if supported else "unsupported"
    print(f"Testing Topics on CE {version} {provider} {target} ({mode})", flush=True)
    work.mkdir()
    grpc = provider == "grpc"
    server = ["java", "-Xmx512m", "-Djava.net.preferIPv4Stack=true",
              "-Dcoherence.wka=127.0.0.1", "-Dcoherence.localhost=127.0.0.1",
              "-Dcoherence.cluster=DotNetTopicInterop", "-Dcoherence.clusterport=18944",
              "-Dcoherence.serializer=pof", f"-Dcoherence.grpc.enabled={str(grpc).lower()}",
              "-Dcoherence.grpc.server.address=127.0.0.1", "-Dcoherence.grpc.server.port=18946",
              "-Dcoherence.cacheconfig=server.xml", "-cp", str(FIXTURE) + os.pathsep + cp]
    server += ["TopicPeer", str(work)] if supported else ["com.tangosol.net.DefaultCacheServer"]
    log = work / "server.log"
    with log.open("wb") as output:
        member = subprocess.Popen(server, cwd=ROOT, stdout=output, stderr=subprocess.STDOUT)
    try:
        until = time.monotonic() + 90
        while member.poll() is None and time.monotonic() < until:
            text = log.read_text(errors="replace")
            ready = (work / "ready").exists() if supported else "Started DefaultCacheServer" in text
            if ready and ("GrpcAcceptor now listening" if grpc else "127.0.0.1:18945") in text:
                break
            time.sleep(.25)
        else:
            raise RuntimeError("Topic fixture failed to start")
        run("dotnet", FIXTURE / "bin/Release" / target / "TopicInterop.dll", provider, mode, work, timeout=120)
        if supported:
            if member.wait(timeout=30) or "Java verified ordered values" not in log.read_text(errors="replace"):
                raise RuntimeError("Java failed to verify durable group progress")
            print("Java verified ordered values and group commits after client close.", flush=True)
        elif member.poll() is not None:
            raise RuntimeError("Legacy member exited during the negative control")
    except BaseException:
        print(log.read_text(errors="replace"), flush=True)
        raise
    finally:
        if member.poll() is None:
            member.terminate()
            try:
                member.wait(timeout=12)
            except subprocess.TimeoutExpired:
                member.kill()
                member.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--provider", choices=("extend", "grpc"))
    parser.add_argument("--version", help="one exact version in the current matrix")
    parser.add_argument("--framework", choices=("net10.0", "net11.0"))
    args = parser.parse_args()
    releases = json.loads(os.environ.get("COHERENCE_RELEASES") or subprocess.check_output(
        [sys.executable, ROOT / "tests/scripts/coherence-releases.py"]))
    versions = [row["version"] for row in releases]
    if args.version and args.version not in versions:
        parser.error("version is outside the resolved release matrix")
    run("dotnet", "build", FIXTURE, "-c", "Release", "-m:1")
    targets = [args.framework] if args.framework else ["net10.0", "net11.0"]
    for target in targets:
        run("dotnet", FIXTURE / "bin/Release" / target / "TopicInterop.dll", "contracts", timeout=40)
    tested = 0
    for version in [args.version] if args.version else versions:
        # The cache fixture checks the absence of a published proxy on 14.1.1.
        grpc = not version.startswith("14.1.1-0-") and args.provider != "extend"
        if not grpc and args.provider == "grpc":
            continue
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory).resolve()
            cp = classpath(version, out, grpc)
            if not version.startswith(("14.1.1-0-", "14.1.2-0-")):
                run("javac", "-proc:none", "-cp", cp, "-d", out, FIXTURE / "TopicPeer.java")
                cp = str(out) + os.pathsep + cp
            for provider in [args.provider] if args.provider else ["extend", "grpc"]:
                if provider == "grpc" and not grpc:
                    continue
                for target in targets:
                    exercise(cp, version, target, provider, out / f"{provider}-{target}")
                    tested += 1
    if not tested:
        parser.error("no compatible cache proxy for the requested profile")
    print(f"Verified {tested} topic profiles.", flush=True)


if __name__ == "__main__":
    main()
