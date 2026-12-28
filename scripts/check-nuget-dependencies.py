"""Reject high/critical NuGet advisories and removed production dependencies."""
import json
import sys
from pathlib import Path


def packages(report):
    for project in report["projects"]:
        for framework in project.get("frameworks", []):
            for key in ("topLevelPackages", "transitivePackages"):
                yield from framework.get(key, [])


def main():
    vulnerable, production = (json.loads(Path(path).read_text(encoding="utf-8-sig"))
                              for path in sys.argv[1:])
    names = {p["id"].lower() for p in packages(production)}
    forbidden = {"sixlabors.imagesharp", "h264sharp"} & names
    if forbidden:
        raise SystemExit(f"Removed production packages are present: {sorted(forbidden)}")
    high = []
    for package in packages(vulnerable):
        for advisory in package.get("vulnerabilities", []):
            severity = str(advisory["severity"]).lower()
            line = f"{package['id']}: {severity} {advisory.get('advisoryurl', '')}"
            print(line)
            if severity not in {"low", "moderate", "0", "1"}:
                high.append(line)
    if high:
        raise SystemExit("High, critical or unknown severity NuGet advisories detected")
    # Fail closed if NuGet reported an error while querying an advisory source.
    for report in (vulnerable, production):
        for scope in (report, *report["projects"]):
            for issue in scope.get("problems", []):
                if str(issue.get("level", "")).lower() == "error":
                    raise SystemExit(f"NuGet query failed: {issue}")
    print("NuGet dependency policy passed")


if __name__ == "__main__":
    main()
