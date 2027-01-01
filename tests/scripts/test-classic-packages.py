# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Check classic package API, configuration and binary compatibility.

Run after a Release build in a checkout with the baseline commit available.
The consumer is deliberately outside the solution and uses only NuGet packages.
"""

import json
from pathlib import Path
import shutil
import subprocess
import tempfile
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[2]
BASELINE = "4fc55aab3a87d8834cd73310e4d26e258a1ded8e"
PACKAGES = ("Coherence", "Coherence.SessionStore")
FRAMEWORKS = ("net10.0", "net11.0")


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


def package(feed, name):
    # Match the exact package ID, including when one ID prefixes another.
    path, = feed.glob(f"{name}.[0-9]*.nupkg")
    return path


def validate_candidate(baseline, candidate):
    for name in PACKAGES:
        previous = package(baseline / "feed", name)
        print(f"Checking {name} against {previous.name}", flush=True)
        run("dotnet", "pack", project(ROOT, name), "-c", "Release", "--no-build", "-m:1",
            "-o", candidate / "feed", "-p:EnablePackageValidation=true",
            f"-p:PackageValidationBaselinePath={previous}",
            "-p:ApiCompatEnableRuleCannotChangeParameterName=true")


def build_consumer(work, source):
    # Only allow the freshly packed products and their restored dependencies.
    # Baseline and candidate often have identical versions, so isolate caches too.
    feed = work / "feed"
    versions = {}
    for name in PACKAGES:
        versions[name] = package(feed, name).stem[len(name) + 1:]
        assets = project(source, name).parent / "obj/project.assets.json"
        restore = json.loads(assets.read_text(encoding="utf-8-sig"))
        for lib in restore["libraries"].values():
            if lib["type"] == "package":
                path = Path(lib["path"])
                file = f"{path.parent.name}.{path.name}.nupkg"
                if not (feed / file).exists():
                    archive = next(Path(folder) / path / file for folder in restore["packageFolders"]
                                   if (Path(folder) / path / file).is_file())
                    shutil.copyfile(archive, feed / file)

    app = work / "consumer"
    shutil.copytree(ROOT / "tests/ClassicConsumer", app, ignore=shutil.ignore_patterns("bin", "obj"))
    run("dotnet", "build", app, "-c", "Release", "--source", feed, "-m:1",
        f"-p:RestorePackagesPath={work / 'cache'}",
        f"-p:CoherenceVersion={versions['Coherence']}",
        f"-p:SessionStoreVersion={versions['Coherence.SessionStore']}")
    return app / "bin/Release"


def test(app):
    run("dotnet", "ClassicConsumer.dll", cwd=app)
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
        old = build_consumer(baseline, baseline)
        new = build_consumer(candidate, ROOT)
        for tfm in FRAMEWORKS:
            expected = test(old / tfm)
            current = test(new / tfm)
            # Leave the old executable, deps file and configuration untouched.
            backup = root / "rollback" / tfm
            backup.mkdir(parents=True)
            for name in PACKAGES:
                library = old / tfm / f"{name}.dll"
                shutil.copyfile(library, backup / library.name)
                shutil.copyfile(new / tfm / library.name, library)
            upgraded = test(old / tfm)
            for library in backup.glob("*.dll"):
                shutil.copyfile(library, old / tfm / library.name)
            rolled_back = test(old / tfm)
            if not expected == current == upgraded == rolled_back:
                raise RuntimeError(f"{tfm} identity mismatch\n{expected}\n{current}\n{upgraded}\n{rolled_back}")
            print(f"{tfm} fresh install, binary upgrade and rollback passed\n{expected}", flush=True)


if __name__ == "__main__":
    main()
