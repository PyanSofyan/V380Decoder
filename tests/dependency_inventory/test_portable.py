"""Exercise the actual portable archive verifier on a synthetic ARM bundle."""
import hashlib
import io
import json
import subprocess
import sys
import tarfile
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "verify-release-package.py"
SHA = "a" * 40


class PortableInventoryTests(unittest.TestCase):
    def verify(self, report, *, include_report=True):
        with tempfile.TemporaryDirectory() as work:
            archive = Path(work) / "V380Decoder-linux-arm.tar.gz"
            content = {
                "V380Decoder": b"synthetic executable not run on this host",
                "ffmpeg": b"synthetic binary",
                "LICENSE-FFmpeg.txt": b"test license",
                "LICENSE-x264.txt": b"test license",
                "FFmpeg-NOTICE.txt": b"ffmpeg-sources.tar.gz",
                "FFmpeg-LICENSE-details.md": b"test details",
                "FFmpeg-build-info.txt": b"test build info",
                "FFmpeg-toolchain-notices.txt": b"test toolchain notices",
                "V380Decoder-build-info.json": json.dumps({"source_commit": SHA}).encode(),
            }
            content["FFmpeg.sha256"] = (
                hashlib.sha256(content["ffmpeg"]).hexdigest() + "  ffmpeg\n").encode()
            if include_report:
                content["V380Decoder-dependencies.json"] = json.dumps(report).encode()
            with tarfile.open(archive, "w:gz") as bundle:
                for name, data in content.items():
                    member = tarfile.TarInfo(name)
                    member.size = len(data)
                    member.mode = 0o755 if name in ("V380Decoder", "ffmpeg") else 0o644
                    bundle.addfile(member, io.BytesIO(data))
            Path(str(archive) + ".sha256").write_text(
                hashlib.sha256(archive.read_bytes()).hexdigest() + "  " + archive.name + "\n")
            return subprocess.run([sys.executable, str(SCRIPT), "linux-arm", str(archive)],
                                  capture_output=True, text=True, timeout=10)

    def test_valid_inventory_required_and_checked(self):
        report = {"schema_version": 1, "inventory_type": "nuget-restore-inputs", "scope": "portable",
                  "rid": "linux-arm", "source_commit": SHA, "targets": {"net10.0/linux-arm": []}}
        result = self.verify(report)
        self.assertEqual(result.returncode, 0, result.stderr)
        result = self.verify({**report, "source_commit": "b" * 40})
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("inventory identity", result.stderr)
        result = self.verify(report, include_report=False)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("V380Decoder-dependencies.json", result.stderr)


if __name__ == "__main__":
    unittest.main()
