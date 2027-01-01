# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Exercise a standalone, freshly restored POF package against the Java fixture classpath."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
FRAMEWORKS = ("net10.0", "net11.0")


def run(*args):
    subprocess.run(args, cwd=ROOT, check=True)


def main():
    jars = (ROOT / "tests/test-server/target/fixture-classpath.txt").read_text().strip()
    with tempfile.TemporaryDirectory() as temp:
        work = Path(temp).resolve()
        feed = work / "feed"
        run("dotnet", "pack", "src/Coherence.Pof", "-c", "Release", "--no-build", "-m:1", "-o", feed)
        package, = feed.glob("Coherence.Pof.*.nupkg")
        version = package.stem.removeprefix("Coherence.Pof.")
        with ZipFile(package) as binaries, ZipFile(package.with_suffix(".snupkg")) as symbols:
            expected = {f"lib/{tfm}/Coherence.Pof.dll" for tfm in FRAMEWORKS}
            if {path for path in binaries.namelist() if path.endswith(".dll")} != expected:
                raise RuntimeError("Unexpected assemblies in the standalone POF package")
            binaries.getinfo("README.md")
            for tfm in FRAMEWORKS:
                base = f"lib/{tfm}/Coherence.Pof"
                binaries.getinfo(base + ".xml")
                symbols.getinfo(base + ".pdb")

        app = work / "consumer"
        shutil.copytree(ROOT / "tests/PofConsumer", app, ignore=shutil.ignore_patterns("bin", "obj"))
        run("dotnet", "build", app, "-c", "Release", "-m:1", "--source", feed,
            f"-p:RestorePackagesPath={work / 'cache'}", f"-p:PofVersion={version}")
        assets = json.loads((app / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
        if set(assets["libraries"]) != {f"Coherence.Pof/{version}"}:
            raise RuntimeError(f"Unexpected package dependencies: {list(assets['libraries'])}")

        vectors = work / "java.txt"
        run("javac", "-proc:none", "-cp", jars, "-d", work, app / "PofVectors.java")
        java = ("java", "-cp", str(work) + os.pathsep + jars, "PofVectors")
        run(*java, "write", vectors)
        results = []
        for tfm in FRAMEWORKS:
            result = work / f"{tfm}.txt"
            run("dotnet", app / "bin/Release" / tfm / "PofConsumer.dll", vectors, result)
            results.append(result)
        run(*java, "verify", *results)


if __name__ == "__main__":
    main()
