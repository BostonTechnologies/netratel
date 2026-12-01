#!/usr/bin/env python3
"""One hosted, client-only publish using release archive/SBOM/integrity conventions."""
import argparse
from collections import Counter
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import signal
import struct
import subprocess
import sys
import tarfile
import time
import zipfile

TOOLS = Path(__file__).resolve().parent
PROJECT = "src/NetRatel/NetRatel.Client/NetRatel.Client.csproj"


def resolve_bash(platform=None):
    if (platform or os.name) != "nt":
        executable = shutil.which("bash")
        if executable:
            return executable
    else:
        # Windows' System32/bash.exe starts WSL. Select the actual Git for
        # Windows installation, even when System32 precedes Git in PATH.
        git = shutil.which("git")
        roots = list(Path(git).resolve().parents) if git else []
        roots.extend(Path(os.environ[key]) / "Git" for key in ("ProgramFiles", "ProgramW6432", "ProgramFiles(x86)") if os.environ.get(key))
        for root in roots:
            for relative in ("bin/bash.exe", "usr/bin/bash.exe"):
                candidate = root / relative
                if candidate.is_file():
                    return str(candidate)
    raise FileNotFoundError("Git Bash is required on Windows; a WSL launcher is not an artifact verifier.")


def bash_path(value):
    path = str(value).replace("\\", "/")
    match = re.match(r"^([A-Za-z]):/(.*)$", path)
    return "/" + match[1].lower() + "/" + match[2] if match else path


def artifact_verifier_command(source, packages, version, runtime):
    return [resolve_bash(), "--noprofile", "--norc", bash_path(source / "tools/ci/verify-client-release-artifact.sh"),
            "--artifacts", bash_path(packages), "--version", version, "--runtime", runtime,
            "--extension", "zip" if runtime == "win-x64" else "tar.gz", "--integrity-only"]


def run_stage(metrics, evidence, stage, command, cwd, env=None):
    command = [str(value) for value in command]
    started = time.perf_counter()
    record = metrics["stages"][stage] = {"command": command, "cwd": str(cwd)}
    with (evidence / f"{stage}.log").open("w", encoding="utf-8") as log:
        log.write(json.dumps({"command": command, "cwd": str(cwd)}) + "\n")
        log.flush()
        with subprocess.Popen(command, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                              text=True, encoding="utf-8", errors="replace", env=env) as process:
            for line in process.stdout:
                log.write(line)
                print(line, end="", flush=True)
            result = process.wait()
    record.update(exitCode=result, seconds=round(time.perf_counter() - started, 3))
    if result:
        metrics["failureStage"] = stage
        metrics["failureKind"] = failure_kind(stage, (evidence / f"{stage}.log").read_text())
        raise subprocess.CalledProcessError(result, command)


def run_packaged_pty_probes(metrics, evidence, state, archive, distribution_name):
    """Run the existing Unix backends from separately extracted packaged bytes."""
    failures = []
    for backend in ("native", "python"):
        stage = "pty-" + backend
        probe = state / stage
        extraction, cache = probe / "archive", probe / "bundle-cache"
        extraction.mkdir(parents=True)
        with tarfile.open(archive) as bundle:
            bundle.extractall(extraction, filter="data")
        distribution = extraction / distribution_name
        command = [str(distribution / "NetRatel.Client"), "--terminal-pty-self-test-" + backend]
        record = metrics["stages"][stage] = {
            "command": command, "cwd": str(distribution), "archiveSha256": digest(archive),
            "stdoutFile": stage + ".stdout.log", "stderrFile": stage + ".stderr.log"}
        env = os.environ.copy()
        env["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(cache)
        started = time.perf_counter()
        stdout, stderr = "", ""
        try:
            process = subprocess.Popen(command, cwd=distribution, env=env, stdout=subprocess.PIPE,
                                       stderr=subprocess.PIPE, text=True, encoding="utf-8", errors="replace",
                                       start_new_session=True)
            try:
                stdout, stderr = process.communicate(timeout=90)
            except subprocess.TimeoutExpired:
                record["timedOut"] = True
                try:
                    os.killpg(process.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass  # The process group exited between timeout and cleanup.
                stdout, stderr = process.communicate()
            record["exitCode"] = process.returncode
        except OSError as error:
            record.update(exitCode=None, error=str(error))
        (evidence / record["stdoutFile"]).write_text(stdout, encoding="utf-8")
        (evidence / record["stderrFile"]).write_text(stderr, encoding="utf-8")
        events = []
        for line in stdout.splitlines():
            try:
                event = json.loads(line)
                if isinstance(event, dict) and "stage" in event:
                    events.append(event)
            except json.JSONDecodeError:
                pass  # Client logging can accompany the JSON diagnostic stream.
        final = events[-1] if events else {}
        record.update(seconds=round(time.perf_counter() - started, 3), finalStage=final.get("stage"),
                      bundleExtractionBytes=sum(path.stat().st_size for path in cache.rglob("*") if path.is_file()))
        record["passed"] = (record["exitCode"] == 0 and not record.get("timedOut")
                            and final.get("stage") == "passed" and final.get("reaped") is True)
        if expected := metrics.get("expectedNativeHelper"):
            extracted = [{"path": path.relative_to(cache).as_posix(), "sha256": digest(path),
                          "binary": binary_identity(path), "deployment": macho_deployment(path)}
                         for path in cache.rglob(expected["name"])]
            record["nativeHelperExtraction"] = extracted
            record["passed"] = (record["passed"] and len(extracted) == 1
                                and extracted[0]["sha256"] == expected["sha256"]
                                and extracted[0]["binary"] == expected["binary"]
                                and extracted[0]["deployment"] == expected["deployment"])
        print("CLIENT_PACKAGED_PTY_PROBE=" + json.dumps({"backend": backend, **record}, separators=(",", ":")), flush=True)
        print(stdout, end="", flush=True)
        print(stderr, end="", file=sys.stderr, flush=True)
        if not record["passed"]:
            failures.append(stage)
    if failures:
        metrics.update(failureStage=failures[0], failureStages=failures, failureKind="runtime behavior")
        result = metrics["stages"][failures[0]]["exitCode"]
        raise subprocess.CalledProcessError(result if result and result > 0 else 1,
                                            metrics["stages"][failures[0]]["command"])


def validate_runtime_host(runtime):
    host = {"system": platform.system(), "machine": platform.machine(),
            "runnerOS": os.environ.get("RUNNER_OS"), "runnerArch": os.environ.get("RUNNER_ARCH")}
    system, machines, runner_os, runner_arch = {
        "win-x64": ("Windows", ("amd64", "x86_64"), "Windows", "X64"),
        "linux-x64": ("Linux", ("amd64", "x86_64"), "Linux", "X64"),
        "osx-arm64": ("Darwin", ("arm64", "aarch64"), "macOS", "ARM64"),
    }[runtime]
    if (host["system"] != system or host["machine"].lower() not in machines
            or host["runnerOS"] != runner_os or host["runnerArch"] != runner_arch):
        raise ValueError(f"Native measurement host does not match {runtime}: {host}")
    return host


def binary_identity(path):
    """Record native header identities; managed PE inputs may be architecture neutral."""
    with path.open("rb") as stream:
        header = stream.read(64)
        if header[:2] == b"MZ" and len(header) == 64:
            stream.seek(int.from_bytes(header[60:64], "little"))
            pe = stream.read(6)
            if pe[:4] == b"PE\0\0" and len(pe) == 6:
                return {"format": "PE", "machine": hex(int.from_bytes(pe[4:6], "little"))}
        if header[:4] in (b"\xcf\xfa\xed\xfe", b"\xfe\xed\xfa\xcf") and len(header) >= 8:
            order = "little" if header[0] == 0xcf else "big"
            return {"format": "Mach-O", "machine": hex(int.from_bytes(header[4:8], order))}
        if header[:4] == b"\x7fELF" and len(header) >= 20 and header[5] in (1, 2):
            return {"format": "ELF", "machine": hex(int.from_bytes(header[18:20], "little" if header[5] == 1 else "big"))}
    return None


def macho_deployment(path):
    """Read actual thin Mach-O load commands independently of the native toolchain."""
    with path.open("rb") as stream:
        header = stream.read(32)
        if len(header) != 32 or header[:4] not in (b"\xcf\xfa\xed\xfe", b"\xfe\xed\xfa\xcf"):
            return None
        order = "<" if header[0] == 0xcf else ">"
        _, _, _, _, count, size, _, _ = struct.unpack(order + "8I", header)
        if size > 1024 * 1024:
            raise ValueError("Mach-O load-command table exceeds the native metadata limit")
        commands = stream.read(size)
    position, deployments = 0, []
    def version(value):
        return ".".join(str(item) for item in (value >> 16, (value >> 8) & 255, value & 255))
    for _ in range(count):
        if position + 8 > len(commands):
            raise ValueError("Truncated Mach-O load-command table")
        command, length = struct.unpack_from(order + "2I", commands, position)
        if length < 8 or position + length > len(commands):
            raise ValueError("Invalid Mach-O load-command size")
        if command == 0x32 and length >= 24:  # LC_BUILD_VERSION
            platform, minimum, sdk, _ = struct.unpack_from(order + "4I", commands, position + 8)
            deployments.append({"platform": platform, "minimumOS": version(minimum), "sdk": version(sdk)})
        elif command == 0x24 and length >= 16:  # LC_VERSION_MIN_MACOSX
            minimum, sdk = struct.unpack_from(order + "2I", commands, position + 8)
            deployments.append({"platform": 1, "minimumOS": version(minimum), "sdk": version(sdk)})
        position += length
    if len(deployments) != 1:
        raise ValueError("Mach-O must declare exactly one deployment platform/version")
    return deployments[0]


def validate_darwin_deployment(apphost, helper):
    if not apphost or not helper or apphost["platform"] != 1 or helper["platform"] != 1:
        raise ValueError("Darwin apphost/helper must declare the macOS deployment platform")
    if tuple(map(int, helper["minimumOS"].split("."))) > tuple(map(int, apphost["minimumOS"].split("."))):
        raise ValueError("Darwin resize helper minimum OS exceeds the packaged apphost deployment floor")


def native_resize_helper_identity(source, runtime, inputs):
    name = "libnetratel_terminal_pty_resize.dylib"
    matches = [item for item in inputs if Path(item["path"]).name == name]
    required = runtime == "osx-arm64" and (source / Path(PROJECT).parent / "Service/Terminal/native_darwin_pty_resize.c").is_file()
    if not matches:
        if required:
            raise ValueError("The Darwin resize helper is missing from actual prebundle inputs")
        return None
    identities = {(item["sha256"], json.dumps(item["binary"], sort_keys=True)) for item in matches}
    if (runtime != "osx-arm64" or len(identities) != 1
            or matches[0]["binary"] != {"format": "Mach-O", "machine": "0x100000c"}
            or any(item["excludedFromBundle"] for item in matches)):
        raise ValueError("Published Darwin resize helper must be bundled with one osx-arm64 identity")
    deployment = matches[0].get("machoDeployment")
    if not deployment or deployment["platform"] != 1:
        raise ValueError("Darwin resize helper has no macOS deployment load command")
    return {"name": name, "sha256": matches[0]["sha256"], "binary": matches[0]["binary"], "deployment": deployment}


def run_packaged_version_probes(metrics, evidence, state, archive, distribution_name, runtime, version):
    extraction = state / "packaged-version"
    extraction.mkdir()
    if runtime == "win-x64":
        with zipfile.ZipFile(archive) as bundle:
            for entry in bundle.infolist():
                if not (extraction / entry.filename).resolve().is_relative_to(extraction.resolve()):
                    raise ValueError("Unsafe packaged archive entry")
            bundle.extractall(extraction)
    else:
        with tarfile.open(archive) as bundle:
            bundle.extractall(extraction, filter="data")
    distribution = extraction / distribution_name
    if inventory(distribution) != json.loads((evidence / "distribution-inventory.json").read_text()):
        metrics.update(failureStage="packaged-inventory", failureKind="artifact integrity")
        raise ValueError("Packaged contents differ from the measured distribution inventory")
    executable = distribution / ("NetRatel.Client.exe" if runtime == "win-x64" else "NetRatel.Client")
    expected = {"win-x64": {"format": "PE", "machine": "0x8664"},
                "linux-x64": {"format": "ELF", "machine": "0x3e"},
                "osx-arm64": {"format": "Mach-O", "machine": "0x100000c"}}[runtime]
    identity = binary_identity(executable)
    metrics["packagedExecutable"] = {"path": str(executable), "sha256": digest(executable),
                                     "binary": identity, "archiveSha256": digest(archive)}
    if identity != expected:
        metrics.update(failureStage="packaged-architecture", failureKind="artifact content")
        raise ValueError(f"Packaged executable architecture differs from {runtime}: {identity}")
    if runtime == "osx-arm64":
        deployment = macho_deployment(executable)
        metrics["packagedExecutable"]["deployment"] = deployment
        if helper := metrics.get("expectedNativeHelper"):
            validate_darwin_deployment(deployment, helper["deployment"])
    launch_env = os.environ.copy()
    cache = state / "fresh-extraction"
    launch_env["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(cache)
    for label in ("fresh", "cached"):
        stage = "launch-" + label
        run_stage(metrics, evidence, stage, [executable, "--version"], distribution, launch_env)
        output = "\n".join((evidence / (stage + ".log")).read_text().splitlines()[1:]).strip()
        metrics["stages"][stage].update(outputVersion=output,
            bundleExtractionBytes=sum(path.stat().st_size for path in cache.rglob("*") if path.is_file()))
        expected_version = version + "+" + metrics["sourceSha"]
        if output != expected_version:
            metrics.update(failureStage=stage, failureKind="runtime behavior")
            raise ValueError(f"Packaged --version output differs from {expected_version}: {output!r}")
    metrics["launchTimingMeaning"] = "Actual archived bytes; --version only before normal initialization, fresh then cached bundle extraction; not agent/gateway startup."


def verify_existing(args, source, sha, state, evidence):
    original_directory = args.verify_existing.resolve()
    original_path = original_directory / "metrics.json"
    original = json.loads(original_path.read_text(encoding="utf-8-sig"))
    if (original["sourceSha"], original["runtime"], original["mode"]) != (sha, args.runtime, args.mode):
        raise ValueError("Original measurement source/RID/mode differs from the verification checkout")
    if original["stages"].get("publish", {}).get("exitCode") != 0:
        raise ValueError("Verification reuse requires a completed original publish")
    receipt = {"original": {key: original[key] for key in ("sourceSha", "runtime", "mode", "dotnetSdkVersion", "runner",
                                                          "archiveName", "archiveBytes", "archiveSha256")},
               "originalMetricsSha256": digest(original_path), "verificationSourceSha": sha,
               "toolingSourceSha": os.environ.get("GITHUB_WORKFLOW_SHA"),
               "runner": {key: os.environ.get(key) for key in ("RUNNER_OS", "RUNNER_ARCH", "ImageOS", "ImageVersion", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT")},
               "startedUtc": datetime.now(timezone.utc).isoformat(), "stages": {},
               "functionalAcceptance": "pending owner testing"}
    exit_code = 0
    try:
        sdk = subprocess.check_output(["dotnet", "--version"], cwd=source, text=True).strip()
        receipt["dotnetSdkVersion"] = sdk
        if sdk != original["dotnetSdkVersion"] or sdk != json.loads((source / "global.json").read_text())["sdk"]["version"]:
            raise ValueError("Verification SDK differs from the original pinned SDK")
        packages = original_directory / "artifacts"
        archive = packages / original["archiveName"]
        if archive.stat().st_size != original["archiveBytes"] or digest(archive) != original["archiveSha256"]:
            raise ValueError("Downloaded archive differs from original measured bytes")
        version = original["productVersion"]
        sbom = packages / f"netratel-client-{version}-{args.runtime}.spdx.json"
        original_index = (packages / "SHA256SUMS").read_bytes()
        normalized_index = original_index.replace(b"\r\n", b"\n")
        checksums = {}
        for line in normalized_index.split(b"\n"):
            if not line:
                continue
            match = re.fullmatch(rb"([a-f0-9]{64})  ([^\r\n]+)", line)
            if not match:
                raise ValueError("Original checksum index has a malformed entry")
            filename = match[2].decode("utf-8")
            if filename in checksums:
                raise ValueError("Original checksum index contains duplicate entries")
            checksums[filename] = match[1].decode("ascii")
        if checksums != {archive.name: digest(archive), sbom.name: digest(sbom)}:
            raise ValueError("Original checksum index differs from the archive/SBOM bytes")
        validation = state / "validation-packages"
        validation.mkdir()
        for path in (archive, sbom):
            shutil.copyfile(path, validation / path.name)
            if digest(validation / path.name) != checksums[path.name]:
                raise ValueError("Validation copy differs from original archive/SBOM bytes")
        (validation / "SHA256SUMS").write_bytes(normalized_index)
        receipt["checksumIndex"] = {"originalSha256": hashlib.sha256(original_index).hexdigest(),
                                    "validationSha256": hashlib.sha256(normalized_index).hexdigest(),
                                    "normalization": "CRLF to LF only in a separate validation copy; original index/archive/SBOM/metrics bytes retained unchanged",
                                    "entries": checksums}
        run_stage(receipt, evidence, "verify", artifact_verifier_command(source, validation, version, args.runtime), source)
        extraction = state / "original-archive"
        extraction.mkdir()
        with zipfile.ZipFile(archive) as bundle:
            for entry in bundle.infolist():
                if not (extraction / entry.filename).resolve().is_relative_to(extraction.resolve()):
                    raise ValueError("Unsafe original archive entry")
            bundle.extractall(extraction)
        distribution = extraction / f"netratel-client-{args.runtime}"
        manifest = json.loads((distribution / "netratel-client-manifest.json").read_text(encoding="utf-8-sig"))
        if (manifest.get("schema"), manifest.get("commitSha"), manifest.get("runtimeId"), manifest.get("executable")) != (
                "netratel.client.manifest.v1", sha, args.runtime, "NetRatel.Client.exe"):
            raise ValueError("Original archive manifest differs from verification source/RID/executable identity")
        if inventory(distribution) != json.loads((original_directory / "distribution-inventory.json").read_text()):
            raise ValueError("Original ZIP contents differ from the measured distribution inventory")
        if args.verify_content:
            run_stage(receipt, evidence, "verify-content", [sys.executable, TOOLS / "verify-client-runtime-content.py",
                      "--sbom", validation / sbom.name, "--runtime", args.runtime, "--runtime-graph",
                      original_directory / "publish.deps.json", "--publish-inputs", original_directory / "publish-inputs.txt",
                      "--distribution", distribution], source)
        launch_env = os.environ.copy()
        launch_env["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(state / "fresh-extraction")
        for label in ("fresh", "cached"):
            run_stage(receipt, evidence, "launch-" + label, [distribution / "NetRatel.Client.exe", "--version"], source, launch_env)
        receipt["launchTimingMeaning"] = "Original archived bytes; --version only, before normal initialization; fresh then cached extraction."
    except subprocess.CalledProcessError as error:
        exit_code = error.returncode if error.returncode > 0 else 1
        receipt["error"] = str(error)
    except (ValueError, OSError, KeyError) as error:
        exit_code = 1
        receipt["error"] = str(error)
        print(str(error), file=sys.stderr)
    finally:
        receipt.update(exitCode=exit_code, finishedUtc=datetime.now(timezone.utc).isoformat())
        (evidence / "verification.json").write_text(json.dumps(receipt, indent=2) + "\n")
        print("CLIENT_ARCHIVE_VERIFICATION=" + json.dumps(receipt, separators=(",", ":")), flush=True)
    return exit_code


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def inventory(directory):
    return [{"path": path.relative_to(directory).as_posix(), "bytes": path.stat().st_size,
             "sha256": digest(path)} for path in sorted(directory.rglob("*")) if path.is_file()]


def failure_kind(stage, log):
    if stage == "publish":
        if re.search(r"(?:gcc|clang|link\.exe).*(?:not found|not recognized|cannot find)|Native compilation requires.*(?:toolchain|Visual Studio)", log, re.I):
            return "missing toolchain"
        if re.search(r"error (?:CS|MSB|NETSDK)\d+", log):
            return "compilation/build"
        if re.search(r"error IL\d+|ILLink.*failed|Optimizing assemblies.*failed", log):
            return "linking"
    return {"restore": "restore", "launch-fresh": "runtime behavior", "launch-cached": "runtime behavior",
            "verify": "artifact integrity", "verify-content": "artifact content"}.get(stage, stage)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, type=Path)
    parser.add_argument("--runtime", required=True, choices=("win-x64", "linux-x64", "osx-arm64"))
    parser.add_argument("--mode", required=True, choices=("untrimmed", "trimmed"))
    parser.add_argument("--state-root", required=True, type=Path)
    parser.add_argument("--evidence", required=True, type=Path)
    parser.add_argument("--verify-content", action="store_true", help="Candidate-only removed-content gate")
    parser.add_argument("--verify-existing", type=Path, help="Verify a downloaded Windows measurement directory without restore/publish")
    args = parser.parse_args()
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted":
        parser.error("Release-style measurements must run on a GitHub-hosted Actions runner (AGENTS.md).")
    if args.verify_existing and (args.runtime != "win-x64" or args.mode != "untrimmed"):
        parser.error("Verification reuse is limited to the original win-x64 untrimmed archives.")
    source, evidence = args.source.resolve(), args.evidence.resolve()
    sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
    if not re.fullmatch(r"[a-f0-9]{40}", sha):
        parser.error("Source checkout must resolve to a commit SHA.")
    state = args.state_root.resolve() / sha / args.mode / args.runtime
    if state.exists() or evidence.exists():
        parser.error("State and evidence directories must be fresh for this source/mode/RID.")
    state.mkdir(parents=True)
    evidence.mkdir(parents=True)
    if args.verify_existing:
        return verify_existing(args, source, sha, state, evidence)
    build = state / "build"
    packages = evidence / "artifacts"
    packages.mkdir()
    distribution = packages / f"netratel-client-{args.runtime}"
    metrics = {"sourceSha": sha, "mode": args.mode, "runtime": args.runtime,
               "startedUtc": datetime.now(timezone.utc).isoformat(), "stages": {},
               "runner": {key: os.environ.get(key) for key in
                          ("RUNNER_OS", "RUNNER_ARCH", "ImageOS", "ImageVersion", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT")},
               "cacheConditions": "Fresh source/mode/RID intermediates; shared runner NuGet cache, sequential A/B/C order.",
               "agentInitialization": "not measured", "gatewayReady": "not measured", "residentMemory": "not measured",
               "functionalAcceptance": "pending owner testing"}

    def run(stage, command, cwd=source, env=None):
        return run_stage(metrics, evidence, stage, command, cwd, env)

    exit_code = 0
    try:
        metrics["nativeHost"] = validate_runtime_host(args.runtime)
        metrics["unexecutedPlatformChecks"] = {
            "win-x64": ["ConPTY (no existing packaged self-test)", "SCM/service recovery", "DPAPI/enrollment/refresh recovery",
                        "PowerShell task execution", "COM/interactive helper", "remote support/media/CUA", "install/update/rollback"],
            "osx-arm64": ["service/launch path", "enrollment/refresh recovery", "shell/pwsh tasks", "inventory",
                          "remote support/CUA/permissions", "media library loading", "install/update"],
            "linux-x64": [],
        }[args.runtime]
        sdk = subprocess.check_output(["dotnet", "--version"], cwd=source, text=True).strip()
        required_sdk = json.loads((source / "global.json").read_text())["sdk"]["version"]
        metrics["dotnetSdkVersion"] = sdk
        if sdk != required_sdk:
            raise ValueError(f"Required SDK {required_sdk}; measured SDK {sdk}")
        run("toolchain", ["dotnet", "--info"])
        version = subprocess.check_output([sys.executable, source / "tools/ci/product-version.py"], cwd=source, text=True).strip()
        metrics["productVersion"] = version
        properties = {"Configuration": "Release", "RuntimeIdentifier": args.runtime, "SelfContained": "true",
                      "PublishSingleFile": "true", "PublishTrimmed": str(args.mode == "trimmed").lower(),
                      "PublishAot": "false", "SourceRevisionId": sha, "PublicSourceRevision": sha,
                      "CustomAfterMicrosoftCommonTargets": str(TOOLS / "client-measurement.targets"),
                      "ClientMeasurementEvidenceDirectory": str(evidence)}
        if args.mode == "trimmed":
            properties.update(PublishProfile=str(source / "src/NetRatel/NetRatel.Client/Properties/PublishProfiles/ClientTrimDiagnostics.pubxml"),
                              TrimMode="full", EnableTrimAnalyzer="true", EnableAotAnalyzer="true", TrimmerSingleWarn="false")
        flags = [f"-p:{key}={value}" for key, value in properties.items()]
        # SDK artifacts output retains a unique per-project obj/bin path, unlike
        # assigning one BaseIntermediateOutputPath to the entire reference graph.
        run("restore", ["dotnet", "restore", PROJECT, "--runtime", args.runtime, "--artifacts-path", build,
                        "--verbosity", "normal", *flags])
        evaluation = subprocess.check_output(
            ["dotnet", "msbuild", PROJECT, *flags, f"-p:ArtifactsPath={build}", "-p:UseArtifactsOutput=true",
             "-getProperty:RuntimeIdentifier,SelfContained,PublishSingleFile,PublishTrimmed,PublishAot,TrimMode,EnableTrimAnalyzer,EnableAotAnalyzer,TrimmerSingleWarn,IncludeAllContentForSelfExtract,IncludeNativeLibrariesForSelfExtract,EnableCompressionInSingleFile,BaseIntermediateOutputPath,IntermediateOutputPath,ProjectAssetsFile,TargetPath",
             "-getItem:PackageReference,ProjectReference"], cwd=source, text=True, encoding="utf-8-sig")
        (evidence / "evaluated-project.json").write_text(evaluation, encoding="utf-8")
        evaluated = json.loads(evaluation)["Properties"]
        for key in ("RuntimeIdentifier", "SelfContained", "PublishSingleFile", "PublishTrimmed", "PublishAot"):
            if evaluated[key].lower() != properties[key].lower():
                raise ValueError(f"Evaluated {key} differs from requested restore/publish mode")
        assets = Path(evaluated["ProjectAssetsFile"])
        # Retain every restored project graph, not just declared PackageReferences.
        for item in build.rglob("project.assets.json"):
            destination = evidence / "restored-graphs" / item.relative_to(build)
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(item, destination)
        run("publish", ["dotnet", "publish", PROJECT, "--configuration", "Release", "--no-restore", "--runtime", args.runtime,
                        "--self-contained", "true", "--artifacts-path", build, "--output", distribution,
                        "--verbosity", "normal", *flags])
        graph = evidence / "publish.deps.json"
        if not graph.is_file():
            raise ValueError("Actual final prebundle publish graph was not captured")
        inputs = []
        for line in (evidence / "publish-inputs.txt").read_text(encoding="utf-8-sig").splitlines():
            path, relative, loose = line.split("|")
            path = Path(path)
            inputs.append({"path": relative, "bytes": path.stat().st_size, "sha256": digest(path),
                           "excludedFromBundle": loose.lower() == "true", "binary": binary_identity(path),
                           "machoDeployment": macho_deployment(path)})
        (evidence / "publish-input-inventory.json").write_text(json.dumps(inputs, indent=2) + "\n")
        if resize_helper := native_resize_helper_identity(source, args.runtime, inputs):
            metrics["expectedNativeHelper"] = resize_helper
        for name in ("LICENSE", "NOTICE"):
            shutil.copy2(source / name, distribution / name)
        recovery_tool = source / "tools/ci/prepare-windows-client-repair.py"
        if args.runtime == "win-x64" and recovery_tool.is_file():
            # Match the production archive's existing offline recovery entry point.
            # Older A/B source checkouts may predate this tool and its contract.
            run("prepare-recovery", [sys.executable, recovery_tool, "--distribution", distribution])
        sbom = packages / f"netratel-client-{version}-{args.runtime}.spdx.json"
        run("sbom", [sys.executable, TOOLS / "generate-runtime-sbom.py", "--project-assets", assets,
                     "--runtime-graph", graph, "--distribution", distribution, "--runtime", args.runtime,
                     "--name", f"NetRatel-Client-{args.runtime}", "--version", version, "--output", sbom])
        manifest = json.loads((distribution / "netratel-client-manifest.json").read_text(encoding="utf-8-sig"))
        executable_name = "NetRatel.Client.exe" if args.runtime == "win-x64" else "NetRatel.Client"
        if (manifest.get("schema"), manifest.get("version"), manifest.get("runtimeId"), manifest.get("commitSha"), manifest.get("executable")) != (
                "netratel.client.manifest.v1", version, args.runtime, sha, executable_name):
            raise ValueError("Measured archive manifest differs from source/version/RID/executable identity")
        extension = "zip" if args.runtime == "win-x64" else "tar.gz"
        archive = packages / f"netratel-client-{version}-{args.runtime}.{extension}"
        if extension == "zip":
            if shutil.which("zip"):
                run("package", ["zip", "-qr", archive.name, distribution.name], cwd=packages)
            else:
                run("package", ["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                                f"Compress-Archive -Path '{distribution.name}' -DestinationPath '{archive.name}' -Force"], cwd=packages)
        else:
            run("package", ["tar", "-C", packages, "-czf", archive, distribution.name])
        (packages / "SHA256SUMS").write_text("".join(f"{digest(path)}  {path.name}\n" for path in (archive, sbom)), newline="\n")
        files = inventory(distribution)
        (evidence / "distribution-inventory.json").write_text(json.dumps(files, indent=2) + "\n")
        metrics.update(executableBytes=(distribution / executable_name).stat().st_size,
                       extractedBytes=sum(item["bytes"] for item in files), archiveBytes=archive.stat().st_size,
                       archiveSha256=digest(archive), archiveName=archive.name)
        graph_json = json.loads(graph.read_text(encoding="utf-8-sig"))
        target = graph_json["targets"][graph_json["runtimeTarget"]["name"]]
        runtime_inventory = [{"identity": name, "type": graph_json["libraries"][name]["type"],
                              "assets": {kind: list(entry.get(kind, {})) for kind in ("runtime", "native", "resources", "runtimeTargets")}}
                             for name, entry in sorted(target.items())]
        (evidence / "runtime-package-inventory.json").write_text(json.dumps(runtime_inventory, indent=2) + "\n")
        # Keep exact runtime inventory and metrics available in ordinary Actions
        # logs as well when an operator cannot download the artifact CDN bytes.
        for item in runtime_inventory:
            print("CLIENT_RUNTIME_PACKAGE=" + json.dumps(item, separators=(",", ":")), flush=True)
        run("verify", artifact_verifier_command(source, packages, version, args.runtime))
        if args.verify_content:
            run("verify-content", [sys.executable, TOOLS / "verify-client-runtime-content.py", "--sbom", sbom, "--runtime", args.runtime,
                                   "--runtime-graph", graph, "--publish-inputs", evidence / "publish-inputs.txt",
                                   "--distribution", distribution])
        run_packaged_version_probes(metrics, evidence, state, archive, distribution.name, args.runtime, version)
        # The native archive already retains these bytes; avoid duplicating the
        # extracted distribution in the Actions upload/storage bill on probe failure.
        shutil.rmtree(distribution)
        if args.runtime in ("linux-x64", "osx-arm64"):
            run_packaged_pty_probes(metrics, evidence, state, archive, distribution.name)
    except subprocess.CalledProcessError as error:
        exit_code = error.returncode if error.returncode > 0 else 1
        metrics["error"] = str(error)
    except (ValueError, OSError, KeyError) as error:
        exit_code = 1
        metrics["error"] = str(error)
        print(str(error), file=sys.stderr)
    finally:
        warnings = Counter()
        warning_lines = []
        for path in evidence.glob("*.log"):
            for line in path.read_text(encoding="utf-8").splitlines():
                warning = re.search(r"\bwarning (IL[23]\d{3})\b", line)
                if warning:
                    warnings[warning[1]] += 1
                    warning_lines.append(line)
        (evidence / "trim-aot-warnings.txt").write_text("\n".join(sorted(set(warning_lines))) + "\n")
        metrics.update(exitCode=exit_code, warningsByCode=dict(sorted(warnings.items())),
                       finishedUtc=datetime.now(timezone.utc).isoformat())
        (evidence / "metrics.json").write_text(json.dumps(metrics, indent=2) + "\n")
        print("CLIENT_MEASUREMENT_METRICS=" + json.dumps(metrics, separators=(",", ":")), flush=True)
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
