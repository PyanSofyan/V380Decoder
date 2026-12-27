"""A VSTest adapter migration must not silently stop discovering tests."""
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[1]
# Each Fact or Theory must contribute at least one test to the run.
minimum = sum(len(re.findall(r"^\s*\[(?:Fact|Theory)(?:\(|\])", path.read_text(encoding="utf-8-sig"), re.M))
              for path in (root / "tests/V380Decoder.Tests").rglob("*.cs")
              if "obj" not in path.relative_to(root).parts and "bin" not in path.relative_to(root).parts)
summary = ET.parse(sys.argv[1]).find(".//{*}Counters")
if summary is None or minimum == 0:
    raise SystemExit("Missing test discovery evidence")
total = int(summary.attrib["total"])
executed = int(summary.attrib["executed"])
if total < minimum or executed < minimum:
    raise SystemExit(f"Test discovery regression: total={total}, executed={executed}, minimum={minimum}")
print(f"Test discovery: {total} discovered, {executed} executed (minimum: {minimum})")
