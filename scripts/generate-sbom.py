#!/usr/bin/env python3
"""Write a CycloneDX-style component inventory from the actual restore graph."""
import json
import subprocess
import sys
import uuid
from datetime import datetime, timezone

PROJECTS = [
    "src/Bridge.Core/Bridge.Core.csproj",
    "src/Bridge.Engines/Bridge.Engines.csproj",
    "src/Bridge.Mcp/Bridge.Mcp.csproj",
    "src/Bridge.Desktop/Bridge.Desktop.csproj",
    "src/Bridge.Server/Bridge.Server.csproj",
    "src/Bridge.Dashboard/Bridge.Dashboard.csproj",
    "src/Bridge.Elevated/Bridge.Elevated.csproj",
    "tests/Bridge.Tests/Bridge.Tests.csproj",
]

components = {}
for project in PROJECTS:
    result = subprocess.run(["dotnet", "list", project, "package", "--include-transitive", "--format", "json"],
                            capture_output=True, text=True)
    if result.returncode != 0:
        print("could not read packages for " + project + ": " + result.stderr[:200], file=sys.stderr)
        continue
    try:
        payload = json.loads(result.stdout)
    except Exception:
        continue
    for framework in payload.get("projects", []):
        for package in framework.get("frameworks", []):
            for entry in package.get("topLevelPackages", []) + package.get("transitivePackages", []):
                key = (entry["id"], entry["resolvedVersion"])
                components[key] = {"name": entry["id"], "version": entry["resolvedVersion"]}

sbom = {
    "bomFormat": "CycloneDX",
    "specVersion": "1.5",
    "serialNumber": "urn:uuid:" + str(uuid.uuid4()),
    "version": 1,
    "metadata": {
        "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "component": {
            "type": "application",
            "name": "InstinctDirectBridgeX",
            "version": "0.1.0-pre",
            "description": "Windows MCP bridge: local desktop, shell, filesystem, process, network and task control over Streamable HTTP with OAuth 2.1 PKCE."
        },
        "tools": [{"vendor": "Instinct", "name": "generate-sbom.py", "version": "1"}]
    },
    "components": [
        {"type": "library", "name": name, "version": version, "purl": "pkg:nuget/" + name + "@" + version}
        for (name, version) in sorted(components)
    ],
}

with open("docs/SBOM.json", "w") as handle:
    json.dump(sbom, handle, indent=2)
print("wrote docs/SBOM.json with " + str(len(sbom["components"])) + " components")
