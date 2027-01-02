# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Shared Java models and loopback server for project and package-only consumers."""

from contextlib import contextmanager
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "tests/GrpcFixture"
MODELS = ROOT / "tests/PortableTypes"


def run(*args):
    subprocess.run(args, cwd=ROOT, check=True)


def classpath(version, out, *, proxy):
    dependencies = out / "classpath.txt"
    project = FIXTURE if proxy else ROOT / "tests/test-server"
    prop = "coherence.version" if proxy else "revision"
    run(shutil.which("mvn") or "mvn", "-B", "-ntp", "-U", "-s", "tests/test-server/.mvn/settings.xml",
        "-f", project / "pom.xml", f"-D{prop}={version}",
        "org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath",
        f"-Dmdep.outputFile={dependencies}")
    return dependencies.read_text(encoding="utf-8").strip()


def prepare(version, out):
    jars = classpath(version, out, proxy=True)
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
    return cp


@contextmanager
def server(cp, out, protocol, settings=()):
    settings = list(settings)
    if protocol is not None:
        settings.append("-Dcoherence.pof.config=grpc-pof-config.xml")
    java = [
        "java", "-Xmx512m", "-Djava.net.preferIPv4Stack=true", "-Dcoherence.localhost=127.0.0.1",
        "-Dcoherence.wka=127.0.0.1", "-Dcoherence.cluster=DotNetGrpcFixture", "-Dcoherence.clusterport=18844",
        "-Dcoherence.serializer=pof", "-Dcoherence.grpc.enabled=true", "-Dcoherence.grpc.server.address=127.0.0.1",
        "-Dcoherence.grpc.server.port=18846", "-Dcoherence.cacheconfig=grpc-cache-config.xml",
        *settings, "-cp", str(FIXTURE) + os.pathsep + cp,
        "com.tangosol.net.DefaultCacheServer",
    ]
    log = out / "server.log"
    with log.open("wb") as output:
        server = subprocess.Popen(java, cwd=ROOT, stdout=output, stderr=subprocess.STDOUT)
    try:
        deadline = time.monotonic() + 90
        while server.poll() is None and time.monotonic() < deadline:
            text = log.read_text(errors="replace")
            listening = any("GrpcAcceptor now listening" in line and "18846" in line for line in text.splitlines())
            if protocol is None:
                if listening:
                    raise RuntimeError("Unexpected gRPC proxy on the core-only server")
                if "Started DefaultCacheServer" in text and "127.0.0.1:18845" in text:
                    break
            elif listening:
                break
            time.sleep(1)
        else:
            raise RuntimeError("Coherence did not start the expected proxy services")

        yield log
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
