#!/usr/bin/env python3
"""Explicit owner-operated promotion. Never invoked by PR or rehearsal workflows."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import tarfile
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

ROOT = Path(os.environ.get("NETRATEL_RELEASE_SOURCE_ROOT", Path(__file__).resolve().parents[2])).resolve()
REPOSITORY = "BostonTechnologies/netratel"
COMPONENTS = ("api", "web", "migrations", "mcp-http", "client")
IMAGE_VARIABLES = {name: "NETRATEL_" + name.upper().replace("-", "_") + "_IMAGE" for name in COMPONENTS}
# Container package repositories are a public compatibility contract. A release
# version is represented only by an immutable tag and digest, never by a new
# package name or a CI/test identity.
PACKAGE_NAMES = {name: f"netratel-{name}" for name in COMPONENTS}
IMAGE_REPOSITORIES = {
    name: f"ghcr.io/bostontechnologies/{package_name}"
    for name, package_name in PACKAGE_NAMES.items()
}
PUBLICATION_WORKFLOW = ".github/workflows/release-publish.yml"
REGISTRY_ACCEPT = (
    "application/vnd.oci.image.index.v1+json, application/vnd.oci.image.manifest.v1+json, "
    "application/vnd.docker.distribution.manifest.list.v2+json, application/vnd.docker.distribution.manifest.v2+json"
)


def release_image_tag(component, version):
    """Return the sole release tag permitted for an approved image repository."""
    return f"{IMAGE_REPOSITORIES[component]}:{version}"


def product_version():
    return run("python3", str(Path(__file__).with_name("product-version.py")))


def run(*command, env=None):
    try:
        return subprocess.run(command, cwd=ROOT, env=env, check=True, text=True, capture_output=True).stdout.strip()
    except subprocess.CalledProcessError as error:
        detail = (error.stderr or error.stdout or "").strip()[-1600:]
        detail = re.sub(r"(?i)(password|secret|token|authorization)([=:]\s*)\S+", r"\1\2[redacted]", detail)
        raise ValueError(f"Command failed ({' '.join(command[:3])}, exit {error.returncode}): {detail or 'no captured diagnostics'}") from error


def json_pages(value):
    """Parse the consecutive JSON values emitted by ``gh api --paginate``."""
    decoder = json.JSONDecoder()
    pages = []
    remaining = value.lstrip()
    while remaining:
        page, end = decoder.raw_decode(remaining)
        if not isinstance(page, list):
            raise ValueError("Paginated GitHub API response must contain JSON arrays")
        pages.append(page)
        remaining = remaining[end:].lstrip()
    return pages


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def client_archive_targets():
    targets = {"linux-x64": "tar.gz", "win-x64": "zip", "osx-arm64": "tar.gz"}
    profile = ROOT / "src/NetRatel/NetRatel.Client/Properties/PublishProfiles/linux-musl-x64.pubxml"
    # Publication tooling also handles earlier tags. Use the approved source's
    # publish profile to identify the required Alpine target.
    if profile.is_file():
        targets["linux-musl-x64"] = "tar.gz"
    return targets


def required_artifacts(version):
    targets = client_archive_targets()
    return [
        f"netratel-cli-{version}-linux-x64.tar.gz", f"NetRatel.Cli.{version}.nupkg",
        f"netratel-mcp-stdio-{version}-linux-x64.tar.gz", f"netratel-compose-{version}.tar.gz",
        f"netratel-{version}.spdx.json",
        f"netratel-mcp-stdio-{version}-win-x64.zip", f"netratel-mcp-stdio-{version}-win-x64.spdx.json",
        *[f"netratel-client-{version}-{runtime}.{extension}" for runtime, extension in targets.items()],
        *[f"netratel-client-{version}-{runtime}.spdx.json" for runtime in targets],
    ]


def artifact_group(name, version):
    for runtime, extension in client_archive_targets().items():
        group = f"netratel-client-{version}-{runtime}"
        if name in (f"{group}.{extension}", f"{group}.spdx.json"):
            return group
    windows_mcp = f"netratel-mcp-stdio-{version}-win-x64"
    if name in (f"{windows_mcp}.zip", f"{windows_mcp}.spdx.json"):
        return windows_mcp
    return f"netratel-{version}-linux-x64"


def stage(inputs, output, version):
    if output.exists():
        raise ValueError("Staging output must be a new directory")
    if not inputs.is_dir() or any(path.is_symlink() for path in inputs.rglob("*")):
        raise ValueError("Input artifacts must not contain symlinks")
    found = {}
    # Verify the original per-job checksums before flattening their downloadable assets.
    for sums in inputs.rglob("SHA256SUMS"):
        for line in sums.read_text().splitlines():
            expected, name = line.split(maxsplit=1)
            name = name.lstrip("*")
            if Path(name).name != name or not re.fullmatch("[a-f0-9]{64}", expected):
                raise ValueError("Input checksums must contain flat safe basenames")
            path = sums.parent / name
            if not path.is_file() or sha256(path) != expected:
                raise ValueError(f"Missing/corrupt input artifact: {name}")
            if name in found and sha256(found[name]) != expected:
                raise ValueError(f"Conflicting input artifact: {name}")
            found[name] = path
    expected_names = required_artifacts(version)
    missing = set(expected_names) - found.keys()
    if missing:
        raise ValueError(f"Missing required artifacts: {', '.join(sorted(missing))}")
    output.mkdir(parents=True)
    for name in expected_names:
        shutil.copy2(found[name], output / name)
    checksums(output)


def checksums(directory):
    files = sorted(path for path in directory.iterdir() if path.is_file() and path.name != "SHA256SUMS")
    atomic_write(directory / "SHA256SUMS", "".join(f"{sha256(path)}  {path.name}\n" for path in files))


def atomic_write(path, text):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile("w", dir=path.parent, prefix=f".{path.name}.", delete=False) as target:
        target.write(text)
        temporary = Path(target.name)
    os.replace(temporary, path)


def atomic_json(path, value):
    atomic_write(path, json.dumps(value, indent=2) + "\n")


def verify_staged(directory, version, allow_candidate=False):
    if not directory.is_dir() or any(path.is_symlink() or not path.is_file() for path in directory.iterdir()):
        raise ValueError("Staged output must contain only direct regular files")
    listed = set()
    for line in (directory / "SHA256SUMS").read_text().splitlines():
        expected, name = line.split(maxsplit=1)
        name = name.lstrip("*")
        if Path(name).name != name or not re.fullmatch("[a-f0-9]{64}", expected) or name in listed:
            raise ValueError("Malformed staged checksum entry")
        path = directory / name
        if not path.is_file() or sha256(path) != expected:
            raise ValueError(f"Staged artifact changed or missing: {name}")
        listed.add(name)
    if not set(required_artifacts(version)).issubset(listed):
        raise ValueError("Staged checksums omit required artifacts")
    allowed = set(required_artifacts(version)) | {"SHA256SUMS"}
    if allow_candidate:
        allowed.add("publication.candidate.json")
    unexpected = {path.name for path in directory.iterdir() if path.is_file()} - allowed
    if unexpected:
        raise ValueError(f"Staged output contains unexpected files: {', '.join(sorted(unexpected))}")
    return {name: sha256(directory / name) for name in required_artifacts(version)}


def verify_pristine_staged(directory, version, input_receipt):
    """Verify every staged byte against its authenticated workflow receipt."""
    hashes = verify_staged(directory, version)
    expected = {name: item["sha256"] for name, item in input_receipt["files"].items()}
    if hashes != expected:
        raise ValueError("Staged artifact differs from the authenticated input receipt")
    return hashes


def safe_artifact_path(value):
    if not isinstance(value, str) or not value or "\\" in value:
        raise ValueError("Input receipt has an unsafe artifact-relative path")
    path = Path(value)
    if path.is_absolute() or any(part in {"", ".", ".."} for part in path.parts):
        raise ValueError("Input receipt has an unsafe artifact-relative path")
    return path


def validate_input_receipt_identity(receipt, version, revision):
    expected = required_artifacts(version)
    if (receipt.get("repository"), receipt.get("workflow"), receipt.get("productVersion"), receipt.get("headSha")) != (
            REPOSITORY, ".github/workflows/release-build.yml", version, revision):
        raise ValueError("Input receipt does not identify the approved repository, workflow, version, and commit")
    if not isinstance(receipt.get("runId"), int) or not isinstance(receipt.get("attempt"), int):
        raise ValueError("Input receipt must identify a workflow run and attempt")
    files = receipt.get("files")
    if not isinstance(files, dict) or set(files) != set(expected):
        raise ValueError("Input receipt must bind every required artifact exactly once")
    artifact_paths = set()
    for name, item in files.items():
        if not isinstance(item, dict) or not isinstance(item.get("artifact"), str) or \
                not isinstance(item.get("artifactId"), int) or item["artifactId"] <= 0 or \
                not re.fullmatch("sha256:[a-f0-9]{64}", item.get("artifactDigest", "")) or \
                not re.fullmatch("[a-f0-9]{64}", item.get("sha256", "")):
            raise ValueError(f"Input receipt has an invalid identity for {name}")
        relative = safe_artifact_path(item.get("path"))
        identity = (item["artifactId"], relative.as_posix())
        if identity in artifact_paths:
            raise ValueError("Input receipt selects the same artifact path more than once")
        artifact_paths.add(identity)
    return files


def download_artifact(artifact_id, destination):
    """Download an immutable Actions artifact ZIP without name-based selection."""
    if not isinstance(artifact_id, int) or artifact_id <= 0:
        raise ValueError("Artifact download requires a positive immutable artifact ID")
    runner_temp = os.environ.get("RUNNER_TEMP") if os.environ.get("GITHUB_ACTIONS") == "true" else None
    cache = Path(runner_temp) / "netratel-release-zips" / f"{artifact_id}.zip" if runner_temp else None
    if cache is not None and cache.is_file() and not cache.is_symlink():
        # Every consumer rechecks these bytes against the authenticated ZIP digest.
        shutil.copyfile(cache, destination)
        return
    for attempt in range(3):
        try:
            with destination.open("wb") as output:
                subprocess.run(
                    ("gh", "api", f"repos/{REPOSITORY}/actions/artifacts/{artifact_id}/zip"),
                    cwd=ROOT, stdout=output, stderr=subprocess.PIPE, check=True)
        except subprocess.CalledProcessError as error:
            detail = (error.stderr or b"").decode(errors="replace").strip()[-1600:]
            if attempt == 2 or not re.search(r"\bHTTP (502|503|504)\b", detail):
                detail = re.sub(r"https?://\S+\?\S+", "[download URL]", detail)
                detail = re.sub(r"(?i)(password|secret|token|authorization)([=:]\s*)\S+", r"\1\2[redacted]", detail)
                raise ValueError(f"Artifact ZIP download failed ({artifact_id}): {detail or 'no captured diagnostics'}") from error
        else:
            if cache is not None:
                cache.parent.mkdir(parents=True, exist_ok=True)
                with tempfile.NamedTemporaryFile(dir=cache.parent, delete=False) as cached, destination.open("rb") as source:
                    shutil.copyfileobj(source, cached)
                os.replace(cached.name, cache)
            return
        time.sleep(2 ** attempt)


def extract_artifact(zip_path, destination):
    """Safely extract one Actions ZIP under its own authenticated artifact root."""
    with zipfile.ZipFile(zip_path) as archive:
        seen = set()
        members = archive.infolist()
        for member in members:
            relative = safe_artifact_path(member.filename.rstrip("/")) if not member.is_dir() else Path(member.filename.rstrip("/"))
            if not member.is_dir() and relative.as_posix() in seen:
                raise ValueError("Authenticated artifact ZIP has duplicate file paths")
            if not member.is_dir():
                seen.add(relative.as_posix())
            if stat.S_ISLNK(member.external_attr >> 16):
                raise ValueError("Authenticated artifact ZIP contains a symlink")
        for member in members:
            if member.is_dir():
                continue
            relative = safe_artifact_path(member.filename)
            target = destination / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            with archive.open(member) as source, target.open("wb") as output:
                shutil.copyfileobj(source, output)


def verified_input_receipt(inputs, receipt_path, version, revision):
    """Bind local inputs to exact files downloaded from a successful trusted run."""
    receipt = json.loads(receipt_path.read_text())
    expected = required_artifacts(version)
    files = validate_input_receipt_identity(receipt, version, revision)

    # This is authoritative GitHub metadata, rather than a caller-provided
    # checksum claim. It must succeed before staging, journaling, image builds,
    # or any registry write.
    run_details = json.loads(run(
        "gh", "api", f"repos/{REPOSITORY}/actions/runs/{receipt['runId']}/attempts/{receipt['attempt']}"))
    if (run_details.get("conclusion"), run_details.get("head_sha"), run_details.get("path")) != (
            "success", revision, ".github/workflows/release-build.yml"):
        raise ValueError("Trusted workflow run was not successful for the approved source")

    found = {}
    for sums in inputs.rglob("SHA256SUMS"):
        for line in sums.read_text().splitlines():
            expected_digest, name = line.split(maxsplit=1)
            name = name.lstrip("*")
            path = sums.parent / name
            if name in files and path.is_file() and sha256(path) == expected_digest:
                found[name] = path
    if set(found) != set(expected):
        raise ValueError("Input receipt does not match the supplied flat artifact files")

    artifact_metadata = json.loads(run(
        "gh", "api", f"repos/{REPOSITORY}/actions/runs/{receipt['runId']}/artifacts?per_page=100"))
    artifacts = {item.get("id"): item for item in artifact_metadata.get("artifacts", [])}
    for item in files.values():
        metadata = artifacts.get(item["artifactId"])
        if not metadata or metadata.get("expired") or (metadata.get("name"), metadata.get("digest")) != \
                (item["artifact"], item["artifactDigest"]):
            raise ValueError("Input receipt artifact ID, name, or download digest is not from the approved run attempt")

    with tempfile.TemporaryDirectory(prefix="netratel-release-receipt-") as temporary:
        root = Path(temporary)
        for name, item in files.items():
            if sha256(found[name]) != item["sha256"]:
                raise ValueError(f"Supplied input digest differs from its receipt for {name}")
        downloaded = {}
        for artifact_id, item in {item["artifactId"]: item for item in files.values()}.items():
            archive = root / f"{artifact_id}.zip"
            download_artifact(artifact_id, archive)
            if sha256(archive) != item["artifactDigest"].removeprefix("sha256:"):
                raise ValueError("Authenticated artifact download digest differs from its receipt")
            destination = root / str(artifact_id)
            destination.mkdir()
            extract_artifact(archive, destination)
            downloaded[artifact_id] = destination
        for name in expected:
            item = files[name]
            selected = downloaded[item["artifactId"]] / safe_artifact_path(item["path"])
            if selected.is_symlink() or not selected.is_file() or sha256(selected) != sha256(found[name]):
                raise ValueError(f"Authenticated workflow download differs from supplied input: {name}")

    return {
        "repository": REPOSITORY,
        "workflow": ".github/workflows/release-build.yml",
        "runId": receipt["runId"],
        "attempt": receipt["attempt"],
        "headSha": revision,
        "productVersion": version,
        "files": {name: {key: files[name][key] for key in ("artifact", "artifactId", "artifactDigest", "path")} |
                  {"sha256": sha256(found[name])} for name in expected}
    }


def create_input_receipt(inputs, output, run_id, version, revision, download=False):
    """Record the exact successful tag run and its downloaded artifact files."""
    details = json.loads(run("gh", "api", f"repos/{REPOSITORY}/actions/runs/{run_id}"))
    if (details.get("conclusion"), details.get("head_sha"), details.get("head_branch"),
            details.get("event"), details.get("path")) != (
            "success", revision, f"v{version}", "push", ".github/workflows/release-build.yml"):
        raise ValueError("Selected run is not the successful tagged release build")
    attempt = details.get("run_attempt")
    if not isinstance(attempt, int) or attempt < 1:
        raise ValueError("Selected run has no valid attempt")
    metadata = json.loads(run("gh", "api", f"repos/{REPOSITORY}/actions/runs/{run_id}/artifacts?per_page=100"))
    # Reruns retain same-named immutable artifacts. API order and numeric IDs
    # do not identify the latest upload; select by creation time instead.
    artifacts = {}
    for item in metadata.get("artifacts", []):
        name = item.get("name")
        previous = artifacts.get(name)
        if previous is not None:
            if not item.get("created_at") or not previous.get("created_at") or item["created_at"] == previous["created_at"]:
                raise ValueError(f"Ambiguous workflow artifact uploads: {name}")
            if item["created_at"] < previous["created_at"]:
                continue
        artifacts[name] = item
    required = required_artifacts(version)
    downloaded = set()
    files = {}
    for name in required:
        artifact_name = artifact_group(name, version)
        artifact = artifacts.get(artifact_name)
        if not artifact or artifact.get("expired") or not isinstance(artifact.get("id"), int) or \
                not re.fullmatch(r"sha256:[a-f0-9]{64}", artifact.get("digest", "")):
            raise ValueError(f"Missing authenticated workflow artifact: {artifact_name}")
        directory = inputs / artifact_name
        if download and artifact_name not in downloaded:
            if directory.exists():
                raise ValueError(f"Artifact download destination already exists: {directory}")
            with tempfile.TemporaryDirectory(prefix="netratel-release-download-") as temporary:
                archive = Path(temporary) / "artifact.zip"
                download_artifact(artifact["id"], archive)
                if sha256(archive) != artifact["digest"].removeprefix("sha256:"):
                    raise ValueError("Authenticated artifact download digest differs from metadata")
                directory.mkdir(parents=True)
                extract_artifact(archive, directory)
            downloaded.add(artifact_name)
        path = directory / name
        sums = directory / "SHA256SUMS"
        if not path.is_file() or not sums.is_file() or path.is_symlink() or sums.is_symlink():
            raise ValueError(f"Downloaded artifact is missing or unsafe: {name}")
        matches = [line.split(maxsplit=1)[0] for line in sums.read_text().splitlines()
                   if len(line.split(maxsplit=1)) == 2 and line.split(maxsplit=1)[1].lstrip("*") == name]
        digest = sha256(path)
        if matches != [digest]:
            raise ValueError(f"Downloaded artifact checksum differs: {name}")
        files[name] = {"artifact": artifact_name, "artifactId": artifact["id"],
                       "artifactDigest": artifact["digest"], "path": name, "sha256": digest}
    receipt = {"repository": REPOSITORY, "workflow": ".github/workflows/release-build.yml",
               "runId": run_id, "attempt": attempt, "headSha": revision,
               "productVersion": version, "files": files}
    validate_input_receipt_identity(receipt, version, revision)
    atomic_json(output, receipt)


def write_publication_image_journal(args):
    """Preserve authenticated image phase evidence; never authorize a resume."""
    version = product_version()
    revision = run("git", "rev-parse", "HEAD")
    tag = f"v{version}"
    if os.environ.get("GITHUB_ACTIONS") != "true" or \
            os.environ.get("GITHUB_REPOSITORY") != REPOSITORY:
        raise ValueError("Publication image journals require this repository's workflow context")
    if os.environ.get("RELEASE_TAG") != tag or \
            run("git", "rev-list", "-n", "1", tag) != revision or \
            run("git", "status", "--porcelain"):
        raise ValueError("Publication image journal source/tag must identify the clean release checkout")
    run_id = os.environ.get("GITHUB_RUN_ID", "")
    attempt = os.environ.get("GITHUB_RUN_ATTEMPT", "")
    workflow_sha = os.environ.get("GITHUB_SHA", "")
    if not re.fullmatch(r"[1-9][0-9]*", run_id) or \
            not re.fullmatch(r"[1-9][0-9]*", attempt) or \
            not re.fullmatch(r"[a-f0-9]{40}", workflow_sha):
        raise ValueError("Publication image journal requires an exact workflow run/attempt/source")
    workflow_ref = os.environ.get("GITHUB_WORKFLOW_REF", "")
    if not workflow_ref.startswith(REPOSITORY + "/.github/workflows/release-publish.yml@refs/"):
        raise ValueError("Publication image journal requires the generic publication workflow")
    current_run = json.loads(run(
        "gh", "api", f"repos/{REPOSITORY}/actions/runs/{run_id}/attempts/{attempt}"))
    if (current_run.get("id"), current_run.get("run_attempt"), current_run.get("path"),
            current_run.get("head_sha"), current_run.get("status"), current_run.get("event")) != (
            int(run_id), int(attempt), ".github/workflows/release-publish.yml", workflow_sha,
            "in_progress", os.environ.get("GITHUB_EVENT_NAME")) or \
            current_run.get("event") not in {"release", "workflow_dispatch"}:
        raise ValueError("Publication image journal context does not match the authenticated workflow attempt")
    if not re.fullmatch(r"sha256:[a-f0-9]{64}", args.local_image_config):
        raise ValueError("Publication image journal requires the scanned local image config ID")
    repository = IMAGE_REPOSITORIES[args.component]
    if args.phase == "prepared":
        if args.image_digest is not None:
            raise ValueError("A prepared image journal cannot claim a published digest")
    elif not re.fullmatch(re.escape(repository) + r"@sha256:[a-f0-9]{64}", args.image_digest or ""):
        raise ValueError("Published image journal digest differs from the fixed repository contract")
    input_receipt = verified_input_receipt(args.inputs, args.receipt, version, revision)
    tooling_revision = subprocess.check_output(
        ("git", "-C", str(Path(__file__).resolve().parents[2]), "rev-parse", "HEAD"),
        text=True).strip()
    if not re.fullmatch(r"[a-f0-9]{40}", tooling_revision):
        raise ValueError("Publication image journal requires the exact public tooling checkout")
    journal = {
        "schema": "netratel.publication-image-journal.v1",
        "phase": args.phase,
        "recordedAtUtc": datetime.now(timezone.utc).isoformat(),
        "repository": REPOSITORY,
        "tag": tag, "version": version, "revision": revision,
        "component": args.component, "imageRepository": repository,
        "imageVersionTag": release_image_tag(args.component, version),
        "scannedLocalImageConfig": args.local_image_config,
        "imageDigest": args.image_digest,
        "publication": {"runId": int(run_id), "attempt": int(attempt),
                        "workflow": ".github/workflows/release-publish.yml",
                        "workflowRef": workflow_ref, "workflowSourceSha": workflow_sha,
                        "toolingSourceSha": tooling_revision, "event": current_run["event"]},
        "inputReceipt": input_receipt,
        "resumeAuthority": False,
    }
    if args.phase == "digest-recorded":
        prepared_path = args.output.parent / "prepared.json"
        if prepared_path.is_symlink() or not prepared_path.is_file():
            raise ValueError("Published digest journal requires its original regular prepared journal")
        prepared = json.loads(prepared_path.read_text())
        if not isinstance(prepared, dict):
            raise ValueError("Prepared publication image journal is not an identity document")
        expected_prepared = {**journal, "phase": "prepared", "imageDigest": None}
        expected_prepared["recordedAtUtc"] = prepared.get("recordedAtUtc")
        if not isinstance(expected_prepared["recordedAtUtc"], str) or prepared != expected_prepared:
            raise ValueError("Published digest journal differs from the authenticated prepared image identity")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    # Keep each phase/attempt file immutable; no environment or registry token
    # is copied into this allowlisted public identity and receipt document.
    with args.output.open("x") as output:
        output.write(json.dumps(journal, indent=2) + "\n")


def resume_state(path, version, revision, input_receipt):
    state = json.loads(path.read_text()) if path.exists() else {
        "version": version, "revision": revision, "packageNames": dict(PACKAGE_NAMES),
        "inputReceipt": input_receipt, "images": {}}
    if (state.get("version"), state.get("revision"), state.get("packageNames"), state.get("inputReceipt")) != \
            (version, revision, PACKAGE_NAMES, input_receipt):
        raise ValueError("Resume journal belongs to a different approved source or package contract")
    if not isinstance(state.get("images"), dict) or not set(state["images"]).issubset(COMPONENTS):
        raise ValueError("Resume journal contains unknown components")
    for name, reference in state["images"].items():
        expected = IMAGE_REPOSITORIES[name] + "@sha256:"
        if not reference.startswith(expected) or not re.fullmatch("[a-f0-9]{64}", reference.removeprefix(expected)):
            raise ValueError("Resume journal contains an invalid digest")
    return state


def validate_registry_packages(inventory):
    """Fail closed unless every fixed public package is the linked NetRatel package."""
    for component, package_name in PACKAGE_NAMES.items():
        package = inventory.get(package_name)
        if not package:
            raise ValueError(f"Approved registry package is missing: {package_name}")
        if package.get("visibility") != "public":
            raise ValueError(f"Approved registry package is not public: {package_name}")
        repository = package.get("repository")
        if not isinstance(repository, dict) or repository.get("full_name") != REPOSITORY:
            raise ValueError(f"Approved registry package is not linked to {REPOSITORY}: {package_name}")


def public_registry_token(component):
    """Authenticate anonymous reads of a fixed GHCR package."""
    if component not in COMPONENTS:
        raise ValueError(f"Unknown release component: {component}")
    repository = f"bostontechnologies/{PACKAGE_NAMES[component]}"
    query = urllib.parse.urlencode({"scope": f"repository:{repository}:pull", "service": "ghcr.io"})
    try:
        with urllib.request.urlopen(f"https://ghcr.io/token?{query}", timeout=20) as response:
            token = json.load(response)["token"]
    except (urllib.error.URLError, KeyError, ValueError) as error:
        raise ValueError(f"Public GHCR package cannot be verified: {repository}") from error
    return repository, token


def public_registry_tags(component):
    """Read a fixed GHCR package anonymously; Actions tokens cannot list org packages."""
    repository, token = public_registry_token(component)
    try:
        request = urllib.request.Request(
            f"https://ghcr.io/v2/{repository}/tags/list",
            headers={"Authorization": f"Bearer {token}"},
        )
        with urllib.request.urlopen(request, timeout=20) as response:
            listing = json.load(response)
    except (urllib.error.URLError, KeyError, ValueError) as error:
        raise ValueError(f"Public GHCR package cannot be verified: {repository}") from error
    if listing.get("name") != repository or not isinstance(listing.get("tags"), list):
        raise ValueError(f"Unexpected public GHCR package response: {repository}")
    return listing["tags"]


def tagged_registry_digest(component, version):
    """Resolve the immutable manifest behind a version tag without registry credentials."""
    repository, token = public_registry_token(component)
    request = urllib.request.Request(
        f"https://ghcr.io/v2/{repository}/manifests/{urllib.parse.quote(version, safe='')}",
        method="HEAD",
        headers={"Authorization": f"Bearer {token}", "Accept": REGISTRY_ACCEPT},
    )
    try:
        with urllib.request.urlopen(request, timeout=20) as response:
            digest = response.headers.get("Docker-Content-Digest", "")
            if not re.fullmatch(r"sha256:[a-f0-9]{64}", digest):
                raise ValueError(f"Registry returned an invalid manifest digest: {release_image_tag(component, version)}")
            return digest
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise ValueError(f"Cannot verify release registry tag: {release_image_tag(component, version)}") from error
    except urllib.error.URLError as error:
        raise ValueError(f"Cannot verify release registry tag: {release_image_tag(component, version)}") from error


def require_unused_release_tag(component, version):
    if tagged_registry_digest(component, version) is not None:
        raise ValueError(f"Approved image tag already exists: {release_image_tag(component, version)}")


def read_prepared_recovery_journal(artifact, identity, receipt):
    with tempfile.TemporaryDirectory(prefix="netratel-recovery-journal-") as temporary:
        path = Path(temporary) / "journal.zip"
        download_artifact(artifact["id"], path)
        if path.stat().st_size > 256 * 1024 or "sha256:" + sha256(path) != artifact.get("digest"):
            raise ValueError("Prepared journal ZIP does not match GitHub's artifact digest")
        with zipfile.ZipFile(path) as archive:
            if sorted(archive.namelist()) != ["original-input-receipt.json", "prepared.json"] or \
                    any(member.file_size > 256 * 1024 for member in archive.infolist()):
                raise ValueError("Unexpected prepared image journal archive contents")
            journal = json.loads(archive.read("prepared.json"))
            original_receipt = json.loads(archive.read("original-input-receipt.json"))

    if not isinstance(journal, dict) or any(journal.get(key) != value for key, value in identity.items()) or \
            journal.get("inputReceipt") != receipt or original_receipt != receipt or journal.get("resumeAuthority") is not False:
        raise ValueError("Prepared image journal does not match the authenticated release identity or receipt")
    publication = journal.get("publication")
    if not isinstance(publication, dict):
        raise ValueError("Prepared image journal lacks its publication identity")
    return journal


def recover_publication_images(args):
    """Derive a finish-only state from the original scan journals and public tags."""
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("GITHUB_REPOSITORY") != REPOSITORY or \
            os.environ.get("GITHUB_WORKFLOW_REF") != f"{REPOSITORY}/{PUBLICATION_WORKFLOW}@refs/heads/main" or \
            os.environ.get("GITHUB_EVENT_NAME") != "workflow_dispatch":
        raise ValueError("Publication recovery requires a manual dispatch of the main publication workflow")

    version = product_version()
    revision = run("git", "rev-parse", "HEAD")
    tag = f"v{version}"
    if os.environ.get("RELEASE_TAG") != tag or run("git", "rev-list", "-n", "1", tag) != revision:
        raise ValueError("Recovery does not match the tagged release checkout")
    receipt = verified_input_receipt(args.inputs, args.receipt, version, revision)
    run_path = f"repos/{REPOSITORY}/actions/runs/{args.publication_run_id}"
    original = json.loads(run("gh", "api", run_path))
    if (original.get("id"), original.get("path"), original.get("event"), original.get("status"),
            original.get("head_branch"), original.get("head_sha")) != (
            args.publication_run_id, PUBLICATION_WORKFLOW, "release", "completed", tag, revision):
        raise ValueError("Recovery requires the completed original release-triggered publication for this tag")

    artifacts = [item for page in json_pages(run("gh", "api", f"{run_path}/artifacts?per_page=100",
                                                "--paginate", "--jq", ".artifacts")) for item in page]
    images = {}
    attempts = {}
    for component in COMPONENTS:
        matches = [(int(found.group(1)), artifact) for artifact in artifacts
                   if (found := re.fullmatch(f"publication-image-{component}-prepared-attempt-([1-9][0-9]*)",
                                              artifact.get("name", "")))]
        if not matches:
            raise ValueError(f"No authenticated prepared journal for {component}")
        attempt = max(attempt for attempt, _ in matches)
        records = [artifact for number, artifact in matches if number == attempt]
        if len(records) != 1 or records[0].get("expired") is not False or \
                not isinstance(records[0].get("id"), int) or records[0]["id"] <= 0 or \
                attempt > original["run_attempt"]:
            raise ValueError(f"Invalid prepared image artifact identity for {component}")
        if attempt not in attempts:
            attempts[attempt] = json.loads(run("gh", "api", f"{run_path}/attempts/{attempt}/jobs?per_page=100"))["jobs"]
        jobs = [job for job in attempts[attempt] if job.get("name") == f"Publish {component}"]
        if len(jobs) != 1 or not prepared_job_passed(jobs[0]):
            raise ValueError(f"Publication scan or prepared journal did not pass for {component}")

        repository = IMAGE_REPOSITORIES[component]
        journal = read_prepared_recovery_journal(records[0], {
            "schema": "netratel.publication-image-journal.v1", "phase": "prepared", "imageDigest": None,
            "repository": REPOSITORY, "tag": tag, "version": version, "revision": revision,
            "component": component, "imageRepository": repository, "imageVersionTag": release_image_tag(component, version),
        }, receipt)
        publication = journal["publication"]
        if (publication.get("runId"), publication.get("attempt"), publication.get("workflow"),
                publication.get("workflowRef"), publication.get("workflowSourceSha"), publication.get("event")) != (
                args.publication_run_id, attempt, PUBLICATION_WORKFLOW, f"{REPOSITORY}/{PUBLICATION_WORKFLOW}@refs/tags/{tag}",
                revision, "release"):
            raise ValueError(f"Prepared journal came from a different publication attempt for {component}")
        digest = tagged_registry_digest(component, version)
        if digest is None or digest != journal.get("scannedLocalImageConfig"):
            raise ValueError(f"Public tag is missing or differs from the scanned immutable image for {component}")
        images[component] = f"{repository}@{digest}"
        print(f"Verified published {component} against its prepared journal from attempt {attempt}: {digest}")

    validate_digests(images)
    atomic_json(args.state, {"version": version, "revision": revision, "packageNames": PACKAGE_NAMES,
                            "inputReceipt": receipt, "images": images})


def prepared_job_passed(job):
    steps = {step["name"]: step.get("conclusion") for step in job["steps"]}
    return (steps.get("Build, scan, and journal approved image before push") == "success" and
            steps.get("Preserve authenticated prepared image journal before registry write") == "success" and
            steps.get("Push approved image and journal exact published digest") in {"success", "failure"})


def validate_digests(images):
    if set(images) != set(COMPONENTS):
        raise ValueError("All five immutable image outputs are required")
    if any(not re.fullmatch(r"ghcr\.io/[a-z0-9_./-]+@sha256:[a-f0-9]{64}", value) for value in images.values()):
        raise ValueError("Invalid/unresolved immutable image digest")


def finalize_bundle(directory, version, revision, images, input_receipt):
    validate_digests(images)
    source_archive = directory / f"netratel-compose-{version}.tar.gz"
    source_archive_digest = sha256(source_archive)
    with tempfile.TemporaryDirectory(prefix="netratel-promoted-bundle-") as temporary:
        bundle = Path(temporary)
        archive = source_archive
        with tarfile.open(archive) as source:
            source.extractall(bundle, filter="data")
        for required in ("INSTALL.md", "compose.images.yaml", "compose.mcp-http.yaml", "compose.mcp-http.ports.yaml", "compose.mcp-http.config.yaml", "compose.mcp-http.secrets.yaml", "compose.setup.yaml", ".env.mcp-http.example", ".env.mcp-http.outbound.example", ".env.mcp-http.api.example", ".env.images.example", "LICENSE", "NOTICE"):
            if not (bundle / required).is_file():
                raise ValueError(f"Bundle lacks {required}")
        lines = (bundle / ".env.images.example").read_text().splitlines()
        for component, variable in IMAGE_VARIABLES.items():
            lines = [line for line in lines if not line.startswith(variable + "=")]
            lines.append(f"{variable}={images[component]}")
        text = "\n".join(lines) + "\n"
        if "REPLACE_AFTER_APPROVED_PUBLIC_RELEASE" in text:
            raise ValueError("Bundle retains unresolved image placeholders")
        (bundle / ".env.images.example").write_text(text)
        manifest = json.loads((bundle / "release-manifest.json").read_text())
        if manifest["version"] != version:
            raise ValueError("Bundle product version differs from approved promotion")
        manifest.update({"publicCommit": revision, "images": images})
        (bundle / "release-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")
        with tarfile.open(archive, "w:gz") as target:
            for path in sorted(bundle.iterdir()):
                target.add(path, arcname=path.name)
    record = {"productVersion": version, "publicCommit": revision, "images": images,
              "inputReceipt": input_receipt,
              "derivedBundle": {
                  "sourceSha256": source_archive_digest,
                  "finalSha256": sha256(source_archive),
                  "transformation": "Inserted verified immutable image digests into .env.images.example."
              },
              "verification": {
                  "state": "candidate", "scope": "build-distribution-integrity", "requiredSmokes": [],
                  "functionalAcceptance": {"state": "pending-owner-testing", "executedSmokes": []}
              },
              "artifacts": {path.name: sha256(path) for path in sorted(directory.iterdir())
                            if path.is_file() and path.name not in {"SHA256SUMS", "publication.json", "publication.candidate.json"}}}
    atomic_json(directory / "publication.candidate.json", record)
    checksums(directory)


def complete_bundle(directory, version, revision, images, input_receipt):
    candidate = directory / "publication.candidate.json"
    final = directory / "publication.json"
    if not candidate.is_file() or final.exists():
        raise ValueError("A single uncompleted candidate publication record is required")
    validate_candidate_bundle(directory, version, revision, images, input_receipt)
    record = json.loads(candidate.read_text())
    # Keep the publication lifecycle state readable by existing consumers while
    # distinguishing verified distribution bytes from owner functional testing.
    record["verification"] = {
        "state": "complete", "scope": "build-distribution-integrity", "requiredSmokes": [],
        "functionalAcceptance": {"state": "pending-owner-testing", "executedSmokes": []}
    }
    atomic_json(final, record)
    candidate.unlink()
    checksums(directory)


def validate_candidate_bundle(directory, version, revision, images, input_receipt):
    candidate = directory / "publication.candidate.json"
    if not candidate.exists():
        return False
    record = json.loads(candidate.read_text())
    hashes = verify_staged(directory, version, allow_candidate=True)
    archive = directory / f"netratel-compose-{version}.tar.gz"
    if (record.get("productVersion"), record.get("publicCommit"), record.get("images"), record.get("inputReceipt"),
            record.get("verification", {}).get("state")) != (version, revision, images, input_receipt, "candidate"):
        raise ValueError("Candidate publication does not match the approved resumed promotion")
    derived = record.get("derivedBundle", {})
    if derived.get("sourceSha256") != input_receipt["files"][archive.name]["sha256"] or \
            derived.get("finalSha256") != hashes[archive.name]:
        raise ValueError("Candidate publication bundle changed after it was prepared")
    unchanged = {name: digest for name, digest in hashes.items() if name != archive.name}
    receipt_hashes = {name: item["sha256"] for name, item in input_receipt["files"].items() if name != archive.name}
    if unchanged != receipt_hashes:
        raise ValueError("Candidate publication contains an artifact not matching the authenticated input receipt")
    if record.get("artifacts") != hashes:
        raise ValueError("Candidate publication does not bind the complete staged artifact map")
    return True


def promote(args):
    version = product_version()
    revision = run("git", "rev-parse", "HEAD")
    if args.approve != f"{version}@{revision}":
        raise ValueError("Explicit --approve VERSION@PUBLIC_SHA is required")
    if run("git", "status", "--porcelain"):
        raise ValueError("Promotion requires a clean checkout")
    run("git", "fetch", "origin", "main")
    run("git", "merge-base", "--is-ancestor", revision, "origin/main")
    if run("git", "rev-list", "-n", "1", "v" + version) != revision:
        raise ValueError("Owner-created release tag must already identify the approved commit")
    input_receipt = verified_input_receipt(args.inputs, args.receipt, version, revision)
    for component in COMPONENTS:
        public_registry_tags(component)
    state = resume_state(args.state, version, revision, input_receipt)
    if getattr(args, "existing_images_only", False):
        validate_digests(state["images"])
        for component, reference in state["images"].items():
            if tagged_registry_digest(component, version) != reference.split("@", 1)[1]:
                raise ValueError(f"Published release tag differs from the approved digest for {component}")
    if not args.output.exists():
        stage(args.inputs, args.output, version)
    elif not args.state.exists():
        raise ValueError("Existing output requires its matching resume journal")
    if (args.output / "publication.json").exists():
        raise ValueError("Promotion output already has a verified completion record")
    candidate_exists = (args.output / "publication.candidate.json").exists()
    if candidate_exists:
        validate_candidate_bundle(args.output, version, revision, state["images"] if state["images"] else {}, input_receipt) if state["images"] else verify_staged(args.output, version, allow_candidate=True)
    else:
        verify_pristine_staged(args.output, version, input_receipt)
    args.state.parent.mkdir(parents=True, exist_ok=True)
    atomic_json(args.state, state)
    # Each component is journaled only after an immutable digest is obtained.
    for component in COMPONENTS:
        repository = IMAGE_REPOSITORIES[component]
        if component not in state["images"]:
            # Recheck before every registry write; a resumed output is not trusted by
            # its local checksum file alone.
            if candidate_exists:
                validate_candidate_bundle(args.output, version, revision, state["images"], input_receipt)
            else:
                verify_pristine_staged(args.output, version, input_receipt)
            tag = release_image_tag(component, version)
            require_unused_release_tag(component, version)
            dockerfile = "docker/client/Dockerfile.public" if component == "client" else f"docker/{component}/Dockerfile"
            run("bash", "tools/ci/build-public-image.sh", "--dockerfile", dockerfile, "--image", tag, "--version", version, "--revision", revision)
            run("bash", "tools/ci/scan-public-image.sh", "--image", tag, "--version", version, "--revision", revision)
            run("docker", "push", tag)
            digest = run("docker", "buildx", "imagetools", "inspect", tag, "--format", "{{json .Manifest.Digest}}").strip('"')
            if not re.fullmatch(r"sha256:[a-f0-9]{64}", digest):
                raise ValueError("Registry did not return a valid digest")
            state["images"][component] = f"{repository}@{digest}"
            args.state.parent.mkdir(parents=True, exist_ok=True)
            atomic_json(args.state, state)
        elif not state["images"][component].startswith(repository + "@sha256:"):
            raise ValueError("Resume journal package contract differs")
    validate_digests(state["images"])
    with tempfile.TemporaryDirectory(prefix="netratel-anonymous-docker-") as temporary:
        anonymous = {**os.environ, "DOCKER_CONFIG": temporary}
        for image in state["images"].values():
            run("docker", "pull", image, env=anonymous)
            run("bash", "tools/ci/scan-public-image.sh", "--image", image, "--version", version, "--revision", revision)
    # Public access is proven before a consumer bundle can claim usable images.
    if candidate_exists:
        validate_candidate_bundle(args.output, version, revision, state["images"], input_receipt)
    else:
        verify_pristine_staged(args.output, version, input_receipt)
        finalize_bundle(args.output, version, revision, state["images"], input_receipt)
    complete_bundle(args.output, version, revision, state["images"], input_receipt)
    print(f"Distribution integrity verified for {version}@{revision}. Flat assets: {args.output}")
    print("Functional acceptance remains pending owner testing; no stable/latest alias is produced.")


def preflight(args):
    """Rehearse authenticated receipt, flat staging, and resume identity without registry writes."""
    version = product_version()
    revision = run("git", "rev-parse", "HEAD")
    if version != args.version:
        raise ValueError("Preflight version must match the checked-out release manifest")
    receipt = verified_input_receipt(args.inputs, args.receipt, version, revision)
    state = resume_state(args.state, version, revision, receipt)
    if not args.output.exists():
        stage(args.inputs, args.output, version)
    elif not args.state.exists():
        raise ValueError("Existing preflight output requires its matching resume journal")
    verify_pristine_staged(args.output, version, receipt)
    atomic_json(args.state, state)
    print(f"Non-publishing receipt/staging/resume preflight passed for {version}@{revision}.")


def publish_assets(directory, tag):
    """Attach a verified publication without replacing any existing release asset."""
    record = json.loads((directory / "publication.json").read_text())
    version = record["productVersion"]
    if tag != f"v{version}" or record.get("verification", {}).get("state") != "complete":
        raise ValueError("Completed publication record does not match the release tag")
    expected = set(required_artifacts(version))
    if set(record.get("artifacts", {})) != expected:
        raise ValueError("Publication record does not bind every required artifact")
    listed = {}
    for line in (directory / "SHA256SUMS").read_text().splitlines():
        digest, name = line.split(maxsplit=1)
        if name in listed or not re.fullmatch("[a-f0-9]{64}", digest) or Path(name).name != name:
            raise ValueError("Malformed publication checksum list")
        listed[name] = digest
    if set(listed) != expected | {"publication.json"}:
        raise ValueError("Publication checksum list is incomplete")
    for name, digest in listed.items():
        if sha256(directory / name) != digest:
            raise ValueError(f"Publication artifact changed: {name}")
        if name in expected and record["artifacts"][name] != digest:
            raise ValueError(f"Publication record digest differs: {name}")
    release = json.loads(run("gh", "api", f"repos/{REPOSITORY}/releases/tags/{tag}"))
    if release.get("draft") or release.get("tag_name") != tag:
        raise ValueError("Target release must already be published for the approved tag")
    for name in sorted(listed | {"SHA256SUMS": sha256(directory / "SHA256SUMS")}):
        release = json.loads(run("gh", "api", f"repos/{REPOSITORY}/releases/tags/{tag}"))
        existing = {asset["name"]: asset for asset in release.get("assets", [])}
        digest = sha256(directory / name)
        if name in existing:
            if existing[name].get("digest") != f"sha256:{digest}":
                raise ValueError(f"Published release asset differs: {name}")
        else:
            run("gh", "release", "upload", tag, str(directory / name), "--repo", REPOSITORY)
    release = json.loads(run("gh", "api", f"repos/{REPOSITORY}/releases/tags/{tag}"))
    assets = {asset["name"]: asset.get("digest") for asset in release.get("assets", [])}
    for name in listed | {"SHA256SUMS": sha256(directory / "SHA256SUMS")}:
        if assets.get(name) != f"sha256:{sha256(directory / name)}":
            raise ValueError(f"Public asset digest does not match publication: {name}")
    print(f"Published and verified {len(listed) + 1} release assets for {tag}.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    staging = commands.add_parser("stage", help="Non-publishing flat artifact staging")
    staging.add_argument("--inputs", required=True, type=Path)
    staging.add_argument("--output", required=True, type=Path)
    staging.add_argument("--version", required=True)
    receipt_parser = commands.add_parser("receipt", help="Create a receipt from a successful tagged workflow run")
    receipt_parser.add_argument("--download", action="store_true", help="Download exact immutable artifact IDs before recording the receipt")
    receipt_parser.add_argument("--inputs", required=True, type=Path)
    receipt_parser.add_argument("--output", required=True, type=Path)
    receipt_parser.add_argument("--run-id", required=True, type=int)
    preflight_parser = commands.add_parser("preflight", help="Non-publishing authenticated receipt and staging rehearsal")
    preflight_parser.add_argument("--inputs", required=True, type=Path)
    preflight_parser.add_argument("--receipt", required=True, type=Path)
    preflight_parser.add_argument("--output", required=True, type=Path)
    preflight_parser.add_argument("--state", required=True, type=Path)
    preflight_parser.add_argument("--version", required=True)
    promotion = commands.add_parser("promote", help="PUSH images only after explicit owner approval")
    promotion.add_argument("--approve", required=True)
    promotion.add_argument("--inputs", required=True, type=Path)
    promotion.add_argument("--receipt", required=True, type=Path,
                           help="Trusted release-workflow receipt; verified against GitHub before writes")
    promotion.add_argument("--output", required=True, type=Path)
    promotion.add_argument("--state", required=True, type=Path)
    promotion.add_argument("--existing-images-only", action="store_true")
    recovery = commands.add_parser("recover-images", help="Verify every published image against its original workflow journal")
    recovery.add_argument("--publication-run-id", required=True, type=int)
    recovery.add_argument("--inputs", required=True, type=Path)
    recovery.add_argument("--receipt", required=True, type=Path)
    recovery.add_argument("--state", required=True, type=Path)
    registry_check = commands.add_parser("registry-check", help="Verify public GHCR packages and unused release tags")
    registry_check.add_argument("--version", required=True)
    registry_check.add_argument("--component", choices=COMPONENTS)
    image_journal = commands.add_parser("image-journal", help="Preserve authenticated image phase evidence without authorizing resume")
    image_journal.add_argument("--inputs", required=True, type=Path)
    image_journal.add_argument("--receipt", required=True, type=Path)
    image_journal.add_argument("--output", required=True, type=Path)
    image_journal.add_argument("--component", required=True, choices=COMPONENTS)
    image_journal.add_argument("--phase", required=True, choices=("prepared", "digest-recorded"))
    image_journal.add_argument("--local-image-config", required=True)
    image_journal.add_argument("--image-digest")
    publication = commands.add_parser("publish", help="Upload missing verified assets to a published release")
    publication.add_argument("--directory", required=True, type=Path)
    publication.add_argument("--tag", required=True)
    args = parser.parse_args()
    for field in ("inputs", "output", "state", "receipt", "directory"):
        if hasattr(args, field):
            setattr(args, field, getattr(args, field).resolve())
    try:
        if args.command == "stage":
            stage(args.inputs, args.output, args.version)
        elif args.command == "receipt":
            version = product_version()
            create_input_receipt(args.inputs, args.output, args.run_id, version, run("git", "rev-parse", "HEAD"), download=args.download)
        elif args.command == "preflight":
            preflight(args)
        elif args.command == "publish":
            publish_assets(args.directory, args.tag)
        elif args.command == "recover-images":
            recover_publication_images(args)
        elif args.command == "registry-check":
            if args.version != product_version():
                raise ValueError("Registry check version differs from Directory.Build.props")
            for component in ((args.component,) if args.component else COMPONENTS):
                require_unused_release_tag(component, args.version)
        elif args.command == "image-journal":
            write_publication_image_journal(args)
        else:
            promote(args)
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"Release operation stopped: {error}\n")
