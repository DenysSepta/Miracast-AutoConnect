"""Verify the Pages downloads using a GitHub release JSON document and actual files."""
import argparse
import hashlib
import json
from pathlib import Path
import re
from html.parser import HTMLParser

ROOT = Path(__file__).resolve().parents[1]
REPO = "https://github.com/DenysSepta/Miracast-AutoConnect"
FILES = {"zip": "MiracastAutoConnect-win-x64.zip", "apk": "MiracastAutoConnect.apk",
         "sums": "SHA256SUMS.txt"}


class Links(HTMLParser):
    def __init__(self):
        super().__init__()
        self.urls = []

    def handle_starttag(self, tag, attrs):
        if tag == "a":
            self.urls.append(dict(attrs).get("href", ""))


def check(ok, message):
    if not ok:
        raise SystemExit(message)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, help="release.json and downloaded assets")
    parser.add_argument("--page", type=Path, default=ROOT / "docs/index.html")
    parser.add_argument("--update", action="store_true", help="refresh size labels after verification")
    args = parser.parse_args()
    release = json.loads((args.directory / "release.json").read_text(encoding="utf-8-sig"))
    tag = release["tag_name"]
    check(not release["draft"] and re.fullmatch(r"v\d+\.\d+\.\d+", tag), "Expected a published tag")
    assets = {asset["name"]: asset for asset in release["assets"]}
    page = args.page.read_text(encoding="utf-8")
    readme = (ROOT / "README.md").read_text(encoding="utf-8")
    links = Links()
    links.feed(page)
    check(f"{REPO}/releases/tag/{tag}" in links.urls, "Wrong release notes URL")
    check(("pre-release" in page.lower()) == release["prerelease"], "Wrong release status")
    expected = []
    sizes = []
    for kind, name in FILES.items():
        asset = assets[name]
        url = f"{REPO}/releases/download/{tag}/{name}"
        expected.append(url)
        check(asset["browser_download_url"] == url and url in readme, f"Wrong URL for {name}")
        path = args.directory / name
        check(path.stat().st_size == asset["size"], f"Wrong byte count for {name}")
        with path.open("rb") as stream:
            digest = "sha256:" + hashlib.file_digest(stream, "sha256").hexdigest()
        check(asset["digest"] == digest, f"Wrong SHA-256 for {name}")
        if kind == "sums":
            continue
        label = f"{asset['size'] / 1_000_000:.1f}".removesuffix(".0") + " MB"
        sizes.append(label)
        pattern = rf'<span data-size="{kind}">[^<]*</span>'
        new = f'<span data-size="{kind}">{label}</span>'
        updated, count = re.subn(pattern, new, page)
        check(count == 1, f"Expected one size for {kind}")
        check(args.update or page == updated, f"{kind} must read {label}")
        page = updated
        print(name, asset["size"], label)
    downloads = [url for url in links.urls if "/download/" in url]
    check(sorted(downloads) == sorted(expected), "Wrong asset links")
    check(sorted(re.findall(r"\b\d+(?:\.\d+)? MB\b", page)) == sorted(sizes),
          "Unexpected hard-coded size")
    check("/releases/latest" not in page + readme, "Use explicit release URLs")
    for prefix in ("emulator", "emulator-upgrade"):
        name = f"{prefix}-{tag}.json"
        check(name in links.urls and f"docs/{name}" in readme, f"Missing test link for {name}")
        report = json.loads((args.page.parent / name).read_text(encoding="utf-8"))
        check(report["error"] is None and report["passed"] == len(report["checks"]) > 0,
              f"Incomplete tests in {name}")
        check("sha256:" + report["companion_sha256"] == assets[FILES["apk"]]["digest"],
              f"Tests in {name} covered a different APK")
        print(name, report["passed"], "checks with the public APK")
    if args.update:
        args.page.write_text(page, encoding="utf-8", newline="\n")
    print(f"Verified {tag} links, status, sizes and file hashes")


if __name__ == "__main__":
    main()
