# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Check classic package API, configuration and binary compatibility.

Run after a Release build in a checkout with the baseline commit available.
The consumer is deliberately outside the solution and uses only NuGet packages.
"""

from pathlib import Path
import shutil
import subprocess
import tempfile
from zipfile import ZipFile

from nuget_feed import FRAMEWORKS, check_restore, package, stage_dependencies


ROOT = Path(__file__).resolve().parents[2]
BASELINE = "4fc55aab3a87d8834cd73310e4d26e258a1ded8e"
PACKAGES = ("Coherence", "Coherence.SessionStore")


def run(*command, cwd=ROOT):
    subprocess.run(command, cwd=cwd, check=True)


def project(root, name):
    return root / "src" / name / f"{name}.csproj"


def pack_baseline(work):
    archive = work / "source.zip"
    run("git", "archive", "--format=zip", "-o", archive, BASELINE, "src", "assets", "keys")
    with ZipFile(archive) as source:
        source.extractall(work)
    for name in PACKAGES:
        run("dotnet", "build", project(work, name), "-c", "Release", "-m:1",
            f"-p:PackageOutputPath={work / 'feed'}", "-v:minimal")


def validate_candidate(baseline, candidate):
    for name in PACKAGES:
        previous = package(baseline / "feed", name)
        print(f"Checking {name} against {previous.name}", flush=True)
        run("dotnet", "pack", project(ROOT, name), "-c", "Release", "--no-build", "-m:1",
            "-o", candidate / "feed", "-p:EnablePackageValidation=true",
            f"-p:PackageValidationBaselinePath={previous}",
            "-p:ApiCompatEnableRuleCannotChangeParameterName=true")


def build_consumer(work, source, profile, packages):
    # Only allow the freshly packed products and their restored dependencies.
    # Baseline and candidate often have identical versions, so isolate caches too.
    feed = work / "feed"
    versions = {}
    for name in packages:
        versions[name] = package(feed, name).stem[len(name) + 1:]
        stage_dependencies(feed, project(source, name).parent)

    app = work / profile
    shutil.copytree(ROOT / "tests/ClassicConsumer", app, ignore=shutil.ignore_patterns("bin", "obj"))
    run("dotnet", "build", app, "-c", "Release", "--source", feed, "-m:1",
        f"-p:RestorePackagesPath={work / 'cache' / profile}",
        f"-p:ClassicOnly={profile == 'Classic'}",
        f"-p:CoherenceVersion={versions['Coherence']}",
        f"-p:SessionStoreVersion={versions.get('Coherence.SessionStore', '')}")
    check_restore(app, profile, set(packages))
    return app / "bin/Release"


def test(app, *args):
    run("dotnet", "ClassicConsumer.dll", *args, cwd=app)
    return (app / "identities.txt").read_text()


def main():
    with tempfile.TemporaryDirectory() as temp:
        # MSBuild needs one canonical root for embedded resource names on macOS.
        root = Path(temp).resolve()
        baseline = root / "baseline"
        candidate = root / "candidate"
        baseline.mkdir()
        pack_baseline(baseline)
        validate_candidate(baseline, candidate)
        verify_consumer(root, baseline, candidate, "Classic", ("Coherence",))
        verify_consumer(root, baseline, candidate, "AspNet", PACKAGES)


def verify_consumer(root, baseline, candidate, profile, packages):
    old = build_consumer(baseline, baseline, profile, packages)
    new = build_consumer(candidate, ROOT, profile, packages)
    # The pinned session store cannot reload a local generic dictionary. Verify
    # this fix with both freshly compiled and pre-upgrade application binaries.
    candidate_args = ["--resume"] if profile == "AspNet" else []
    for tfm in FRAMEWORKS:
        expected = test(old / tfm)
        current = test(new / tfm, *candidate_args)
        # Leave the old executable, deps file and configuration untouched.
        backup = root / "rollback" / profile / tfm
        backup.mkdir(parents=True)
        for name in packages:
            library = old / tfm / f"{name}.dll"
            shutil.copyfile(library, backup / library.name)
            shutil.copyfile(new / tfm / library.name, library)
        upgraded = test(old / tfm, *candidate_args)
        for library in backup.glob("*.dll"):
            shutil.copyfile(library, old / tfm / library.name)
        rolled_back = test(old / tfm)
        if not expected == current == upgraded == rolled_back:
            raise RuntimeError(f"{profile} {tfm} identity mismatch\n{expected}\n{current}\n{upgraded}\n{rolled_back}")
        print(f"{profile} {tfm} fresh install, binary upgrade and rollback passed\n{expected}", flush=True)


if __name__ == "__main__":
    main()
