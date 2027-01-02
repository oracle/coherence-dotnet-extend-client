# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Inspect private copies of prebuilt packages before any consumer restores them."""

import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
from urllib.request import urlopen
from xml.etree import ElementTree
from zipfile import ZipFile

from nuget_feed import FRAMEWORKS, package
from provider_packages import PROFILES, ROOT

CLASSIC = ("Coherence", "Coherence.SessionStore")
PRODUCTS = sorted(PROFILES["BOTH"] | set(CLASSIC))
TOKEN = "0ada89708fdf1f9a"
PREVIOUS = "14.1.2.2"
PREVIOUS_SIGNER = "3D4625739E642D50DC8C58157D127509816746E7C6649F529ACBC73F5BE1D95F"
PREVIOUS_HASHES = {
    "Coherence": "bbfb019c5cad99ad34ad05594fbce2614fb20466d044c2a391603b235bc4c72c",
    "Coherence.SessionStore": "bb317de4280ee5bb6c9d7a460b65817603603f6174836c3445eabb8a14675a98",
}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def identity(name, version):
    token = "null" if name == CLASSIC[1] else TOKEN
    return f"{name}, Version={version}, Culture=neutral, PublicKeyToken={token}"


def verify_signature(path, fingerprint):
    if not re.fullmatch("[a-fA-F0-9]{64}", fingerprint):
        raise ValueError("Expected an independently approved SHA-256 author fingerprint")
    result = subprocess.run(["dotnet", "nuget", "verify", path, "--all", "--certificate-fingerprint",
                             fingerprint, "--force-english-output", "--verbosity", "normal"],
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding="utf-8", errors="replace")
    # A repository countersignature must not substitute for the approved author.
    author = result.stdout.split("Signature type: Repository")[0]
    match = re.search(r"SHA256 hash:\s*([a-fA-F0-9]{64})", author)
    if (result.returncode or "Signature type: Author" not in author or not match
            or match[1].lower() != fingerprint.lower()):
        raise ValueError(f"NuGet author verification failed for {path.name}\n{result.stdout}")
    print(f"Verified NuGet author for {path.name}: {fingerprint}", flush=True)
    return fingerprint


def published(feed, local):
    result = {}
    for name, expected in PREVIOUS_HASHES.items():
        file = f"{name}.{PREVIOUS}.nupkg"
        path = feed / file
        if local:
            shutil.copyfile(local / file.lower(), path)
        else:
            url = f"https://api.nuget.org/v3-flatcontainer/{name.lower()}/{PREVIOUS}/{file.lower()}"
            with urlopen(url, timeout=90) as response, path.open("wb") as out:
                shutil.copyfileobj(response, out)
        if digest(path) != expected:
            raise ValueError(f"Published package hash mismatch: {file}")
        result[name] = dict(version=PREVIOUS, sha256=expected, author=verify_signature(path, PREVIOUS_SIGNER))
    return result


def inspect_symbols(root, assemblies):
    tool = ROOT / "tests/PackageInspector"
    result = subprocess.run(["dotnet", tool / "bin/Release/net11.0/PackageInspector.dll", root, *assemblies],
                            text=True, stderr=subprocess.PIPE)
    if result.returncode:
        raise ValueError(result.stderr)
    return json.loads((root / "metadata.json").read_text())


def read_package(feed, name, target, receipt):
    binary = package(feed, name)
    symbols = binary.with_suffix(".snupkg")
    if not symbols.is_file():
        raise ValueError(f"Missing symbols for {name}")
    info = dict(sha256=digest(binary), symbolsSha256=digest(symbols), targets={})
    if receipt is not None:
        if (info["sha256"], info["symbolsSha256"]) != (receipt["sha256"], receipt["symbolsSha256"]):
            raise ValueError(f"Unapproved archive or symbols for {name}")
    with ZipFile(binary) as pkg, ZipFile(symbols) as pdb:
        for archive in (pkg, pdb):
            names = archive.namelist()
            if len(names) != len(set(n.lower() for n in names)):
                raise ValueError(f"Ambiguous archive paths for {name}")
            meta = ElementTree.fromstring(archive.read(name + ".nuspec")).find("{*}metadata")
            version = meta.findtext("{*}version")
            if (meta.findtext("{*}id") != name or not re.fullmatch(r"[0-9][0-9A-Za-z.+-]*", version)
                    or binary.name != f"{name}.{version}.nupkg"):
                raise ValueError(f"Unexpected package identity: {archive.filename}")
        info["version"] = version
        if {p for p in pkg.namelist() if p.lower().endswith(".dll")} != {
                f"lib/{tfm}/{name}.dll" for tfm in FRAMEWORKS}:
            raise ValueError(f"Unexpected DLL set for {name}")
        for tfm in FRAMEWORKS:
            base = f"lib/{tfm}/{name}"
            if ElementTree.fromstring(pkg.read(base + ".xml")).findtext("assembly/name") != name:
                raise ValueError(f"Wrong XML documentation for {base}")
            stem = target / tfm / name
            stem.parent.mkdir(exist_ok=True)
            for source, ext in ((pkg, ".dll"), (pdb, ".pdb")):
                Path(str(stem) + ext).write_bytes(source.read(base + ext))
            info["targets"][tfm] = dict(dllSha256=digest(target / tfm / (name + ".dll")),
                                         pdbSha256=digest(target / tfm / (name + ".pdb")))
    return info


def validate_identity(name, target, approval):
    version = target["identity"].split(", Version=")[1].split(",")[0]
    if target["identity"] != identity(name, version):
        raise ValueError(f"Unexpected assembly identity: {target['identity']}")
    if approval is not None:
        # The trusted signing-system receipt binds its assembly verification to
        # the actual DLL. A matching strong-name token alone is insufficient.
        if (approval["dllSha256"] != target["dllSha256"] or approval["identity"] != target["identity"]
                or approval["verification"] != ("unsigned" if name == CLASSIC[1] else "verified")
                or target["signaturePopulated"] != (name != CLASSIC[1])):
            raise ValueError(f"Missing or inconsistent assembly verification for {name}")


def stage_inputs(source, feed, approval):
    if approval is not None:
        if (set(approval["packages"]) != set(PRODUCTS) or
                not all(isinstance(approval[k], str) and approval[k].strip()
                        for k in ("build", "policy", "verificationRecord"))):
            raise ValueError("Incomplete signing-system approval")
    target = feed.parent / "metadata"
    target.mkdir()
    packages = {}
    for name in PRODUCTS:
        path = package(source, name)
        for item in (path, path.with_suffix(".snupkg")):
            shutil.copyfile(item, feed / item.name)
        receipt = approval["packages"][name] if approval is not None else None
        if approval is not None and not receipt:
            raise ValueError(f"Missing receipt for {name}")
        info = read_package(feed, name, target, receipt)
        if approval is not None:
            info["author"] = verify_signature(feed / path.name, approval["authorSha256"])
        packages[name] = info
    metadata = inspect_symbols(target, sorted(target.glob("*/*.dll")))
    for name, info in packages.items():
        for tfm, row in info["targets"].items():
            row.update(metadata[f"{tfm}/{name}.dll"])
            approved = approval["packages"][name]["targets"][tfm] if approval is not None else None
            if approval is not None and not approved:
                raise ValueError(f"Missing approval for {name} {tfm}")
            validate_identity(name, row, approved)
            row["verification"] = approved["verification"] if approved else "preview"
    return packages
