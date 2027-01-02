# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Restore provider-only applications from a temporary local feed for the live fixture."""

from pathlib import Path
from zipfile import ZipFile
import shutil
import subprocess

from nuget_feed import check_package, check_restore, package, stage_dependencies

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


def build_consumers(work, standalone, source=ROOT, baseline=None):
    """Pack existing Release outputs, isolating the feed and restore cache per build."""
    feed = work / "feed"
    for name in ("Coherence", POF, API, EXTEND, GRPC):
        project = source / "src" / name
        options = []
        if baseline and name != "Coherence":
            options = ["-p:EnablePackageValidation=true", "-p:ApiCompatEnableRuleCannotChangeParameterName=true",
                       f"-p:PackageValidationBaselinePath={package(baseline / 'feed', name)}"]
        subprocess.run(["dotnet", "pack", project, "-c", "Release", "--no-build",
                        "-m:1", "-o", feed, *options], cwd=source, check=True)
        stage_dependencies(feed, project)
    restore_providers(work, standalone, source)


def restore_providers(work, standalone, source=ROOT):
    """Build applications from an already populated feed without repacking its products."""
    feed = work / "feed"
    versions = {name: check_package(feed, name) for name in (POF, API, EXTEND, GRPC)}
    if len(set(versions.values())) != 1:
        raise RuntimeError(f"Client package versions disagree: {versions}")

    for profile in PROFILES:
        app = work / profile
        shutil.copytree(source / "tests/ProviderConsumer", app, ignore=shutil.ignore_patterns("bin", "obj"))
        if profile == "GRPC":
            shutil.copyfile(standalone, app / standalone.name)
        subprocess.run(["dotnet", "build", "-c", "Release", "--source", feed, "-m:1",
                        f"-p:RestorePackagesPath={work / 'cache' / profile}", f"-p:ClientProfile={profile}",
                        f"-p:ClientVersion={versions[API]}"], cwd=app, check=True)
        check_restore(app, profile, PROFILES[profile])


def build_baseline(work, standalone):
    """Build the pre-#61 preview and its applications once from a pinned source revision."""
    revision = "c16a06a8e6103dd84e0e00d2ff9aff4e8333da19"
    source = work / "source"
    source.mkdir(parents=True)
    archive = work / "baseline.zip"
    subprocess.run(["git", "archive", "--format=zip", "-o", archive, revision,
                    "src", "assets", "keys", "tests/ProviderConsumer"], cwd=ROOT, check=True)
    with ZipFile(archive) as files:
        files.extractall(source)
    for provider in (EXTEND, GRPC):
        subprocess.run(["dotnet", "build", source / "src" / provider, "-c", "Release", "-m:1"],
                       cwd=source, check=True)
    build_consumers(work, standalone, source)


def run_consumer(output, profile, java_parcel, edited):
    args = [java_parcel, edited] if profile == "GRPC" else []
    subprocess.run(["dotnet", "ProviderConsumer.dll", ROOT / "tests/GrpcInterop/extend.xml",
                    "http://127.0.0.1:18846", *args], cwd=output, check=True)


def check_upgrade(output, previous, profile, java_parcel, edited):
    """Run the original executable with each library set. Never recompile or change its deps file."""
    probe = edited.with_suffix(".probe.pof")

    def exercise(stage):
        probe.unlink(missing_ok=True)
        run_consumer(previous, profile, java_parcel, probe)
        if profile == "GRPC" and probe.read_bytes() != edited.read_bytes():
            raise RuntimeError(f"{stage} changed the standalone Java parcel")

    exercise("Baseline")
    # Keep the old app and third-party dependencies in place. The two feeds can
    # have identical preview versions, so replace only the actual product DLLs.
    backup = previous / "rollback"
    backup.mkdir(exist_ok=True)
    try:
        for name in sorted(PROFILES[profile]):
            dll = f"{name}.dll"
            shutil.copyfile(previous / dll, backup / dll)
            shutil.copyfile(output / dll, previous / dll)
        exercise("Upgrade")
    finally:
        for original in backup.glob("*.dll"):
            original.replace(previous / original.name)
    exercise("Rollback")


def exercise_consumers(work, tfm, java_parcel, edited, baseline=None):
    """Run each public package combination outside the project-reference harness."""
    for profile in PROFILES:
        relative = Path(profile) / "bin/Release" / tfm
        output = work / relative
        run_consumer(output, profile, java_parcel, edited)
        print(f"Verified {profile} NuGet consumer on {tfm}", flush=True)
        if baseline:
            check_upgrade(output, baseline / relative, profile, java_parcel, edited)
            print(f"Verified {profile} preview binary upgrade and rollback on {tfm}", flush=True)
