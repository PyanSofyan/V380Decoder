"""Regression tests for the CI dependency policy."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[2] / "scripts/check-nuget-dependencies.py"


class NuGetPolicyTests(unittest.TestCase):
    @staticmethod
    def report(top=(), transitive=()):
        return {"projects": [{"frameworks": [{"topLevelPackages": list(top),
                                              "transitivePackages": list(transitive)}]}]}

    def check_policy(self, vulnerable, production, ok):
        with tempfile.TemporaryDirectory() as temp:
            files = [Path(temp) / name for name in ("vulnerable.json", "packages.json")]
            for path, data in zip(files, (vulnerable, production)):
                path.write_text(json.dumps(data))
            result = subprocess.run([sys.executable, str(SCRIPT), *map(str, files)],
                                    capture_output=True, text=True)
        self.assertEqual(result.returncode == 0, ok, result.stdout + result.stderr)

    def test_empty_graph_passes(self):
        self.check_policy(self.report(), self.report(), True)

    def test_removed_transitive_library_fails(self):
        self.check_policy(self.report(), self.report(transitive=[{"id": "SixLabors.ImageSharp"}]), False)

    def test_transitive_high_advisory_fails(self):
        self.check_policy(self.report(transitive=[{
            "id": "Example", "vulnerabilities": [{"severity": "High"}]}]), self.report(), False)

    def test_low_and_moderate_advisories_report_only(self):
        self.check_policy(self.report(top=[{
            "id": "Example", "vulnerabilities": [{"severity": "Low"}, {"severity": "Moderate"}]}]),
            self.report(), True)

    def test_query_error_fails(self):
        vulnerable = self.report()
        vulnerable["problems"] = [{"level": "Error", "text": "advisory source unavailable"}]
        self.check_policy(vulnerable, self.report(), False)
