"""Publish verified GLH packages. Catalog commits are reviewed and signed separately."""

import hashlib
import json
import os
import re
import subprocess
from pathlib import Path


REPO = "Kaede-Azura/DalamudPlugins"
API = f"repos/{REPO}"
PACKAGES = ("latest.zip", "Source.zip")


def api(path, method="GET", data=None):
    cmd = ["gh", "api", "--method", method, path]
    if data is not None:
        cmd.extend(["--input", "-"])
    body = json.dumps(data) if data is not None else None
    return json.loads(subprocess.check_output(cmd, input=body, text=True))


def upload(tag, path):
    # Never replace a file that has already reached GitHub.
    subprocess.run(["gh", "release", "upload", tag, str(path), "--repo", REPO], check=True)


def find_release(tag):
    page = 1
    while True:
        batch = api(f"{API}/releases?per_page=100&page={page}")
        for item in batch:
            if item["tag_name"] == tag:
                return item
        if len(batch) < 100:
            return None
        page += 1


def publish(version, directory, sha):
    if not re.fullmatch(r"[0-9]+(?:\.[0-9]+){3}", version) or not re.fullmatch(r"[0-9a-f]{40}", sha):
        raise RuntimeError("Invalid version or source commit")
    tag = f"GLH-v{version}"
    title = f"Gathering Log Helper v{version}"
    expected = {name: hashlib.sha256((directory / name).read_bytes()).hexdigest() for name in PACKAGES}
    repo = api(API)
    if (repo["id"] != 1508282042 or repo["full_name"] != REPO or repo["archived"]
            or repo["visibility"] != "public" or repo["default_branch"] != "main"):
        raise RuntimeError("Unexpected release repository")

    def missing(release):
        if (release["author"]["login"] != "Kaede-Azura" or release["tag_name"] != tag
                or release["name"] != title or release["prerelease"]
                or (release["draft"] and release["target_commitish"] != "main")):
            raise RuntimeError(f"Unexpected release metadata for {tag}")
        remaining = dict(expected)
        for asset in release["assets"]:
            digest = remaining.pop(asset["name"], None)
            if not digest or asset["state"] != "uploaded" or asset["digest"] != f"sha256:{digest}":
                raise RuntimeError(f"Unexpected or changed asset on {tag}. Use a new version for changed files.")
        if remaining and not release["draft"]:
            raise RuntimeError(f"Incomplete published release: {tag}")
        return remaining

    release = find_release(tag)
    if release is None:
        refs = api(f"{API}/git/matching-refs/tags/{tag}")
        if any(ref["ref"] == f"refs/tags/{tag}" for ref in refs):
            raise RuntimeError(f"Tag exists without a release: {tag}")
        source = f"https://github.com/Kaede-Azura/GatheringLogHelper/tree/{sha}"
        release = api(f"{API}/releases", "POST", {
            "tag_name": tag, "name": title, "target_commitish": "main",
            "draft": True, "prerelease": False, "make_latest": "false",
            "body": f"[插件源码]({source}) · [使用说明]({source}#readme)",
        })

    endpoint = f"{API}/releases/{release['id']}"
    for name in missing(release):
        upload(tag, directory / name)
    release = api(endpoint)
    if missing(release):
        raise RuntimeError(f"Missing uploads for {tag}")
    if release["draft"]:
        release = api(endpoint, "PATCH", {"draft": False, "make_latest": "false"})
    if release["draft"] or missing(release):
        raise RuntimeError(f"Publication failed for {tag}")
    print(release["html_url"])


if __name__ == "__main__":
    if not os.environ.get("GH_TOKEN"):
        raise SystemExit("Set GLH_RELEASE_TOKEN for the release repository")
    folder = Path("packages")
    if {p.name for p in folder.iterdir()} != set(PACKAGES):
        raise SystemExit("Expected only latest.zip and Source.zip")
    for name in PACKAGES:
        path = folder / name
        digest = os.environ[path.stem.upper() + "_SHA256"]
        if path.is_symlink() or not path.stat().st_size or hashlib.sha256(path.read_bytes()).hexdigest() != digest.lower():
            raise SystemExit(f"Build checksum mismatch for {name}")
    publish(os.environ["VERSION"], folder, os.environ["GITHUB_SHA"])
