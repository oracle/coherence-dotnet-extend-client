# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Restore and run classic applications without rebuilding client packages."""

from pathlib import Path
import shutil
import subprocess

from nuget_feed import check_restore, package

ROOT = Path(__file__).resolve().parents[2]


def restore_classic(work, profile, packages):
    # Only use the products and dependencies staged in this feed.
    # Baseline and candidate often have identical versions, so isolate caches too.
    feed = work / "feed"
    versions = {}
    for name in packages:
        versions[name] = package(feed, name).stem[len(name) + 1:]

    app = work / profile
    shutil.copytree(ROOT / "tests/ClassicConsumer", app, ignore=shutil.ignore_patterns("bin", "obj"))
    subprocess.run(["dotnet", "build", app, "-c", "Release", "--source", feed, "-m:1",
                    f"-p:RestorePackagesPath={work / 'cache' / profile}",
                    f"-p:ClassicOnly={profile == 'Classic'}",
                    f"-p:CoherenceVersion={versions['Coherence']}",
                    f"-p:SessionStoreVersion={versions.get('Coherence.SessionStore', '')}"], check=True)
    check_restore(app, profile, set(packages))
    return app / "bin/Release"


def run_classic(app, *args):
    (app / "identities.txt").unlink(missing_ok=True)
    subprocess.run(["dotnet", "ClassicConsumer.dll", *args], cwd=app, check=True)
    return (app / "identities.txt").read_text()
