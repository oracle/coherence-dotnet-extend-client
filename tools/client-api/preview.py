# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Build an offline preview from locally packed Release outputs. No deployment step."""

import hashlib
from html import escape, unescape
from html.parser import HTMLParser
import json
from pathlib import Path
import posixpath
import re
import shutil
import subprocess
import tempfile
from urllib.parse import quote, unquote
from xml.etree import ElementTree
from zipfile import ZipFile

TOOL = Path(__file__).resolve().parent
ROOT = TOOL.parents[1]
API = ROOT / "artifacts/client-api"
REPO = "https://github.com/oracle/coherence-dotnet-extend-client"
PACKAGES = ("Coherence.Client", "Coherence.Client.Extend", "Coherence.Client.Grpc", "Coherence.Pof")
FRAMEWORKS = ("net10.0", "net11.0")
PAGES = {
    "index": ("Start here", "tools/client-api/start.md.in"),
    "support": ("Support matrix", "doc/client-support.md"),
    "guide": ("Typed sessions", "assets/nuget-client-readme.md"),
    "grpc": ("gRPC provider", "src/Coherence.Client.Grpc/README.md"),
    "pof": ("Portable objects", "src/Coherence.Pof/README.md"),
    "migration": ("Migration", "samples/OrderMigration/README.md"),
    "topics": ("Topics", "tests/TopicInterop/README.md"),
    "net10.0": (".NET 10 API", None),
    "net11.0": (".NET 11 API", None),
}
SAMPLE = {
    "samples/OrderMigration/Program.cs": ("Sample source", "csharp"),
    "tests/GrpcInterop/extend.xml": ("Extend configuration", "xml"),
}


def digest(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()


def extract(feed, name, lib):
    """Only read the exact assets used by the compiler. Never execute package code."""
    archive, = feed.glob(f"{name}.[0-9]*.nupkg")
    with ZipFile(archive) as package:
        metadata = ElementTree.fromstring(package.read(f"{name}.nuspec")).find("{*}metadata")
        version = metadata.findtext("{*}version")
        if metadata.findtext("{*}id") != name or archive.name != f"{name}.{version}.nupkg":
            raise ValueError(f"Unexpected package identity in {archive.name}")
        for framework in FRAMEWORKS:
            target = lib / framework
            target.mkdir(parents=True, exist_ok=True)
            for ext in (".dll", ".xml"):
                asset = name + ext
                entry = f"lib/{framework}/{asset}"
                if package.namelist().count(entry) != 1:
                    raise ValueError(f"Expected exactly one {entry} in {archive.name}")
                data = package.read(entry)
                if data != (ROOT / "src" / name / "bin/Release" / framework / asset).read_bytes():
                    raise ValueError(f"Packaged {entry} differs from the Release build")
                (target / asset).write_bytes(data)
    return {"version": version, "sha256": digest(archive)}


def compare(file, original):
    if file.read_bytes() != original.read_bytes():
        raise ValueError(f"Packaged API differs from {original}")
    markdown = file.read_text(encoding="utf-8")
    if re.findall(r"^## (.*)$", markdown, re.M) != list(PACKAGES):
        raise ValueError(f"Unexpected packages in {file}")
    return {"types": markdown.count("\n### "), "signatures": markdown.count("\n```csharp"),
            "sha256": digest(file)}


def references(work, site):
    """Re-run the same generator against the package contents, including classic type resolution."""
    packages = {}
    for name in ("Coherence", *PACKAGES):
        subprocess.run(["dotnet", "pack", ROOT / "src" / name, "-c", "Release", "--no-build",
                        "-m:1", "-o", work], cwd=ROOT, check=True)
        packages[name] = extract(work, name, work / "lib")
    version, = {packages[name]["version"] for name in PACKAGES}
    subprocess.run(["dotnet", "run", "--project", TOOL, "-c", "Release", "--no-build", "--",
                    "--package-lib", work / "lib", site], cwd=ROOT, check=True)
    results = {f: compare(site / f"{f}.md", API / f"{f}.md") for f in FRAMEWORKS}
    return {"version": version, "packages": packages, "references": results}


def markdown_html(markdown):
    return subprocess.run(["pandoc", "--quiet", "--from=gfm-raw_html", "--to=html5", "--wrap=none", "--no-highlight"],
                          input=markdown, encoding="utf-8", stdout=subprocess.PIPE, check=True).stdout


class Source:
    """Use the checked-out commit for source links, including on pull requests."""

    def __init__(self):
        self.sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
        self.files = set(subprocess.check_output(
            ["git", "ls-tree", "-rz", "--name-only", self.sha], cwd=ROOT, text=True).rstrip("\0").split("\0"))
        self.links = set()
        self.offline = {src: name + ".html" for name, (_, src) in PAGES.items() if src}
        for framework in FRAMEWORKS:
            self.offline[f"tools/client-api/{framework}.md"] = framework + ".html"
        for src, (title, _) in SAMPLE.items():
            self.offline[src] = "migration.html#" + title.lower().replace(" ", "-")

    def link(self, src, href):
        if href.startswith("#"):
            return href
        path, _, anchor = href.partition("#")
        if path.startswith((REPO + "/tree/main/", REPO + "/blob/main/")):
            path = path.split("/main/", 1)[1]
        elif path.startswith("https://"):
            return href
        else:
            path = posixpath.join(posixpath.dirname(src), path)
        path = posixpath.normpath(unquote(path))
        suffix = "#" + anchor if anchor else ""
        if path in self.offline:
            return self.offline[path] + suffix
        if path in self.files:
            kind = "blob"
            if anchor:
                html = markdown_html((ROOT / path).read_text(encoding="utf-8"))
                if unquote(anchor) not in Links(html).ids:
                    raise ValueError(f"Missing source anchor in {path}{suffix}")
        elif any(file.startswith(path + "/") for file in self.files) and not anchor:
            kind = "tree"
        else:
            raise ValueError(f"Missing source target from {src}: {href}")
        self.links.add(path + suffix)
        return f"{REPO}/{kind}/{self.sha}/{quote(path)}{suffix}"


class Links(HTMLParser):
    def __init__(self, html):
        super().__init__()
        self.ids = set()
        self.hrefs = []
        self.feed(html)
        self.close()

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if "id" in attrs:
            if attrs["id"] in self.ids:
                raise ValueError(f"Duplicate anchor {attrs['id']}")
            self.ids.add(attrs["id"])
        if tag == "link" and attrs.get("href") != "style.css":
            raise ValueError("Unexpected stylesheet")
        if tag in ("a", "link") and "href" in attrs:
            self.hrefs.append(attrs["href"])
        if tag in ("script", "iframe", "img", "object") or "src" in attrs:
            raise ValueError(f"Unexpected embedded content: {tag}")


def check_links(site):
    pages = {file.name: Links(file.read_text(encoding="utf-8")) for file in site.glob("*.html")}
    count = 0
    for name, page in pages.items():
        for href in page.hrefs:
            if href.startswith("https://"):
                continue
            path, _, anchor = href.partition("#")
            target = path or name
            if target not in pages and target not in {"style.css", "net10.0.md", "net11.0.md"}:
                raise ValueError(f"Broken link from {name}: {href}")
            if not (site / target).is_file() or (anchor and (
                    target not in pages or unquote(anchor) not in pages[target].ids)):
                raise ValueError(f"Missing file or anchor from {name}: {href}")
            count += 1
    return count


def render(site, source, report):
    template = (TOOL / "page.html").read_text(encoding="utf-8")
    shutil.copyfile(TOOL / "style.css", site / "style.css")
    for key, (label, src) in PAGES.items():
        file = ROOT / src if src else site / f"{key}.md"
        markdown = file.read_text(encoding="utf-8")
        if key == "migration":
            for path, (title, language) in SAMPLE.items():
                code = (ROOT / path).read_text(encoding="utf-8")
                markdown += f"\n\n## {title}\n\n~~~{language}\n{code}\n~~~\n"
        body = markdown_html(markdown)
        if src:
            body = re.sub(r'<a href="([^"]+)"', lambda m: '<a href="' + escape(
                source.link(src, unescape(m[1]))) + '"', body)
        else:
            body += f'<p><a href="{key}.md">View the Markdown reference</a></p>'
        body = body.replace("<table", '<div class="scroll"><table').replace("</table>", "</table></div>")
        nav = "".join(f'<a href="{name}.html"' + (' aria-current="page"' if key == name else "") +
                      f'>{text}</a>' for name, (text, _) in PAGES.items())
        toc = []
        for level, anchor, heading in re.findall(r'<h([23]) id="([^"]+)">(.+?)</h[23]>', body):
            title = unescape(re.sub("<[^>]+>", "", heading))
            if not src and level == "3":
                title = title.split(" where ")[0].rsplit(".", 1)[-1]
            toc.append(f'<a class="h{level}" href="#{anchor}">{escape(title)}</a>')
        if not src and len(toc) != report["references"][key]["types"] + len(PACKAGES):
            raise ValueError(f"Missing type or package links in {key}")
        html = template.format(label=label, sha=source.sha[:10], repo=f"{REPO}/tree/{source.sha}",
                               version=escape(report["version"]), nav=nav, toc="".join(toc), body=body)
        (site / f"{key}.html").write_text(html, encoding="utf-8")
    report.update(source=source.sha, sourceLinks=sorted(source.links), localLinks=check_links(site))
    report["files"] = {file.name: digest(file) for file in sorted(site.iterdir())}
    (site / "checks.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


def main():
    with tempfile.TemporaryDirectory() as temp:
        work = Path(temp).resolve()
        site = work / "preview"
        report = references(work, site)
        render(site, Source(), report)
        shutil.copytree(site, API / "preview", dirs_exist_ok=True)
        print(f"Checked {report['localLinks']} offline links for {report['version']} at {report['source']}")
        print(f"Open {API / 'preview/index.html'}")


if __name__ == "__main__":
    main()
