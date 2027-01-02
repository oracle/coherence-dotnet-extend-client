# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Check the exact artifact that will be uploaded and exercise failing inputs."""

from html import unescape
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from zipfile import ZipFile

import preview

SITE = preview.API / "preview"


class PreviewTests(unittest.TestCase):
    def test_bundle(self):
        report = json.loads((SITE / "checks.json").read_text(encoding="utf-8"))
        sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=preview.ROOT, text=True).strip()
        self.assertEqual(sha, report["source"])
        self.assertEqual(preview.check_links(SITE), report["localLinks"])
        expected = {f"{key}.html" for key in preview.PAGES} | {"net10.0.md", "net11.0.md", "style.css"}
        self.assertEqual(expected | {"checks.json"}, {path.name for path in SITE.iterdir()})
        self.assertEqual(report["files"], {name: preview.digest(SITE / name) for name in expected})
        for path in SITE.glob("*.html"):
            html = path.read_text(encoding="utf-8")
            self.assertIn("Development preview", html)
            self.assertIn(report["version"], html)
            self.assertIn(f"{preview.REPO}/tree/{sha}", html)
            for href in preview.Links(html).hrefs:
                if href.startswith(preview.REPO + "/"):
                    self.assertTrue(href.startswith((f"{preview.REPO}/tree/{sha}", f"{preview.REPO}/blob/{sha}/")), href)
        for framework in preview.FRAMEWORKS:
            self.assertEqual((SITE / f"{framework}.md").read_bytes(), (preview.API / f"{framework}.md").read_bytes())
            api = (SITE / f"{framework}.html").read_text(encoding="utf-8")
            for signature in ("CreateBuilder(", "UseExtend(", "UseGrpc(", "SeekAsync(", "PofContext"):
                self.assertIn(signature, api)
        migration = unescape((SITE / "migration.html").read_text(encoding="utf-8"))
        for path in preview.SAMPLE:
            self.assertIn((preview.ROOT / path).read_text(encoding="utf-8").strip(), migration)

    def test_missing_package_documentation(self):
        with tempfile.TemporaryDirectory() as temp:
            feed = Path(temp)
            name = "Coherence.Client"
            with ZipFile(feed / f"{name}.1.0.0.nupkg", "w") as package:
                package.writestr(f"{name}.nuspec", f"<package><metadata><id>{name}</id>"
                                 "<version>1.0.0</version></metadata></package>")
                for tfm in preview.FRAMEWORKS:
                    for ext in (".dll", ".xml"):
                        if tfm != "net11.0" or ext != ".xml":
                            file = preview.ROOT / "src" / name / "bin/Release" / tfm / (name + ext)
                            package.write(file, f"lib/{tfm}/{file.name}")
            with self.assertRaisesRegex(ValueError, "net11.0/Coherence.Client.xml"):
                preview.extract(feed, name, feed / "lib")

    def test_reference_drift(self):
        with self.assertRaisesRegex(ValueError, "Packaged API differs"):
            preview.compare(SITE / "net10.0.md", preview.API / "net11.0.md")

    def test_invalid_source_links(self):
        source = preview.Source()
        for href in ("missing.cs", "https://github.com/oracle/coherence-dotnet-extend-client/tree/main/missing",
                     "../tests/GrpcFixture/README.md#missing"):
            with self.subTest(href=href), self.assertRaises(ValueError):
                source.link("doc/client-support.md", href)

    def test_broken_offline_links_and_embeds(self):
        with tempfile.TemporaryDirectory() as temp:
            site = Path(temp)
            for invalid in ('<a href="missing.html">', '<a href="#missing">', '<link href="style.css">',
                            '<a id="x"></a><a id="x">', '<img src="https://example.com/remote.png">'):
                (site / "index.html").write_text(invalid, encoding="utf-8")
                with self.subTest(html=invalid), self.assertRaises(ValueError):
                    preview.check_links(site)


if __name__ == "__main__":
    unittest.main(verbosity=2)
