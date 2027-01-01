# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Restore provider-only applications from a temporary local feed for the live fixture."""

from pathlib import Path
import shutil
import subprocess

from nuget_feed import check_package, check_restore, stage_dependencies

ROOT = Path(__file__).resolve().parents[2]
API = "Coherence.Client"
EXTEND = "Coherence.Client.Extend"
GRPC = "Coherence.Client.Grpc"
# The gRPC provider still uses the classic POF codec during migration.
PROFILES = {
    "API": {API},
    "EXTEND": {API, EXTEND, "Coherence"},
    "GRPC": {API, GRPC, "Coherence"},
    "BOTH": {API, EXTEND, GRPC, "Coherence"},
}


def build_consumers(work):
    """Use the Release outputs already built by GrpcInterop, without a global NuGet source."""
    feed = work / "feed"
    for name in ("Coherence", API, EXTEND, GRPC):
        project = ROOT / "src" / name
        subprocess.run(["dotnet", "pack", project, "-c", "Release", "--no-build",
                        "-m:1", "-o", feed], cwd=ROOT, check=True)
        stage_dependencies(feed, project)
    versions = {name: check_package(feed, name) for name in (API, EXTEND, GRPC)}
    if len(set(versions.values())) != 1:
        raise RuntimeError(f"Client package versions disagree: {versions}")

    for profile in PROFILES:
        app = work / profile
        shutil.copytree(ROOT / "tests/ProviderConsumer", app, ignore=shutil.ignore_patterns("bin", "obj"))
        subprocess.run(["dotnet", "build", "-c", "Release", "--source", feed, "-m:1",
                        f"-p:RestorePackagesPath={work / 'cache' / profile}", f"-p:ClientProfile={profile}",
                        f"-p:ClientVersion={versions[API]}"], cwd=app, check=True)
        check_restore(app, profile, PROFILES[profile])


def exercise_consumers(work, tfm):
    """Run each public package combination outside the project-reference harness."""
    for profile in PROFILES:
        output = work / profile / "bin/Release" / tfm
        subprocess.run(["dotnet", "ProviderConsumer.dll", ROOT / "tests/GrpcInterop/extend.xml",
                        "http://127.0.0.1:18846"], cwd=output, check=True)
        print(f"Verified {profile} NuGet consumer on {tfm}", flush=True)
