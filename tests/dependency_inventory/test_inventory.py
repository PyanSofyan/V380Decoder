import copy
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
from dependency_inventory import inventory, verify_report, license_evidence, exact_version

SHA = "a" * 40


class InventoryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.assets = {
            "version": 3,
            "project": {"frameworks": {"net10.0": {
                "dependencies": {"Direct": {"target": "Package", "version": "[1.0.0, )"}},
                "frameworkReferences": {"Microsoft.AspNetCore.App": {"privateAssets": "none"}},
                "downloadDependencies": [{"name": "Runtime.Pack", "version": "[10.0.16, 10.0.16]"}]
            }}, "restore": {"projectPath": "/private/build/foo.csproj"}},
            "packageFolders": {str(self.root): {}},
            "libraries": {"Direct/1.0.0": {"type": "package", "sha512": "hash1"},
                          "Transit/2.0.0": {"type": "package", "sha512": "hash2"},
                          "OtherProject/1.0.0": {"type": "project"}},
            "targets": {"net10.0": {"Direct/1.0.0": {"type": "package", "dependencies": {"Transit": "2.0.0"}},
                                    "Transit/2.0.0": {"type": "package"},
                                    "OtherProject/1.0.0": {"type": "project"}},
                        "net10.0/linux-x64": {"Direct/1.0.0": {"type": "package"},
                                              "Transit/2.0.0": {"type": "package"}}},
        }

    def nuspec(self, name, version, license_xml, namespace=' xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"'):
        base = self.root / name.lower() / version
        base.mkdir(parents=True)
        (base / (name.lower() + ".nuspec")).write_text(
            f'<package{namespace}><metadata><id>{name}</id><version>{version}</version>'
            f'{license_xml}</metadata></package>', encoding="utf-8")
        return base

    def test_graph(self):
        self.nuspec("Direct", "1.0.0", '<license type="expression">MIT OR Apache-2.0</license>')
        report = inventory(self.assets, "portable", SHA, "linux-x64")
        self.assertEqual(len(report["packages"]), 2)
        direct, transitive = report["targets"]["net10.0"]
        self.assertTrue(direct["direct"])
        self.assertFalse(transitive["direct"])
        self.assertEqual(direct["dependency_requirements"], {"Transit": "2.0.0"})
        self.assertEqual(report["packages"][0]["license"]["declared"], "MIT OR Apache-2.0")
        self.assertEqual(report["packages"][1]["license"]["kind"], "review")
        self.assertEqual(report["frameworks"]["net10.0"]["framework_references"], ["Microsoft.AspNetCore.App"])
        self.assertEqual(report["frameworks"]["net10.0"]["download_dependencies"][0]["version"], "10.0.16")
        verify_report(report, "linux-x64", SHA)
        self.assertNotIn(str(self.root), json.dumps(report))
        self.assertNotIn("/private/build", json.dumps(report))

    def test_empty_app_graph_with_framework(self):
        self.assets["libraries"] = {}
        self.assets["targets"] = {"net10.0": {}}
        self.assets["project"]["frameworks"]["net10.0"].pop("dependencies")
        report = inventory(self.assets, "application", SHA)
        self.assertEqual(report["packages"], [])
        self.assertEqual(report["frameworks"]["net10.0"]["framework_references"], ["Microsoft.AspNetCore.App"])

    def test_runtime_pack_license(self):
        self.nuspec("Runtime.Pack", "10.0.16", '<license type="expression">MIT</license>')
        report = inventory(self.assets, "portable", SHA, "linux-x64")
        self.assertEqual(report["frameworks"]["net10.0"]["download_dependencies"][0]["license"]["declared"], "MIT")

    def test_target_alias(self):
        info = self.assets["project"]["frameworks"].pop("net10.0")
        info["targetAlias"] = "net10.0"
        self.assets["project"]["frameworks"][".NETCoreApp,Version=v10.0"] = info
        report = inventory(self.assets, "portable", SHA, "linux-x64")
        self.assertTrue(report["targets"]["net10.0"][0]["direct"])

    def test_v4_net10_graph_all_release_targets(self):
        # NuGet v4 uses aliases as target keys and contains the effective
        # framework property in project.frameworks (SDK 10.0.300+).
        self.assets["version"] = 4
        self.assets["project"]["frameworks"]["net10.0"].update(
            framework="net10.0", targetAlias="net10.0")
        for rid in ("linux-x64", "linux-arm64", "linux-arm", "win-x64", "win-x86"):
            with self.subTest(rid=rid):
                assets = copy.deepcopy(self.assets)
                assets["targets"]["net10.0/" + rid] = assets["targets"].pop("net10.0/linux-x64")
                report = inventory(assets, "portable", SHA, rid)
                self.assertEqual(report["nuget_assets_version"], 4)
                self.assertEqual(report["frameworks"]["net10.0"]["framework"], "net10.0")
                self.assertTrue(report["targets"]["net10.0/" + rid][0]["direct"])
                self.assertFalse(report["targets"]["net10.0/" + rid][1]["direct"])
                self.assertEqual(report["frameworks"]["net10.0"]["download_dependencies"][0]["version"],
                                 "10.0.16")
                verify_report(report, rid, SHA)

    def test_v4_distinct_aliases_of_same_framework(self):
        self.assets["version"] = 4
        info = self.assets["project"]["frameworks"].pop("net10.0")
        self.assets["project"]["frameworks"] = {
            "production": {**info, "framework": "net10.0", "targetAlias": "production"},
            "development": {**info, "framework": "net10.0", "targetAlias": "development",
                            "dependencies": {"Transit": {"target": "Package"}}},
        }
        graph = self.assets["targets"]["net10.0"]
        self.assets["targets"] = {"production": graph, "development": graph,
                                  "production/linux-x64": graph}
        report = inventory(self.assets, "portable", SHA, "linux-x64")
        self.assertTrue(report["targets"]["production"][0]["direct"])
        self.assertFalse(report["targets"]["production"][1]["direct"])
        self.assertFalse(report["targets"]["development"][0]["direct"])
        self.assertTrue(report["targets"]["development"][1]["direct"])
        self.assertEqual(report["frameworks"]["production"]["framework"], "net10.0")
        self.assertEqual(report["frameworks"]["development"]["framework"], "net10.0")

    def test_v4_unknown_target_no_effective_framework_guess(self):
        self.assets["version"] = 4
        info = self.assets["project"]["frameworks"].pop("net10.0")
        self.assets["project"]["frameworks"]["production"] = {
            **info, "framework": "net10.0", "targetAlias": "production"}
        with self.assertRaisesRegex(ValueError, "Unknown target framework"):
            inventory(self.assets, "test", SHA)

    def test_v4_missing_package_folders(self):
        self.assets["version"] = 4
        self.assets["project"]["frameworks"]["net10.0"].update(
            framework="net10.0", targetAlias="net10.0")
        del self.assets["packageFolders"]
        report = inventory(self.assets, "test", SHA)
        self.assertEqual(len(report["packages"]), 2)
        self.assertEqual(report["packages"][0]["license"]["kind"], "review")

    def test_v3_ambiguous_alias_rejected(self):
        info = self.assets["project"]["frameworks"].pop("net10.0")
        self.assets["project"]["frameworks"] = {
            "actual1": {**info, "targetAlias": "net10.0"},
            "actual2": {**info, "targetAlias": "net10.0"},
        }
        with self.assertRaisesRegex(ValueError, "Ambiguous legacy target framework"):
            inventory(self.assets, "test", SHA)

    def test_file_evidence(self):
        base = self.nuspec("Direct", "1.0.0", '<license type="file">LICENSE.txt</license>', "")
        (base / "LICENSE.txt").write_text("terms")
        evidence = license_evidence([self.root], "Direct", "1.0.0")
        self.assertEqual(evidence["kind"], "file")
        self.assertEqual(len(evidence["sha256"]), 64)

    def test_file_escape_rejected(self):
        self.nuspec("Direct", "1.0.0", '<license type="file">../../other</license>')
        (self.root / "other").write_text("outside")
        self.assertEqual(license_evidence([self.root], "Direct", "1.0.0")["kind"], "review")

    def test_legacy_url_not_license_expression(self):
        self.nuspec("Transit", "2.0.0", '<licenseUrl>https://example.org/license</licenseUrl>')
        self.assertEqual(license_evidence([self.root], "Transit", "2.0.0")["kind"], "legacy-url")

    def test_unknown_license(self):
        self.nuspec("Direct", "1.0.0", "")
        self.assertEqual(license_evidence([self.root], "Direct", "1.0.0")["kind"], "review")

    def test_bad_metadata(self):
        base = self.nuspec("Direct", "1.0.0", "")
        (base / "direct.nuspec").write_text("<bad")
        self.assertEqual(license_evidence([self.root], "Direct", "1.0.0")["kind"], "review")

    def test_exact_download_ranges(self):
        for value in ("[10.0.16]", "[10.0.16,10.0.16]", "[10.0.16, 10.0.16]"):
            self.assertEqual(exact_version(value), "10.0.16")
        for value in ("[10.0.16,)", "[10.0.16,10.0.17]", "10.0.16"):
            self.assertIsNone(exact_version(value))

    def test_missing_rid(self):
        with self.assertRaises(ValueError):
            inventory(self.assets, "portable", SHA, "win-x86")

    def test_wrong_report_identity(self):
        report = inventory(self.assets, "portable", SHA, "linux-x64")
        for changed in ({"scope": "test"}, {"source_commit": "b" * 40},
                        {"rid": "win-x86"}, {"targets": {}}):
            with self.assertRaises(ValueError):
                verify_report({**report, **changed}, "linux-x64", SHA)

    def test_missing_library(self):
        del self.assets["libraries"]["Transit/2.0.0"]
        with self.assertRaises(ValueError):
            inventory(self.assets, "test", SHA)

    def test_unknown_schema(self):
        for version in (5, 2, "4", None):
            with self.subTest(version=version):
                self.assets["version"] = version
                with self.assertRaisesRegex(ValueError, "Unsupported NuGet assets schema version"):
                    inventory(self.assets, "test", SHA)

    def test_malformed_identity(self):
        self.assets["libraries"]["../1.0.0"] = {"type": "package"}
        with self.assertRaises(ValueError):
            inventory(self.assets, "test", SHA)


if __name__ == "__main__":
    unittest.main()
