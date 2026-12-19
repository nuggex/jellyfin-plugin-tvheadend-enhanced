"""Package the tested DLL and generate Jellyfin's repository manifest."""

import argparse
from datetime import datetime, timezone
from hashlib import md5
import json
from pathlib import Path
import re
import xml.etree.ElementTree as ET
from zipfile import ZIP_DEFLATED, ZipFile

import yaml


ROOT = Path(__file__).resolve().parents[1]
RELEASES = "https://github.com/nuggex/jellyfin-plugin-tvheadend-enhanced/releases/download"


def version_number(value):
    if not re.fullmatch(r"[0-9]+(?:\.[0-9]+){3}", value):
        raise ValueError(f"Expected a four-part version, got {value!r}")
    return tuple(map(int, value.split(".")))


def package(tag, previous, output):
    metadata = yaml.safe_load((ROOT / "build.yaml").read_text(encoding="utf-8"))
    version = metadata["version"]
    current = version_number(version)
    if tag and tag != f"v{version}":
        raise ValueError("Release tag must match build.yaml")

    props = ET.parse(ROOT / "Directory.Build.props")
    for field in ("Version", "AssemblyVersion", "FileVersion"):
        if props.findtext(f"PropertyGroup/{field}") != version:
            raise ValueError(f"{field} in Directory.Build.props must match build.yaml")

    project = ET.parse(ROOT / "TVHeadEnd/TVHeadEnd.csproj")
    controller = project.find(".//PackageReference[@Include='Jellyfin.Controller']")
    if metadata["targetAbi"] != controller.get("Version") + ".0":
        raise ValueError("targetAbi must match the referenced Jellyfin.Controller version")

    entry = {k: metadata[k] for k in ("guid", "name", "description", "overview", "owner", "category")}
    history = []
    if previous:
        old, = json.loads(previous.read_text(encoding="utf-8"))
        if old["guid"] != entry["guid"]:
            raise ValueError("Previous manifest belongs to a different plugin")
        history = old["versions"]
        if not history or any(version_number(v["version"]) >= current for v in history):
            raise ValueError("Publish a higher version than the previous release")

    output.mkdir(parents=True, exist_ok=True)
    archive = output / f"TVHeadEnd_{version}.zip"
    dll = ROOT / "TVHeadEnd/bin/Release" / metadata["framework"] / "TVHeadEnd.dll"
    # Use an explicit allowlist. No local configuration, debug symbols or host assemblies.
    with ZipFile(archive, "w", compression=ZIP_DEFLATED) as bundle:
        bundle.write(dll, "TVHeadEnd.dll")
        bundle.write(ROOT / "LICENSE", "LICENSE")

    entry["versions"] = [{
        "version": version,
        "changelog": metadata["changelog"],
        "targetAbi": metadata["targetAbi"],
        "sourceUrl": f"{RELEASES}/v{version}/{archive.name}",
        # Jellyfin requires an MD5 checksum of the exact ZIP it downloads.
        "checksum": md5(archive.read_bytes(), usedforsecurity=False).hexdigest(),
        "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }, *history]
    manifest = output / "manifest.json"
    manifest.write_text(json.dumps([entry], indent=2) + "\n", encoding="utf-8")
    print(f"Created {archive.name} and {manifest.name} ({len(entry['versions'])} versions)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tag")
    parser.add_argument("--previous", type=Path)
    parser.add_argument("--output", type=Path, default=ROOT / "dist")
    args = parser.parse_args()
    package(args.tag, args.previous, args.output)
