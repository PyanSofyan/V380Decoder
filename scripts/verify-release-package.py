"""Verify final release artifacts, not just the intermediate FFmpeg binary."""
import hashlib
import json
import pathlib
import subprocess
import sys
import tarfile
import tempfile
import zipfile

from dependency_inventory import REPORT_NAME, verify_report

rid, filename = sys.argv[1:]
archive = pathlib.Path(filename)
windows = rid.startswith("win-")
suffix = ".exe" if windows else ""


def verify_digest(file, checksum):
    expected, name = checksum.strip().split(maxsplit=1)
    assert name.lstrip("*") == file.name, f"Incorrect name in checksum: {name}"
    h = hashlib.sha256()
    with file.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(block)
    assert h.hexdigest() == expected.lower(), f"Checksum mismatch: {file}"


verify_digest(archive, pathlib.Path(str(archive) + ".sha256").read_text())
required = [
    "V380Decoder" + suffix, "ffmpeg" + suffix, "FFmpeg.sha256",
    "LICENSE-FFmpeg.txt", "LICENSE-x264.txt", "FFmpeg-NOTICE.txt",
    "FFmpeg-LICENSE-details.md", "FFmpeg-build-info.txt",
    "FFmpeg-toolchain-notices.txt", "V380Decoder-build-info.json", REPORT_NAME,
]
with (zipfile.ZipFile(archive) if windows else tarfile.open(archive, "r:gz")) as bundle:
    if windows:
        names = bundle.namelist()
        read = bundle.read
    else:
        names = bundle.getnames()

        def read(name):
            member = bundle.getmember(name)
            assert member.isfile(), name
            with bundle.extractfile(member) as stream:
                return stream.read()

        for name in required[:2]:
            assert bundle.getmember(name).mode & 0o111, f"Missing executable permission: {name}"
    assert len(names) == len(set(names)), "Duplicate archive members"
    assert set(required).issubset(names), f"Missing files: {set(required) - set(names)}"
    assert "ffmpeg-sources.tar.gz" not in names, "Source should be a separate release asset"
    for name in required[3:]:
        assert read(name).strip(), f"Empty license/provenance file: {name}"
    assert b"ffmpeg-sources.tar.gz" in read("FFmpeg-NOTICE.txt")
    build = json.loads(read("V380Decoder-build-info.json"))
    verify_report(json.loads(read(REPORT_NAME)), rid, build["source_commit"])
    with tempfile.TemporaryDirectory() as work:
        root = pathlib.Path(work)
        # Extract the entire distribution: a .NET single-file publish can
        # still have native libraries or configuration files beside the app.
        for name in names:
            relative = pathlib.PurePosixPath(name)
            assert not relative.is_absolute() and ".." not in relative.parts
            assert "\\" not in name and ":" not in name, name
            file = root.joinpath(*relative.parts)
            if (windows and bundle.getinfo(name).is_dir()) or (
                    not windows and bundle.getmember(name).isdir()):
                file.mkdir(parents=True, exist_ok=True)
                continue
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_bytes(read(name))
            if not windows:
                file.chmod(bundle.getmember(name).mode & 0o777)
        ffmpeg = root / ("ffmpeg" + suffix)
        verify_digest(ffmpeg, read("FFmpeg.sha256").decode("ascii"))
        if rid in ("linux-x64", "win-x64", "win-x86"):
            result = subprocess.run([str(root / ("V380Decoder" + suffix)), "--help"],
                                    capture_output=True, timeout=30, check=True)
            assert b"--ffmpeg-path" in result.stdout + result.stderr, result
            subprocess.run([sys.executable, str(pathlib.Path(__file__).with_name(
                "test-bundled-ffmpeg.py")), str(ffmpeg)], timeout=120, check=True)
if rid == "linux-x64":
    source = archive.parent / "ffmpeg-sources.tar.gz"
    verify_digest(source, pathlib.Path(str(source) + ".sha256").read_text())
    with tarfile.open(source, "r:gz") as bundle:
        names = {name.removeprefix("./") for name in bundle.getnames()}
        expected = {"ffmpeg/configure", "ffmpeg/COPYING.GPLv2", "ffmpeg/LICENSE.md",
                    "x264/configure", "x264/COPYING", "build-ffmpeg.sh",
                    "README.md", "ffmpeg-build.yml"}
        assert expected.issubset(names), f"Missing corresponding source files: {expected - names}"
        assert bundle.extractfile("./build-ffmpeg.sh").read() == pathlib.Path(
            __file__).with_name("build-ffmpeg.sh").read_bytes()
print(f"Verified final {rid} release archive, checksums and notices")
