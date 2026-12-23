"""Publish a verified GLH tag. Catalog commits are reviewed and signed separately."""

import hashlib
import json
import os
import re
import subprocess
from pathlib import Path


REPO = "Kaede-Azura/DalamudPlugins"
API = f"repos/{REPO}"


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
    if os.environ.get("GITHUB_REF") != f"refs/tags/v{version}":
        raise RuntimeError("Expected a v<version> source tag matching the package version")
    if not os.environ.get("GH_TOKEN", "").strip():
        raise RuntimeError("Set GH_TOKEN for the release repository")
    package = directory / "latest.zip"
    if (directory.is_symlink() or not directory.is_dir() or {p.name for p in directory.iterdir()} != {package.name}
            or package.is_symlink() or not package.is_file() or not package.stat().st_size):
        raise RuntimeError("Expected only a non-empty latest.zip")
    digest = hashlib.sha256(package.read_bytes()).hexdigest()
    if digest != os.environ.get("LATEST_SHA256", "").lower():
        raise RuntimeError("Build checksum mismatch for latest.zip")

    tag = f"GLH-v{version}"
    title = f"Gathering Log Helper v{version}"
    source = f"https://github.com/Kaede-Azura/GatheringLogHelper/tree/{sha}"
    body = f"[插件源码]({source}) · [使用说明]({source}#readme)"
    repo = api(API)
    if (repo["id"] != 1508282042 or repo["full_name"] != REPO or repo["archived"]
            or repo["visibility"] != "public" or repo["default_branch"] != "main"):
        raise RuntimeError("Unexpected release repository")

    def needs_upload(release):
        if (release["author"]["login"] != "Kaede-Azura" or release["tag_name"] != tag
                or release["name"] != title or release["prerelease"]
                or (release["draft"] and (release["target_commitish"] != "main" or release["body"] != body))):
            raise RuntimeError(f"Unexpected release metadata for {tag}")
        assets = release["assets"]
        if not assets:
            if release["draft"]:
                return True
            raise RuntimeError(f"Incomplete published release: {tag}")
        asset = assets[0]
        if (len(assets) != 1 or asset["name"] != package.name or asset["state"] != "uploaded"
                or asset["size"] != package.stat().st_size or asset.get("digest") != f"sha256:{digest}"):
            raise RuntimeError(f"Unexpected or changed asset on {tag}. Use a new version for changed files.")
        return False

    release = find_release(tag)
    if release is None:
        refs = api(f"{API}/git/matching-refs/tags/{tag}")
        if any(ref["ref"] == f"refs/tags/{tag}" for ref in refs):
            raise RuntimeError(f"Tag exists without a release: {tag}")
        release = api(f"{API}/releases", "POST", {
            "tag_name": tag, "name": title, "target_commitish": "main",
            "draft": True, "prerelease": False, "make_latest": "false",
            "body": body,
        })

    endpoint = f"{API}/releases/{release['id']}"
    if needs_upload(release):
        upload(tag, package)
    release = api(endpoint)
    if needs_upload(release):
        raise RuntimeError(f"Missing upload for {tag}")
    if release["draft"]:
        release = api(endpoint, "PATCH", {"draft": False, "make_latest": "false"})
    if release["draft"] or needs_upload(release):
        raise RuntimeError(f"Publication failed for {tag}")
    print(release["html_url"])


if __name__ == "__main__":
    publish(os.environ["VERSION"], Path("packages"), os.environ["GITHUB_SHA"])
