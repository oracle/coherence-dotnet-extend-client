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
POF = "Coherence.Pof"
PROFILES = {
    "API": {POF, API},
    "EXTEND": {POF, API, EXTEND, "Coherence"},
    "GRPC": {POF, API, GRPC},
    "BOTH": {POF, API, EXTEND, GRPC, "Coherence"},
}


def build_consumers(work, standalone):
    """Use the Release outputs already built by GrpcInterop, without a global NuGet source."""
    feed = work / "feed"
    for name in ("Coherence", POF, API, EXTEND, GRPC):
        project = ROOT / "src" / name
        subprocess.run(["dotnet", "pack", project, "-c", "Release", "--no-build",
                        "-m:1", "-o", feed], cwd=ROOT, check=True)
        stage_dependencies(feed, project)
    versions = {name: check_package(feed, name) for name in (POF, API, EXTEND, GRPC)}
    if len(set(versions.values())) != 1:
        raise RuntimeError(f"Client package versions disagree: {versions}")

    for profile in PROFILES:
        app = work / profile
        shutil.copytree(ROOT / "tests/ProviderConsumer", app, ignore=shutil.ignore_patterns("bin", "obj"))
        if profile == "GRPC":
            shutil.copyfile(standalone, app / standalone.name)
        subprocess.run(["dotnet", "build", "-c", "Release", "--source", feed, "-m:1",
                        f"-p:RestorePackagesPath={work / 'cache' / profile}", f"-p:ClientProfile={profile}",
                        f"-p:ClientVersion={versions[API]}"], cwd=app, check=True)
        check_restore(app, profile, PROFILES[profile])


def exercise_consumers(work, tfm, java_parcel, edited):
    """Run each public package combination outside the project-reference harness."""
    for profile in PROFILES:
        output = work / profile / "bin/Release" / tfm
        args = [java_parcel, edited] if profile == "GRPC" else []
        subprocess.run(["dotnet", "ProviderConsumer.dll", ROOT / "tests/GrpcInterop/extend.xml",
                        "http://127.0.0.1:18846", *args], cwd=output, check=True)
        print(f"Verified {profile} NuGet consumer on {tfm}", flush=True)
