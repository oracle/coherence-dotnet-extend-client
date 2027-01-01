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


def instrument_models(jars, work, app):
    # Older distributions provide PortableTypeSerializer but no bytecode generator.
    # Keep the manual hierarchy proof on every line. If the generator is available,
    # any instrumentation, source generation or Java readback failure must fail CI.
    generator = "com.tangosol.io.pof.generator.PortableTypeGenerator"
    for jar in jars.split(os.pathsep):
        with ZipFile(jar) as archive:
            if generator.replace(".", "/") + ".class" in archive.namelist():
                break
    else:
        print("No PortableTypeGenerator in this distribution. Testing manual flat and nested models.", flush=True)
        return None

    models = ROOT / "tests/PortableTypes"
    for version in ("v1", "v2"):
        classes = work / version
        classes.mkdir()
        run("javac", "-proc:none", "-cp", jars, "-d", classes, *sorted((models / version).glob("*.java")))
        run("java", "-cp", jars, generator, classes)
        run("java", "-cp", jars + os.pathsep + str(classes), "tools/portable-type/GeneratePortableTypes.java",
            "--standalone", app / f"{version}.g.cs", f"Model.{version}", "sample.Parcel")
    cp = jars + os.pathsep + str(work / "v2")
    run("javac", "-proc:none", "-cp", cp, "-d", work / "v2", models / "Interop.java")
    run("java", "-cp", cp, "sample.Interop", "write", work / "java.pof")
    return cp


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
        models = instrument_models(jars, work, app)
        run("dotnet", "build", app, "-c", "Release", "-m:1", "--source", feed,
            f"-p:RestorePackagesPath={work / 'cache'}", f"-p:PofVersion={version}")
        assets = json.loads((app / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
        if set(assets["libraries"]) != {f"Coherence.Pof/{version}"}:
            raise RuntimeError(f"Unexpected package dependencies: {list(assets['libraries'])}")

        vectors = work / "java.txt"
        run("javac", "-proc:none", "-cp", jars, "-d", work, app / "PofVectors.java", app / "PofModels.java")
        java = ("java", "-cp", str(work) + os.pathsep + jars, "PofVectors")
        run(*java, "write", vectors)
        results = []
        for tfm in FRAMEWORKS:
            result = work / f"{tfm}.txt"
            edited = work / f"{tfm}.pof"
            args = [work / "java.pof", edited] if models else []
            run("dotnet", app / "bin/Release" / tfm / "PofConsumer.dll", vectors, result, *args)
            if models:
                run("java", "-cp", models, "sample.Interop", "verify", edited)
            results.append(result)
        run(*java, "verify", *results)


if __name__ == "__main__":
    main()
