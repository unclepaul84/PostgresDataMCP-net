import pathlib
import sys
import xml.etree.ElementTree as ET
import zipfile

directory, version = pathlib.Path(sys.argv[1]), sys.argv[2]
for package in ("PostgresDataMCP.Contracts", "PostgresDataMCP"):
    path = directory / f"{package}.{version}.nupkg"
    with zipfile.ZipFile(path) as archive:
        names = archive.namelist()
        if f"lib/net10.0/{package}.dll" not in names or "README.md" not in names:
            raise SystemExit(f"Missing library or README in {path}.")
        if any("KGA." in name or "Tests.dll" in name or "Host.dll" in name for name in names):
            raise SystemExit(f"Unintended binaries in {path}.")
        spec = ET.XML(archive.read(f"{package}.nuspec"))
        license_metadata = spec.find(".//{*}metadata/{*}license")
        if license_metadata is None or license_metadata.attrib.get("type") != "expression" or license_metadata.text != "MIT":
            raise SystemExit(f"Missing MIT license expression in {path}.")
        dependencies = list(spec.findall(".//{*}dependency"))
        if any("mysql" in d.attrib["id"].lower() or d.attrib["id"].startswith("KGA.") for d in dependencies):
            raise SystemExit(f"Unintended dependencies in {path}.")
        if package == "PostgresDataMCP":
            contracts = next((d for d in dependencies if d.attrib["id"] == "PostgresDataMCP.Contracts"), None)
            if contracts is None or version not in contracts.attrib["version"]:
                raise SystemExit("Hosting package must depend on the matching contracts version.")
    print(f"Verified {path.name}.")
