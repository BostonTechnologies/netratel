"""Build the three NetRatel agent downloads from the checked-in definitions."""

import argparse
import hashlib
import json
import re
import tomllib
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parent
ENDPOINT = "https://netratel.example.com/mcp"
NAME = "netratel"
DESCRIPTION = "Operate and investigate authorized NetRatel environments."
FRONTMATTER = re.compile(r"\A---\n(.*?)\n---\n\n(.*)\Z", re.DOTALL)


def document(path):
    match = FRONTMATTER.fullmatch(path.read_text(encoding="utf-8"))
    if not match:
        raise ValueError(f"Invalid agent frontmatter: {path}")
    metadata, body = match.groups()
    fields = dict(re.findall(r'^[ \t]*([A-Za-z]+):[ \t]+(.+)$', metadata, re.MULTILINE))
    return fields, body


def checked_definitions():
    skills = {str(path.relative_to(ROOT).as_posix()): path.read_bytes()
              for path in sorted((ROOT / "skills").glob("*/SKILL.md"))}
    agents = {}
    versions = set()
    for path in sorted((ROOT / "subagents").glob("*.md")):
        metadata, body = document(path)
        if metadata["name"] != path.stem or metadata["modelRole"] != "Main":
            raise ValueError(f"Invalid specialist: {path}")
        agents[path.stem] = (metadata["description"].strip('"'), body)
    routes = set()
    for relative_path in skills:
        metadata, _ = document(ROOT / relative_path)
        if metadata["name"] != Path(relative_path).parent.name:
            raise ValueError(f"Invalid skill name: {relative_path}")
        routes.add(metadata["subagent"])
        versions.add(metadata["version"].strip('"'))
    if not skills or len(skills) != len(agents) or routes != set(agents):
        raise ValueError("Each skill must route to one matching subagent")
    if len(versions) != 1 or not re.fullmatch(r"\d+\.\d+\.\d+", next(iter(versions))):
        raise ValueError("Skills must specify one valid package version")
    return skills, agents, versions.pop()


def json_bytes(value):
    return (json.dumps(value, indent=2) + "\n").encode("utf-8")


def write_zip(path, entries):
    with ZipFile(path, "w", compression=ZIP_DEFLATED, compresslevel=9) as archive:
        for name, content in sorted(entries.items()):
            info = ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            info.compress_type = ZIP_DEFLATED
            archive.writestr(info, content, compresslevel=9)
    with ZipFile(path) as archive:
        if archive.testzip() is not None or set(archive.namelist()) != set(entries):
            raise ValueError(f"ZIP verification failed: {path}")


def make_packages(output):
    skills, agents, version = checked_definitions()
    readme = {"README.md": (ROOT / "INSTALL.md").read_bytes()}
    raw_agents = {f"subagents/{name}.md": (ROOT / "subagents" / f"{name}.md").read_bytes()
                  for name in agents}
    manifest = {"name": NAME, "version": version, "description": DESCRIPTION,
                "author": {"name": "Boston Technologies"}}

    codex_prefix = "plugins/netratel/"
    codex = {
        **readme,
        **{codex_prefix + path: data for path, data in skills.items()},
        ".agents/plugins/marketplace.json": json_bytes({
            "name": "netratel-local",
            "interface": {"displayName": "NetRatel local plugins"},
            "plugins": [{"name": NAME, "source": {"source": "local", "path": "./plugins/netratel"}}],
        }),
        codex_prefix + ".codex-plugin/plugin.json": json_bytes({
            **manifest, "skills": "./skills/", "mcpServers": "./.mcp.json",
            "interface": {"displayName": "NetRatel", "shortDescription": "NetRatel operator workflows",
                          "longDescription": DESCRIPTION, "developerName": "Boston Technologies",
                          "category": "Developer Tools", "capabilities": ["Interactive", "Read"],
                          "websiteURL": "https://netratel.bostec.co.za/"},
        }),
        codex_prefix + ".mcp.json": json_bytes({"mcpServers": {NAME: {
            "url": ENDPOINT, "bearer_token_env_var": "NETRATEL_MCP_BEARER_TOKEN",
        }}}),
    }
    for name, (description, body) in agents.items():
        value = (f"name = {json.dumps(name, ensure_ascii=False)}\n"
                 f"description = {json.dumps(description, ensure_ascii=False)}\n"
                 f"developer_instructions = {json.dumps(body, ensure_ascii=False)}\n")
        tomllib.loads(value)
        codex[f"codex-agents/{name}.toml"] = value.encode("utf-8")

    claude = {
        **readme,
        **skills,
        ".claude-plugin/plugin.json": json_bytes({
            **manifest,
            "userConfig": {
                "mcp_url": {"type": "string", "title": "NetRatel MCP URL",
                            "description": "Canonical HTTPS URL ending in /mcp", "required": True},
                "mcp_bearer": {"type": "string", "title": "NetRatel MCP bearer",
                               "description": "Scoped HTTP MCP integration credential",
                               "required": True, "sensitive": True},
            },
        }),
        ".mcp.json": json_bytes({"mcpServers": {NAME: {
            "type": "http", "url": "${user_config.mcp_url}",
            "headers": {"Authorization": "Bearer ${user_config.mcp_bearer}"},
        }}}),
    }
    for name, (description, body) in agents.items():
        claude[f"agents/{name}.md"] = (
            f"---\nname: {name}\ndescription: {json.dumps(description, ensure_ascii=False)}\n---\n\n{body}"
        ).encode("utf-8")

    packages = {
        "netratel-agent-assets.zip": {**readme, **skills, **raw_agents},
        "netratel-claude-plugin.zip": claude,
        "netratel-codex-plugin.zip": codex,
    }
    output.mkdir(parents=True, exist_ok=True)
    checksums = []
    for name, entries in sorted(packages.items()):
        target = output / name
        write_zip(target, entries)
        checksums.append(f"{hashlib.sha256(target.read_bytes()).hexdigest()}  {name}")
    (output / "SHA256SUMS").write_text("\n".join(checksums) + "\n", encoding="ascii", newline="\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    make_packages(parser.parse_args().output)


if __name__ == "__main__":
    main()
