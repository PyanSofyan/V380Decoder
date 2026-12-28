"""Build and validate a source/asset manifest for all release packages."""

import hashlib
import json
import os
import re
import sys
import tarfile
import zipfile
from pathlib import Path

RIDS = ("linux-x64", "linux-arm64", "linux-arm", "win-x64", "win-x86")
INFO_NAME = "V380Decoder-build-info.json"
ROOT = Path(__file__).resolve().parents[1]
SHA = re.compile(r"[0-9a-f]{40}")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def pins():
    recipe = (ROOT / "scripts/build-ffmpeg.sh").read_text()
    result = {}
    for key in ("ffmpeg_commit", "x264_commit"):
        match = re.search(rf"^{key}=([0-9a-f]{{40}})$", recipe, re.MULTILINE)
        if not match:
            raise ValueError(f"Missing immutable pin: {key}")
        result[key] = match[1]
    return result


def metadata(rid):
    if rid not in RIDS:
        raise ValueError("Unknown runtime identifier")
    sha = os.environ["SOURCE_COMMIT"]
    if not SHA.fullmatch(sha):
        raise ValueError("Invalid source commit")
    return {
        "schema_version": 1,
        "repository": os.environ["GITHUB_REPOSITORY"],
        "source_commit": sha,
        "release_tag": os.environ.get("RELEASE_TAG") or None,
        "workflow_run_id": os.environ["GITHUB_RUN_ID"],
        "target": rid,
        **pins(),
    }


def check_native_info(text, expected):
    lines = text.splitlines()
    for line in (f"Target: {expected['target']}",
                 f"FFmpeg commit: {expected['ffmpeg_commit']}",
                 f"x264 commit: {expected['x264_commit']}"):
        if lines.count(line) != 1:
            raise ValueError(f"Bundled native build info does not match expected {line}")


def write_info(rid, directory):
    expected = metadata(rid)
    check_native_info((directory / "FFmpeg-build-info.txt").read_text(), expected)
    (directory / INFO_NAME).write_text(json.dumps(expected, indent=2) + "\n", encoding="utf-8")


def verify_archive(rid, path):
    expected = metadata(rid)
    if rid.startswith("win-"):
        with zipfile.ZipFile(path) as archive:
            names = archive.namelist()
            if names.count(INFO_NAME) != 1 or names.count("FFmpeg-build-info.txt") != 1:
                raise ValueError("Missing or duplicate build information")
            info = json.loads(archive.read(INFO_NAME))
            native = archive.read("FFmpeg-build-info.txt").decode()
    else:
        with tarfile.open(path, "r:gz") as archive:
            names = archive.getnames()
            if names.count(INFO_NAME) != 1 or names.count("FFmpeg-build-info.txt") != 1:
                raise ValueError("Missing or duplicate build information")
            info = json.load(archive.extractfile(INFO_NAME))
            native = archive.extractfile("FFmpeg-build-info.txt").read().decode()
    if info != expected:
        raise ValueError(f"Build metadata mismatch for {rid}")
    check_native_info(native, expected)
    return expected


def checked_asset(path):
    checksum = Path(str(path) + ".sha256")
    parts = checksum.read_text().split()
    if len(parts) != 2 or parts[1].lstrip("*") != path.name:
        raise ValueError(f"Invalid checksum file for {path.name}")
    actual = digest(path)
    if actual != parts[0].lower():
        raise ValueError(f"Checksum mismatch: {path.name}")
    return {"name": path.name, "sha256": actual, "size": path.stat().st_size}


def platform_archive(rid, directory):
    return directory / ("V380Decoder-" + rid + (".zip" if rid.startswith("win-") else ".tar.gz"))


def assemble(directory, output):
    entries = []
    for rid in RIDS:
        path = platform_archive(rid, directory / rid)
        verify_archive(rid, path)
        entries.append({"target": rid, **checked_asset(path)})
    source = directory / "ffmpeg-sources" / "ffmpeg-sources.tar.gz"
    entries.append({"target": "ffmpeg-source", **checked_asset(source)})
    common = metadata(RIDS[0])
    del common["target"]
    # A release must have a validated tag; PR packages are never published.
    if not common["release_tag"]:
        raise ValueError("Missing release tag")
    common["assets"] = entries
    output.write_text(json.dumps(common, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    try:
        mode = sys.argv[1]
        if mode == "write":
            write_info(sys.argv[2], Path(sys.argv[3]))
        elif mode == "verify":
            verify_archive(sys.argv[2], Path(sys.argv[3]))
        elif mode == "assemble":
            assemble(Path(sys.argv[2]), Path(sys.argv[3]))
        else:
            raise ValueError("Unknown manifest mode")
    except (ValueError, KeyError, OSError, tarfile.TarError, zipfile.BadZipFile) as error:
        sys.exit(f"Release manifest: {error}")
