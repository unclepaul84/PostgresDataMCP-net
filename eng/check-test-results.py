import pathlib
import sys
import xml.etree.ElementTree as ET

reports = list(pathlib.Path(sys.argv[1]).rglob("*.trx"))
if not reports:
    raise SystemExit("No TRX test reports were produced.")
executed = 0
for report in reports:
    root = ET.parse(report).getroot()
    counters = root.find(".//{*}Counters")
    if counters is None:
        raise SystemExit(f"No test counters in {report}.")
    total = int(counters.attrib["total"])
    passed = int(counters.attrib["passed"])
    if total == 0 or passed != total:
        raise SystemExit(f"{report}: every test must execute and pass ({passed}/{total}).")
    executed += total
print(f"All {executed} tests executed and passed.")
