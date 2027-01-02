# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Exercise prebuilt NuGet packages. This command never packs, signs or publishes them."""

import argparse
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import uuid
from zipfile import ZipFile

from classic_packages import restore_classic, run_classic
from grpc_fixture import ROOT, prepare, run, server
from nuget_feed import FRAMEWORKS, package, stage_dependencies
from package_evidence import CLASSIC, PREVIOUS, PRODUCTS, digest, identity, published, stage_inputs
from provider_packages import PROFILES, restore_providers, exercise_consumers
from qualification_controls import check_rejections


def dependencies(work, products):
    """Only the warm-up restore can reach NuGet.org. Coherence IDs stay local throughout."""
    feed = work / "feed"
    refs = "\n".join(f'<PackageReference Include="{name}" Version="[{info["version"]}]" />'
                     for name, info in products.items())
    project = work / "Dependencies.csproj"
    project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFrameworks>{';'.join(FRAMEWORKS)}</TargetFrameworks></PropertyGroup>
  <ItemGroup>{refs}</ItemGroup>
</Project>""", encoding="utf-8")
    config = work / "NuGet.Config"
    config.write_text("""<configuration>
  <packageSources>
    <clear />
    <add key="products" value="feed" />
    <add key="external" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="products"><package pattern="Coherence" /><package pattern="Coherence.*" /></packageSource>
    <packageSource key="external"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>""", encoding="utf-8")
    run("dotnet", "restore", project, "--configfile", config, "--packages", work / "warm")
    stage_dependencies(feed, work, exclude={name.lower() for name in products})
    config.unlink()


def check_outputs(work, profile, names, published_assets=False):
    assets = json.loads((work / profile / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    result = {}
    for tfm in FRAMEWORKS:
        app = work / profile / "bin/Release" / tfm
        for name in names:
            with ZipFile(package(work / "feed", name)) as archive:
                target = "net8.0" if published_assets else tfm
                if archive.read(f"lib/{target}/{name}.dll") != (app / (name + ".dll")).read_bytes():
                    raise ValueError(f"{profile} {tfm} did not copy the selected {name} assembly")
        result[tfm] = sorted(assets["targets"][tfm])
    return result


def runtime_files(app):
    return {p.name: digest(p) for p in app.glob("*.dll") if p.name != "ClassicConsumer.dll"}


def install(app, source):
    # Replace the resolved runtime set. The app, deps.json, runtimeconfig and XML stay fixed.
    libs = runtime_files(source)
    for name in runtime_files(app).keys() - libs.keys():
        (app / name).unlink()
    for name in libs:
        shutil.copyfile(source / name, app / name)
    if runtime_files(app) != libs:
        raise RuntimeError("Runtime file set changed during installation")
    return libs


def check_dll_only(app, current):
    # Characterize the legacy single-file procedure separately. Do not hide unrelated errors.
    shutil.copyfile(current / "Coherence.dll", app / "Coherence.dll")
    result = subprocess.run(["dotnet", "ClassicConsumer.dll"], cwd=app, encoding="utf-8", errors="replace",
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90)
    if result.returncode:
        match = re.search(r"System.IO.FileNotFoundException: [^\n]*?(Microsoft.Extensions.Configuration"
                          r"(?:\.\w+)*, Version=\d+\.\d+\.\d+\.\d+)", result.stdout)
        if not match:
            raise RuntimeError(result.stdout)
        return "Missing " + match[1]
    return "Loaded"


def transition(work, profile, tfm, previous, current, products):
    app = work / (profile + "-" + tfm)
    shutil.copytree(previous, app)
    handoff = work / ("session-" + tfm)
    session_id = uuid.uuid4().hex
    details = {"stages": []}
    if profile == "AspNet":
        handoff.mkdir()
    else:
        diagnostic = work / ("diagnostic-" + tfm)
        shutil.copytree(previous, diagnostic)
        details["dllOnly"] = check_dll_only(diagnostic, current)
        print(f"Diagnostic {tfm} Coherence.dll only: {details['dllOnly']}", flush=True)

    def fixed():
        return {f.name: digest(f) for f in app.iterdir() if f.is_file() and
                (f.suffix != ".dll" or f.name == "ClassicConsumer.dll") and f.name != "identities.txt"}

    details["application"] = fixed()
    names = CLASSIC if profile == "AspNet" else CLASSIC[:1]
    for i, stage in enumerate(("published", "upgrade", "rollback")):
        libs = install(app, current if i == 1 else previous)
        expected = [products[n]["targets"][tfm]["identity"] if i == 1 else identity(n, PREVIOUS)
                    for n in names]
        args = ["--resume"] if profile == "AspNet" and i == 1 else []
        if run_classic(app, *args).splitlines() != expected:
            raise ValueError(f"{profile} {tfm} {stage} loaded the wrong assemblies")
        record = dict(stage=stage, runtime=libs, identities=expected)
        if profile == "AspNet":
            loaded = run_classic(app, "--handoff", handoff, session_id, str(i))
            if loaded.splitlines() != expected:
                raise ValueError("Session handoff loaded the wrong assemblies")
            record["session"] = digest(handoff / f"{i + 1}.pof")
        if fixed() != details["application"]:
            raise ValueError("The original consumer or its configuration changed")
        details["stages"].append(record)
    print(f"{profile} {tfm} published upgrade and rollback passed", flush=True)
    return details


def qualify(args, work, report):
    old, new = work / "old", work / "new"
    for directory in (old, new):
        (directory / "feed").mkdir(parents=True)
    approval = None
    if args.approval:
        approval = json.loads(args.approval.read_text(encoding="utf-8-sig"))
        report["approval"] = {k: approval[k] for k in ("build", "policy", "verificationRecord")}
    run("dotnet", "build", ROOT / "tests/PackageInspector", "-c", "Release", "-m:1")
    products = stage_inputs(args.preview or args.candidate, new / "feed", approval)
    report["inputs"] = products
    report["published"] = published(old / "feed", args.baseline)
    report["noPublishedBaseline"] = sorted(set(PRODUCTS) - set(CLASSIC))
    if args.preview:
        report["rejected"] = check_rejections(work, products)
    dependencies(old, report["published"])
    dependencies(new, products)
    restores = report["restores"] = {}
    upgrades = report["upgrades"] = {}
    for profile, names in (("Classic", CLASSIC[:1]), ("AspNet", CLASSIC)):
        previous = restore_classic(old, profile, names)
        current = restore_classic(new, profile, names)
        check_outputs(old, profile, names, published_assets=True)
        restores[profile] = check_outputs(new, profile, names)
        for tfm in FRAMEWORKS:
            extra = ["--resume"] if profile == "AspNet" else []
            loaded = run_classic(current / tfm, *extra)
            if loaded.splitlines() != [products[n]["targets"][tfm]["identity"] for n in names]:
                raise RuntimeError(f"Unexpected fresh {profile} identities on {tfm}")
            upgrades[f"{profile}-{tfm}"] = transition(work, profile, tfm, previous / tfm, current / tfm, products)

    servers = report["servers"] = []
    resolver = ROOT / "tests/scripts/coherence-releases.py"
    releases = json.loads(os.environ.get("COHERENCE_RELEASES") or subprocess.check_output([sys.executable, resolver]))
    # Same model and order as the interoperability suite. 14.1.1 has no gRPC proxy.
    for row in releases[-2:] + releases[:-2]:
        version = row["version"]
        if version.startswith("14.1.1-0-"):
            continue
        out = work / version
        out.mkdir()
        cp = prepare(version, out)
        if not servers:
            restore_providers(new, out / "Standalone.g.cs")
            for profile, names in PROFILES.items():
                restores[profile] = check_outputs(new, profile, names)
        protocol = 1 if version.startswith(("14.1.2-0-", "15.1.1-0-")) else 2
        with server(cp, out, protocol) as log:
            details = dict(version=version, javaReadback=[])
            for tfm in FRAMEWORKS:
                result = out / f"consumer-{tfm}.pof"
                exercise_consumers(new, tfm, out / "java.pof", result)
                run("java", "-cp", cp, "sample.Interop", "verify", result)
                details["javaReadback"].append(tfm)
            details["jars"] = {Path(f).name: digest(Path(f)) for f in cp.split(os.pathsep)
                               if Path(f).name.startswith("coherence-")
                               and Path(f).suffix == ".jar"}
            details["banner"] = next((line for line in log.read_text(errors="replace").splitlines()
                                      if "Coherence Version" in line), None)
            if not details["jars"]:
                raise RuntimeError(f"No Coherence binaries recorded for {version}")
            servers.append(details)
    if not servers:
        raise RuntimeError("No Java interoperability results")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--preview", type=Path, help="directory of source-built packages and symbols")
    mode.add_argument("--candidate", type=Path, help="directory of approved prebuilt packages and symbols")
    parser.add_argument("--approval", type=Path, help="independent signing-system verification record")
    parser.add_argument("--baseline", type=Path, help="optional local copy of the two pinned NuGet archives")
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if bool(args.candidate) != bool(args.approval):
        parser.error("--candidate and --approval must be supplied together, separately from --preview")
    report = dict(mode="preview" if args.preview else "candidate", os=platform.system(), passed=False,
                  revision=os.environ.get("GITHUB_SHA"),
                  sdk=subprocess.check_output(["dotnet", "--version"], text=True).strip(),
                  runtimes=[line.split(" [")[0] for line in subprocess.check_output(
                      ["dotnet", "--list-runtimes"], text=True).splitlines()])
    try:
        with tempfile.TemporaryDirectory() as tmp:
            qualify(args, Path(tmp).resolve(), report)
        report["passed"] = True
    finally:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
