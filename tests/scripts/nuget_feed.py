# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Build isolated consumer feeds using the dependencies restored by the product."""

import json
from pathlib import Path
import shutil
from zipfile import ZipFile

FRAMEWORKS = ("net10.0", "net11.0")


def package(feed, name):
    # Match the exact package ID, including when one ID prefixes another.
    path, = feed.glob(f"{name}.[0-9]*.nupkg")
    return path


def stage_dependencies(feed, project, *, exclude=()):
    assets = json.loads((project / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    for lib in assets["libraries"].values():
        if lib["type"] == "package":
            path = Path(lib["path"])
            if path.parent.name in exclude:
                continue
            file = f"{path.parent.name}.{path.name}.nupkg"
            if not (feed / file).exists():
                archive = next(Path(folder) / path / file for folder in assets["packageFolders"]
                               if (Path(folder) / path / file).is_file())
                shutil.copyfile(archive, feed / file)


def check_package(feed, name):
    """Verify both targets, API docs and symbols for each new client package."""
    path = package(feed, name)
    with ZipFile(path) as binaries, ZipFile(path.with_suffix(".snupkg")) as symbols:
        expected = {f"lib/{tfm}/{name}.dll" for tfm in FRAMEWORKS}
        if {item for item in binaries.namelist() if item.endswith(".dll")} != expected:
            raise RuntimeError(f"Unexpected assemblies in {name}")
        binaries.getinfo("README.md")
        for tfm in FRAMEWORKS:
            base = f"lib/{tfm}/{name}"
            binaries.getinfo(f"{base}.xml")
            symbols.getinfo(f"{base}.pdb")
    return path.stem[len(name) + 1:]


def check_restore(app, profile, expected):
    """Check the resolved graph and the actual product assemblies copied to each target."""
    assets = json.loads((app / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    for tfm in FRAMEWORKS:
        target = assets["targets"][tfm]
        ids = {key.split("/")[0] for key in target}
        products = {name for name in ids if name.startswith("Coherence")}
        output = app / "bin/Release" / tfm
        assemblies = {file.stem for file in output.glob("Coherence*.dll")}
        if products != expected or assemblies != expected:
            raise RuntimeError(f"{profile} {tfm} expected {expected}, restored {products}, copied {assemblies}")
        if any(lib["type"] != "package" for lib in target.values()) or "Grpc.Tools" in ids:
            raise RuntimeError(f"{profile} {tfm} restored a project or private build tool")
        if "Coherence.Client.Grpc" not in expected and any(name.startswith(("Grpc.", "Google.Protobuf")) for name in ids):
            raise RuntimeError(f"{profile} {tfm} brought in gRPC dependencies")
        if profile == "API" and ids != expected:
            raise RuntimeError(f"Unexpected shared API dependencies on {tfm}: {ids}")
        print(f"{profile} {tfm} restored {sorted(products)}", flush=True)
