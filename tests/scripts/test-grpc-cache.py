# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Run classic Extend, typed Extend and gRPC against one Java cache."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

from provider_packages import build_baseline, build_consumers, exercise_consumers

ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "tests/GrpcFixture"
MODELS = ROOT / "tests/PortableTypes"
CLIENT = ROOT / "tests/GrpcInterop"
MIGRATION = ROOT / "samples/OrderMigration"


def run(*args):
    subprocess.run(args, cwd=ROOT, check=True)


def prepare(version, out):
    dependencies = out / "classpath.txt"
    run(shutil.which("mvn") or "mvn", "-B", "-ntp", "-U", "-s", "tests/test-server/.mvn/settings.xml",
        "-f", FIXTURE / "pom.xml", f"-Dcoherence.version={version}",
        "org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath",
        f"-Dmdep.outputFile={dependencies}")
    jars = dependencies.read_text(encoding="utf-8").strip()
    for model in ("v1", "v2"):
        classes = out / model
        classes.mkdir()
        run("javac", "-proc:none", "-cp", jars, "-d", classes, *sorted((MODELS / model).glob("*.java")))
        run("java", "-cp", jars, "com.tangosol.io.pof.generator.PortableTypeGenerator", classes)

    run("java", "-cp", jars + os.pathsep + str(out / "v1"),
        "tools/portable-type/GeneratePortableTypes.java", out / "Models.g.cs", "Model", "sample.Parcel")
    run("java", "-cp", jars + os.pathsep + str(out / "v1"),
        "tools/portable-type/GeneratePortableTypes.java", "--standalone",
        out / "Standalone.g.cs", "ParcelModel", "sample.Parcel")
    cp = jars + os.pathsep + str(out / "v2")
    run("javac", "-proc:none", "-cp", cp, "-d", out / "v2", MODELS / "Interop.java")
    run("java", "-cp", cp, "sample.Interop", "write", out / "java.pof")
    run("dotnet", "build", CLIENT, "-c", "Release", "-m:1", f"-p:GeneratedModels={out}")
    return cp


def exercise(cp, out, tls, consumers, baseline=None):
    client = CLIENT / "bin/Release"
    settings = []
    if tls:
        run("dotnet", client / "net10.0/GrpcInterop.dll", "certificates", out)
        settings = [
            "-Dcoherence.grpc.server.socketprovider=tls-files",
            f"-Dcoherence.security.key={(out / 'server-key.pem').as_uri()}",
            f"-Dcoherence.security.cert={(out / 'server.pem').as_uri()}",
            f"-Dcoherence.security.ca.cert={(out / 'ca.pem').as_uri()}",
        ]
    java = [
        "java", "-Xmx512m", "-Djava.net.preferIPv4Stack=true", "-Dcoherence.localhost=127.0.0.1",
        "-Dcoherence.wka=127.0.0.1", "-Dcoherence.cluster=DotNetGrpcFixture", "-Dcoherence.clusterport=18844",
        "-Dcoherence.serializer=pof", "-Dcoherence.grpc.enabled=true", "-Dcoherence.grpc.server.address=127.0.0.1",
        "-Dcoherence.grpc.server.port=18846", "-Dcoherence.cacheconfig=grpc-cache-config.xml",
        "-Dcoherence.pof.config=grpc-pof-config.xml", *settings, "-cp", str(FIXTURE) + os.pathsep + cp,
        "com.tangosol.net.DefaultCacheServer",
    ]
    log = out / "server.log"
    with log.open("wb") as output:
        server = subprocess.Popen(java, cwd=ROOT, stdout=output, stderr=subprocess.STDOUT)
    try:
        deadline = time.monotonic() + 90
        while server.poll() is None and time.monotonic() < deadline:
            if any("GrpcAcceptor now listening" in line and "18846" in line
                   for line in log.read_text(errors="replace").splitlines()):
                break
            time.sleep(1)
        else:
            raise RuntimeError("Coherence gRPC proxy did not start on 18846")

        for tfm in ("net10.0", "net11.0"):
            app = client / tfm / "GrpcInterop.dll"
            if tls:
                run("dotnet", app, "tls", out)
            else:
                run("dotnet", MIGRATION / "bin/Release" / tfm / "OrderMigration.dll",
                    CLIENT / "extend.xml", "http://127.0.0.1:18846")
                result = out / f"{tfm}.pof"
                run("dotnet", app, out / "java.pof", result)
                run("java", "-cp", cp, "sample.Interop", "verify", result)
                edited = out / f"standalone-{tfm}.pof"
                exercise_consumers(consumers, tfm, out / "java.pof", edited, baseline)
                run("java", "-cp", cp, "sample.Interop", "verify", edited)
    except BaseException:
        print(log.read_text(errors="replace"), file=sys.stderr)
        raise
    finally:
        if server.poll() is None:
            server.terminate()
            try:
                server.wait(timeout=15)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check-upgrades", action="store_true", help="also test the pinned preview applications")
    args = parser.parse_args()
    resolver = ROOT / "tests/scripts/coherence-releases.py"
    releases = json.loads(os.environ.get("COHERENCE_RELEASES") or subprocess.check_output([sys.executable, resolver]))
    # The shared resolver ends with the active YY.MM release and mainline.
    stable, snapshot = (row["version"] for row in releases[-2:])
    with tempfile.TemporaryDirectory() as work:
        consumers = Path(work).resolve() / "consumers"
        baseline = consumers.with_name("baseline") if args.check_upgrades else None
        for index, version in enumerate((stable, snapshot)):
            print(f"Testing CacheService on Coherence CE {version}", flush=True)
            out = Path(work) / str(index)
            out.mkdir()
            cp = prepare(version, out)
            if index == 0:
                run("dotnet", "build", MIGRATION, "-c", "Release", "-m:1")
                if baseline:
                    build_baseline(baseline, out / "Standalone.g.cs")
                build_consumers(consumers, out / "Standalone.g.cs", baseline=baseline)
            exercise(cp, out, tls=False, consumers=consumers, baseline=baseline)
            exercise(cp, out, tls=True, consumers=consumers)


if __name__ == "__main__":
    main()
