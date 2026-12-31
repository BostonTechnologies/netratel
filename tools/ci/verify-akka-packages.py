"""Check the resolved runtime graph after a solution restore, including transitive packages."""
import json
from pathlib import Path
from xml.etree import ElementTree

root = Path(__file__).resolve().parents[2]
version = ElementTree.parse(root / "Directory.Build.props").findtext(".//AkkaVersion")
tool = json.loads((root / "dotnet-tools.json").read_text())["tools"]["akka.serialization.tools"]
if not version or tool["version"] != version:
    raise SystemExit("Pin Akka.Serialization.Tools to the AkkaVersion in Directory.Build.props")

for project in ("Akka", "API", "Client", "Tests"):
    assets = root / "src/NetRatel" / f"NetRatel.{project}" / "obj/project.assets.json"
    libraries = json.loads(assets.read_text())["libraries"]
    packages = {key for key in libraries if key.startswith(("Akka/", "Akka.")) and not key.startswith("Akka.Analyzers/")}
    if f"Akka/{version}" not in packages or any(key.split("/")[1] != version for key in packages):
        raise SystemExit(f"{project} must resolve Akka.NET {version}, found {sorted(packages)}")
    print(f"{project} resolved {len(packages)} Akka.NET packages at {version}")
