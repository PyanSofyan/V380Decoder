"""Inventory resolved NuGet restore inputs and declared license evidence.

This is not a scanner of the final trimmed executable, nor a license decision.
Never copy the raw assets file (it contains machine-specific paths/sources).
"""
import argparse
import hashlib
import json
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

REPORT_NAME = "V380Decoder-dependencies.json"
RIDS = ("linux-x64", "linux-arm64", "linux-arm", "win-x64", "win-x86")
PART = re.compile(r"[A-Za-z0-9][A-Za-z0-9._+-]*\Z")


def split_package(key):
    parts = key.split("/")
    if len(parts) != 2 or not all(PART.fullmatch(p) for p in parts):
        raise ValueError(f"Invalid package identity: {key!r}")
    return tuple(parts)


def license_evidence(folders, package_id, version):
    """Read only the restored package's own nuspec; do not follow license URLs."""
    relative = Path(package_id.lower(), version.lower())
    for folder in folders:
        root = (Path(folder) / relative).resolve()
        manifest = root / (package_id.lower() + ".nuspec")
        if not manifest.is_file():
            continue
        try:
            metadata = ET.parse(manifest).getroot().find("{*}metadata")
            if metadata is None:
                raise ValueError("Missing metadata")
            declared_id = metadata.findtext("{*}id", "").strip()
            if declared_id.casefold() != package_id.casefold():
                raise ValueError("Package metadata identity mismatch")
            license_node = metadata.find("{*}license")
            value = (license_node.text or "").strip() if license_node is not None else ""
            kind = license_node.get("type") if license_node is not None else None
            if value and kind == "expression":
                return {"kind": "expression", "declared": value}
            if value and kind == "file":
                path = (root / value.replace("\\", "/")).resolve()
                if not path.is_relative_to(root) or not path.is_file():
                    return {"kind": "review", "reason": "license file absent or unsafe"}
                return {"kind": "file", "declared": path.relative_to(root).as_posix(),
                        "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}
            url = metadata.findtext("{*}licenseUrl", "").strip()
            if url:
                # A deprecated URL is evidence only, not a resolved SPDX expression.
                return {"kind": "legacy-url", "declared": url}
            return {"kind": "review", "reason": "no declared license"}
        except (ET.ParseError, OSError, ValueError):
            return {"kind": "review", "reason": "invalid or unreadable package metadata"}
    return {"kind": "review", "reason": "package metadata not in restored cache"}


def exact_version(value):
    """NuGet downloadDependencies may specify an exact range [v, v] or [v]."""
    match = re.fullmatch(r"\[\s*([^,\s\]]+)\s*(?:,\s*([^,\s\]]+)\s*)?\]", value)
    if match and (match[2] is None or match[1] == match[2]) and PART.fullmatch(match[1]):
        return match[1]
    return None


def inventory(assets, scope, source_commit, rid=None):
    if not re.fullmatch("[0-9a-f]{40}", source_commit):
        raise ValueError("Expected complete source commit SHA")
    assets_version = assets.get("version")
    # SDK analysis level 10.0.300+ writes v4, whose target and framework
    # keys are target aliases. Keep v3 support for older SDKs.
    if type(assets_version) is not int or assets_version not in (3, 4):
        raise ValueError(f"Unsupported NuGet assets schema version: {assets_version!r}")
    frameworks = assets["project"]["frameworks"]
    targets = assets["targets"]
    # NuGet omits packageFolders when no cache directories are recorded.
    folders = assets.get("packageFolders", {})
    libraries = assets["libraries"]
    if not frameworks or not targets:
        raise ValueError("Empty NuGet restore graph")
    if rid and not any(target.endswith("/" + rid) for target in targets):
        raise ValueError(f"No restored target for {rid}")

    packages = {}
    for key, library in sorted(libraries.items()):
        if library.get("type") != "package":
            continue
        package_id, version = split_package(key)
        packages[key] = {"id": package_id, "version": version,
                         "restore_sha512": library.get("sha512"),
                         "license": license_evidence(folders, package_id, version)}

    framework_report = {}
    # v4 uses the serialized framework key directly. Do not combine aliases
    # that refer to the same effective framework: their dependencies may differ.
    legacy_aliases = {}
    for name, info in sorted(frameworks.items()):
        if assets_version == 3 and info.get("targetAlias"):
            legacy_aliases.setdefault(info["targetAlias"], []).append(name)
        declared = info.get("dependencies", {})
        downloads = []
        for download in sorted(info.get("downloadDependencies", []), key=lambda d: d["name"]):
            package_id = download["name"]
            requested = download["version"]
            version = exact_version(requested)
            entry = {"id": package_id, "requested": requested, "version": version}
            if version:
                split_package(package_id + "/" + version)
                entry["license"] = license_evidence(folders, package_id, version)
            else:
                entry["license"] = {"kind": "review", "reason": "download version not exact"}
            downloads.append(entry)
        framework_report[name] = {
            "framework": info.get("framework", name),
            "direct_dependencies": sorted(declared),
            "framework_references": sorted(info.get("frameworkReferences", {})),
            "download_dependencies": downloads,
        }

    target_report = {}
    for target, graph in sorted(targets.items()):
        framework = target.split("/", 1)[0]
        framework_key = framework
        if framework_key not in frameworks and assets_version == 3:
            candidates = legacy_aliases.get(framework, [])
            if len(candidates) == 1:
                framework_key = candidates[0]
            elif len(candidates) > 1:
                raise ValueError(f"Ambiguous legacy target framework: {framework}")
        if framework_key not in frameworks:
            raise ValueError(f"Unknown target framework: {framework}")
        direct = {name.casefold() for name in frameworks[framework_key].get("dependencies", {})}
        entries = []
        for key, node in sorted(graph.items()):
            if node.get("type") != "package":
                continue
            if key not in packages:
                raise ValueError(f"Package missing from restore libraries: {key}")
            entries.append({"package": key, "direct": packages[key]["id"].casefold() in direct,
                            "dependency_requirements": node.get("dependencies", {})})
        target_report[target] = entries

    return {"schema_version": 1, "scope": scope, "source_commit": source_commit,
            "rid": rid, "inventory_type": "nuget-restore-inputs",
            "nuget_assets_version": assets_version,
            "frameworks": framework_report, "targets": target_report,
            "packages": list(packages.values())}


def verify_report(report, rid, source_commit):
    """Verify identity, scope and expected target without requiring a package cache."""
    if (rid not in RIDS or not re.fullmatch("[0-9a-f]{40}", source_commit)
            or report.get("schema_version") != 1
            or report.get("inventory_type") != "nuget-restore-inputs"
            or report.get("scope") != "portable"
            or report.get("rid") != rid
            or report.get("source_commit") != source_commit
            or not any(name.endswith("/" + rid) for name in report.get("targets", {}))):
        raise ValueError("Portable dependency inventory identity or target mismatch")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--assets", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--scope", required=True, choices=("application", "test", "portable"))
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--rid", choices=RIDS)
    args = parser.parse_args()
    if (args.scope == "portable") != bool(args.rid):
        parser.error("--rid is required for portable scope only")
    report = inventory(json.loads(args.assets.read_text(encoding="utf-8-sig")),
                       args.scope, args.source_commit, args.rid)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(report, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    evidence = [package["license"] for package in report["packages"]]
    evidence += [download["license"] for framework in report["frameworks"].values()
                 for download in framework["download_dependencies"]]
    review = sum(item["kind"] in {"review", "legacy-url", "file"} for item in evidence)
    print(f"{args.scope}: {len(report['packages'])} dependency packages; "
          f"{review} license records require manual review (declared expressions also need approval)")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError) as exc:
        sys.exit(f"Dependency inventory: {exc}")
