# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Negative controls run only against disposable preview inputs."""

from contextlib import contextmanager
import shutil

from nuget_feed import package
from package_evidence import (PREVIOUS_SIGNER, inspect_symbols, read_package, stage_inputs,
                              validate_identity, verify_signature)


def check_rejections(work, products):
    observed = []

    @contextmanager
    def rejected(case, message):
        try:
            yield
        except ValueError as error:
            if message not in str(error):
                raise
            observed.append(case)
            print(f"Rejected {case}", flush=True)
        else:
            raise AssertionError(f"Unexpectedly accepted {case}")

    controls = work / "controls"
    feed = controls / "feed"
    feed.mkdir(parents=True)
    source = work / "new/feed"
    author_error = "NuGet author verification failed"
    with rejected("wrong author on a signed package", author_error):
        verify_signature(package(work / "old/feed", "Coherence"), "0" * 64)
    with rejected("preview archives in candidate mode", author_error):
        stage_inputs(source, feed, dict(build="test", policy="test", verificationRecord="test",
                                        packages=products, authorSha256=PREVIOUS_SIGNER))

    name = "Coherence"
    with rejected("different archive digest", "Unapproved archive"):
        read_package(source, name, controls, dict(products[name], sha256="0" * 64))
    with rejected("different symbol archive digest", "Unapproved archive"):
        read_package(source, name, controls, dict(products[name], symbolsSha256="0" * 64))
    missing = controls / "missing"
    missing.mkdir()
    shutil.copyfile(package(source, name), missing / package(source, name).name)
    with rejected("missing symbol archive", "Missing symbols"):
        read_package(missing, name, controls, None)
    target = products[name]["targets"]["net10.0"]
    with rejected("wrong assembly identity", "Unexpected assembly identity"):
        validate_identity(name, dict(target, identity=target["identity"].replace(name, "Other")), None)
    with rejected("public signing alone", "Missing or inconsistent assembly verification"):
        validate_identity(name, target, dict(target, verification="verified"))

    metadata = work / "new/metadata"
    dll = controls / "Coherence.dll"
    shutil.copyfile(metadata / "net10.0/Coherence.dll", dll)
    shutil.copyfile(metadata / "net10.0/Coherence.Pof.pdb", dll.with_suffix(".pdb"))
    with rejected("mismatched portable PDB", "Mismatched portable PDB"):
        inspect_symbols(controls, [dll])
    return observed
