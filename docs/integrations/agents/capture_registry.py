"""Download and hash-verify the immutable NetRatel v1.0.0 SkillServer snapshot."""

import argparse
import hashlib
import io
import json
import re
from pathlib import Path, PurePosixPath
from urllib.parse import urljoin, urlsplit
from urllib.request import HTTPRedirectHandler, build_opener
from zipfile import ZipFile


VERSION = "1.0.0"
MAX_RESPONSE_BYTES = 8 * 1024 * 1024


class NoRedirects(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def get_artifacts(origin):
    opener = build_opener(NoRedirects())
    authority = urlsplit(origin).netloc
    def get(href):
        url = urljoin(origin + "/", href)
        parsed = urlsplit(url)
        if parsed.scheme != "https" or parsed.netloc != authority:
            raise ValueError(f"Unexpected registry origin: {parsed.netloc}")
        with opener.open(url, timeout=15) as response:
            body = response.read(MAX_RESPONSE_BYTES + 1)
        if len(body) > MAX_RESPONSE_BYTES:
            raise ValueError("Registry response exceeds the snapshot limit")
        return body

    links = json.loads(get("/manifest.json"))["versions"]["v1"]
    for kind in ("skills", "subagents"):
        index = json.loads(get(links[kind]["href"]))
        for page in index["pages"]:
            for entry in json.loads(get(page["href"]))["items"]:
                if not re.fullmatch(r"netratel-[a-z0-9-]+", entry["name"]):
                    continue
                versions = json.loads(get(entry["href"]))["versions"]
                record = next(record for record in versions if record["version"] == VERSION)
                info = json.loads(get(record["href"]))
                artifact = info.get("artifact", info)
                payload = get(artifact["url"])
                digest = "sha256:" + hashlib.sha256(payload).hexdigest()
                if artifact["name"] != entry["name"] or digest != artifact["digest"]:
                    raise ValueError(f"Identity or digest mismatch for {entry['name']}")
                yield kind, record, artifact, payload


def write_snapshot(origin, output):
    if output.exists():
        raise FileExistsError(output)
    artifacts = list(get_artifacts(origin))
    counts = {kind: sum(row[0] == kind for row in artifacts) for kind in ("skills", "subagents")}
    if counts != {"skills": 10, "subagents": 10}:
        raise ValueError(f"Unexpected NetRatel v1.0.0 inventory: {counts}")
    files = {}
    inventory = []
    for kind, record, artifact, content in artifacts:
        name = artifact["name"]
        if kind == "subagents":
            files[f"subagents/{name}.md"] = content
        elif artifact["type"] == "skill-md":
            files[f"skills/{name}/SKILL.md"] = content
        else:
            with ZipFile(io.BytesIO(content)) as archive:
                total_bytes = 0
                names = set()
                for member in archive.infolist():
                    parts = PurePosixPath(member.filename).parts
                    if not parts or parts[0] == "/" or ".." in parts or "\\" in member.filename or ":" in member.filename:
                        raise ValueError(f"Unexpected archive path for {name}")
                    total_bytes += member.file_size
                    if total_bytes > MAX_RESPONSE_BYTES:
                        raise ValueError(f"Expanded archive exceeds limit for {name}")
                    if not member.is_dir():
                        if member.filename in names:
                            raise ValueError(f"Duplicate archive member for {name}")
                        names.add(member.filename)
                        files[f"skills/{name}/{member.filename}"] = archive.read(member)
        inventory.append({"kind": kind, "name": name, "version": VERSION,
                          "publishedAt": record["publishedAt"], "digest": artifact["digest"]})
    output.mkdir(parents=True)
    for relative, content in files.items():
        destination = output.joinpath(*PurePosixPath(relative).parts)
        destination.parent.mkdir(parents=True, exist_ok=True)
        with destination.open("xb") as handle:
            handle.write(content)
    (output / "manifest.json").write_text(json.dumps(inventory, indent=2) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    server = urlsplit(args.server)
    if server.scheme != "https" or not server.hostname or server.username is not None or server.path not in ("", "/") or server.query or server.fragment:
        parser.error("--server must be an HTTPS origin with no credentials or path")
    write_snapshot(args.server.rstrip("/"), args.output)


if __name__ == "__main__":
    main()
