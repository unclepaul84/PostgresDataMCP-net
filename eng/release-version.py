import re
import sys

tag = sys.argv[1]
if not re.fullmatch(r"v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?", tag):
    raise SystemExit("Expected a version tag such as v1.2.3 or v1.2.3-rc.1.")
print(f"version={tag[1:]}")
