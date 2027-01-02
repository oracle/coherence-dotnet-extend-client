# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Run classic Extend, typed Extend and gRPC against one Java cache."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from urllib.request import urlopen
from xml.etree import ElementTree

from grpc_fixture import ROOT, classpath, prepare, run, server
from provider_packages import build_baseline, build_consumers, exercise_consumers

CLIENT = ROOT / "tests/GrpcInterop"
MIGRATION = ROOT / "samples/OrderMigration"


def check_proxy_versions(versions):
    # A download or startup failure must never count as an unsupported release.
    metadata = ("https://repo.maven.apache.org/maven2/com/oracle/coherence/ce/"
                "coherence-grpc-proxy/maven-metadata.xml")
    with urlopen(metadata, timeout=20) as response:
        published = {item.text for item in ElementTree.parse(response).findall("./versioning/versions/version")}
    for version in versions:
        if version.endswith("-SNAPSHOT"):
            continue
        expected = not version.startswith("14.1.1-0-")
        if (version in published) != expected:
            raise RuntimeError(f"Unexpected coherence-grpc-proxy availability for {version}, "
                               "review the gRPC matrix")


def exercise(cp, out, protocol, *, tls=False, consumers=None, baseline=None):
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
    with server(cp, out, protocol, settings):
        for tfm in ("net10.0", "net11.0"):
            app = client / tfm / "GrpcInterop.dll"
            print(f"Checking {tfm} against {out.name}", flush=True)
            if protocol is None:
                run("dotnet", app, "no-grpc-proxy")
            elif tls:
                run("dotnet", app, "tls", out)
            else:
                run("dotnet", MIGRATION / "bin/Release" / tfm / "OrderMigration.dll",
                    CLIENT / "extend.xml", "http://127.0.0.1:18846")
                result = out / f"{tfm}.pof"
                run("dotnet", app, out / "java.pof", result, str(protocol))
                run("java", "-cp", cp, "sample.Interop", "verify", result)
                edited = out / f"standalone-{tfm}.pof"
                exercise_consumers(consumers, tfm, out / "java.pof", edited, baseline)
                run("java", "-cp", cp, "sample.Interop", "verify", edited)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check-upgrades", action="store_true", help="also test the pinned preview applications")
    args = parser.parse_args()
    resolver = ROOT / "tests/scripts/coherence-releases.py"
    releases = json.loads(os.environ.get("COHERENCE_RELEASES") or subprocess.check_output([sys.executable, resolver]))
    versions = [row["version"] for row in releases]
    check_proxy_versions(versions)
    with tempfile.TemporaryDirectory() as work:
        consumers = Path(work).resolve() / "consumers"
        baseline = consumers.with_name("baseline") if args.check_upgrades else None
        # Build the shared package consumers once against the active YY.MM model.
        for index, version in enumerate(versions[-2:] + versions[:-2]):
            out = Path(work) / version
            out.mkdir()
            if version.startswith("14.1.1-0-"):
                print(f"No published gRPC proxy for CE {version}, verifying live Extend control", flush=True)
                exercise(classpath(version, out, proxy=False), out, None)
                continue
            protocol = 1 if version.startswith(("14.1.2-0-", "15.1.1-0-")) else 2
            print(f"Testing CacheService on Coherence CE {version}", flush=True)
            cp = prepare(version, out)
            run("dotnet", "build", CLIENT, "-c", "Release", "-m:1", f"-p:GeneratedModels={out}")
            if index == 0:
                run("dotnet", "build", MIGRATION, "-c", "Release", "-m:1")
                if baseline:
                    build_baseline(baseline, out / "Standalone.g.cs")
                build_consumers(consumers, out / "Standalone.g.cs", baseline=baseline)
            exercise(cp, out, protocol, consumers=consumers, baseline=baseline)
            exercise(cp, out, protocol, tls=True)


if __name__ == "__main__":
    main()
