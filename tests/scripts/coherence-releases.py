# Copyright (c) 2026, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Resolve the latest Coherence CE patch for each supported line."""

import json
import re
from urllib.request import urlopen
from xml.etree import ElementTree

MAVEN_METADATA = (
    "https://repo.maven.apache.org/maven2/com/oracle/coherence/ce/"
    "coherence/maven-metadata.xml"
)
IMAGE_REPOSITORY = "phx.ocir.io/odx-stateservice/coherence-ce"
STABLE_LINES = (
    ("14.1.1-0", r"14\.1\.1-0-([0-9]+)"),
    ("15.1.1-0", r"15\.1\.1-0-([0-9]+)"),
    ("14.1.2-0", r"14\.1\.2-0-([0-9]+)"),
    ("26.1.0-0", r"26\.1\.0-0-([0-9]+)"),
    ("26.10", r"26\.10(?:\.([0-9]+))?"),
)


def release_matrix(versions):
    selected = []
    for line, pattern in STABLE_LINES:
        matches = [match for version in versions if (match := re.fullmatch(pattern, version))]
        if not matches:
            raise SystemExit(f"No published Coherence CE release found for {line}")
        latest = max(matches, key=lambda match: (int(match[1] or 0), match[0] == line))
        selected.append(latest[0])

    selected.append("27.01-SNAPSHOT")
    return [{"version": version, "image": f"{IMAGE_REPOSITORY}:{version}"} for version in selected]


def main():
    with urlopen(MAVEN_METADATA, timeout=20) as response:
        metadata = ElementTree.parse(response)
    versions = [element.text for element in metadata.findall("./versioning/versions/version") if element.text]
    print(json.dumps(release_matrix(versions), separators=(",", ":")))


if __name__ == "__main__":
    main()
