#!/usr/bin/env bash
set -euo pipefail

usage() {
  echo "Usage: $0 --artifacts <directory> --version <semver> --runtime <rid> --extension <zip|tar.gz> [--source-revision <sha>] [--integrity-only]" >&2
  exit 2
}

artifacts=""
version=""
runtime=""
extension=""
source_revision=""
integrity_only=false
while (( $# > 0 )); do
  case "$1" in
    --artifacts) artifacts="${2:-}"; shift 2 ;;
    --version) version="${2:-}"; shift 2 ;;
    --runtime) runtime="${2:-}"; shift 2 ;;
    --extension) extension="${2:-}"; shift 2 ;;
    --source-revision) source_revision="${2:-}"; shift 2 ;;
    --integrity-only) integrity_only=true; shift ;;
    *) usage ;;
  esac
done

[[ -n "$artifacts" && -n "$version" && -n "$runtime" && ( "$extension" == zip || "$extension" == tar.gz ) ]] || usage
[[ -z "$source_revision" || "$source_revision" =~ ^[0-9a-f]{40}$ ]] || usage
for required_tool in python3 jq find grep tar; do
  command -v "$required_tool" >/dev/null 2>&1 || {
    echo "Required client artifact verifier tool '$required_tool' is unavailable." >&2; exit 1;
  }
done
archive="netratel-client-${version}-${runtime}.${extension}"
sbom="netratel-client-${version}-${runtime}.spdx.json"
manifest="netratel-client-${runtime}/netratel-client-manifest.json"

[[ -s "$artifacts/$archive" ]] || { echo "Missing Client archive: $archive" >&2; exit 1; }
[[ -s "$artifacts/$sbom" ]] || { echo "Missing Client SBOM: $sbom" >&2; exit 1; }
jq -e '
  (.spdxVersion | type == "string")
  and ((.packages | type == "array") and length > 1)
  and ([.files[]? | .checksums[]? | select(.algorithm == "SHA256") | .checksumValue]
       | length > 0 and all(test("^0+$") | not))
' "$artifacts/$sbom" >/dev/null || {
  echo "Client SBOM lacks dependency coverage or contains placeholder SHA-256 values." >&2
  exit 1
}

if [[ "$extension" == zip ]]; then
  entries="$(python3 - "$artifacts/$archive" <<'PY'
import stat
import sys
from zipfile import ZipFile

with ZipFile(sys.argv[1]) as bundle:
    seen = set()
    for entry in bundle.infolist():
        name = entry.orig_filename
        path = name.rstrip("/")
        kind = stat.S_IFMT(entry.external_attr >> 16)
        if (
            any(character in name for character in '\\:<>|"?*\0\r\n')
            or any(not part or part.endswith((" ", ".")) for part in path.split("/"))
            or path.casefold() in seen
            or kind not in {0, stat.S_IFDIR, stat.S_IFREG}
        ):
            raise SystemExit("Client archive contains an unsafe or duplicate ZIP entry.")
        seen.add(path.casefold())
        print(name)
PY
)"
else
  entries="$(tar -tzf "$artifacts/$archive")"
fi

if grep -Eq '(^/|(^|/)\.\.(/|$))' <<<"$entries"; then
  echo "Client archive contains an unsafe entry." >&2
  exit 1
fi
grep -qx "$manifest" <<<"$entries" || { echo "Client archive is missing its manifest." >&2; exit 1; }
for required_entry in \
  "netratel-client-${runtime}/LICENSE" \
  "netratel-client-${runtime}/NOTICE" \
  "netratel-client-${runtime}/THIRD-PARTY-NOTICES.txt" \
  "netratel-client-${runtime}/appsettings.json" \
  "netratel-client-${runtime}/terminal_pty_helper.py" \
  "netratel-client-${runtime}/updater/netratel-update.ps1" \
  "netratel-client-${runtime}/updater/netratel-update.sh"; do
  grep -qx "$required_entry" <<<"$entries" || {
    echo "Client archive is missing required support file: $required_entry" >&2
    exit 1
  }
done
if [[ "$runtime" == linux-* ]]; then
  grep -qx "netratel-client-${runtime}/updater/repair-linux-updater.py" <<<"$entries" || {
    echo "Linux Client archive is missing the updater repair utility." >&2
    exit 1
  }
fi
if [[ "$runtime" == win-* ]]; then
  grep -qx "netratel-client-${runtime}/updater/repair-windows-client.ps1" <<<"$entries" || {
    echo "Windows Client archive is missing its supported recovery entry point." >&2; exit 1;
  }
  grep -Eq "^netratel-client-${runtime}/NetRatel\.Client\.exe$" <<<"$entries" || {
    echo "Windows Client archive is missing its executable." >&2; exit 1;
  }
else
  grep -Eq "^netratel-client-${runtime}/NetRatel\.Client$" <<<"$entries" || {
    echo "Client archive is missing its executable." >&2; exit 1;
  }
fi

if [[ "$extension" == zip ]]; then
  manifest_json="$(python3 - "$artifacts/$archive" "$manifest" <<'PY'
import sys
from zipfile import ZipFile

with ZipFile(sys.argv[1]) as bundle:
    sys.stdout.buffer.write(bundle.read(sys.argv[2]))
PY
)"
else
  manifest_json="$(tar -xOzf "$artifacts/$archive" "$manifest")"
fi
jq -e --arg version "$version" --arg runtime "$runtime" --arg revision "$source_revision" \
  '.schema == "netratel.client.manifest.v1" and .product == "NetRatel.Client"
   and .version == $version and .runtimeId == $runtime
   and ($revision == "" or .commitSha == $revision)
   and ($runtime != "linux-musl-x64" or (.selfContained == true and .singleFile == true))' \
  <<<"$manifest_json" >/dev/null || { echo "Client manifest does not match the release metadata." >&2; exit 1; }

extract_dir="$(mktemp -d)"
cleanup() {
  find "$extract_dir" -depth -delete 2>/dev/null || true
}
trap cleanup EXIT

if [[ "$extension" == zip ]]; then
  python3 -m zipfile -e "$artifacts/$archive" "$extract_dir"
else
  tar -xzf "$artifacts/$archive" -C "$extract_dir"
fi
python3 - \
  "$(dirname "${BASH_SOURCE[0]}")/../../src/NetRatel/NetRatel.Client/tools/netratel-update.sh" \
  "$extract_dir/netratel-client-${runtime}/updater/netratel-update.sh" <<'PY'
from pathlib import Path
import sys

if Path(sys.argv[1]).read_bytes() != Path(sys.argv[2]).read_bytes():
    raise SystemExit("Client archive updater differs from the validated source script.")
PY
if [[ "$runtime" == linux-* ]]; then
  cmp "$(dirname "${BASH_SOURCE[0]}")/../../src/NetRatel/NetRatel.Client/tools/repair-linux-updater.py" \
    "$extract_dir/netratel-client-${runtime}/updater/repair-linux-updater.py" || {
      echo "Client archive repair utility differs from its source." >&2
      exit 1
    }
fi
if [[ "$runtime" == win-* ]]; then
  python3 "$(dirname "${BASH_SOURCE[0]}")/prepare-windows-client-repair.py" \
    --distribution "$extract_dir/netratel-client-${runtime}" --check
fi
if [[ "$runtime" == win-x64 ]]; then
  jq -er '.executableSha256 | select(test("^[a-fA-F0-9]{64}$"))' <<<"$manifest_json" |
    python3 -c '
import hashlib, sys
with open(sys.argv[1], "rb") as image:
    actual = hashlib.file_digest(image, "sha256").hexdigest()
if actual != sys.stdin.read().strip().lower():
    raise SystemExit("The Windows Client executable does not match its packaged SHA-256.")
' "$extract_dir/netratel-client-${runtime}/NetRatel.Client.exe"
fi
if grep -rI -q -E -- '-----BEGIN ([A-Z ]*PRIVATE KEY|CERTIFICATE)|AKIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9_]{20,}' "$extract_dir"; then
  echo "Client archive contains potential key material." >&2
  exit 1
else
  scan_status=$?
  [[ "$scan_status" == 1 ]] || { echo "Client archive credential scanner failed." >&2; exit 1; }
fi

python3 "$(dirname "${BASH_SOURCE[0]}")/verify-runtime-sbom.py" --sbom "$artifacts/$sbom" --root "$extract_dir"
python3 "$(dirname "${BASH_SOURCE[0]}")/verify-client-runtime-content.py" \
  --sbom "$artifacts/$sbom" --runtime "$runtime" --distribution "$extract_dir"

if [[ "$runtime" == linux-x64 || "$runtime" == linux-musl-x64 ]]; then
  client="$extract_dir/netratel-client-${runtime}/NetRatel.Client"
  native_library="$extract_dir/netratel-client-${runtime}/libnetratel_terminal_pty.so"
  [[ -x "$client" ]] || { echo "Linux Client executable is not executable." >&2; exit 1; }
  [[ -f "$native_library" ]] || { echo "Linux Client archive is missing its native PTY library." >&2; exit 1; }
  if [[ "$runtime" == linux-musl-x64 ]]; then
    # Inspect both binaries even when this verifier is running on glibc.
    readelf -l "$client" | grep -F 'ld-musl-x86_64.so.1'
    readelf -d "$native_library" | grep -F '[libc.musl-x86_64.so.1]'
  fi
  if [[ "$integrity_only" == false ]]; then
    "$client" --terminal-pty-self-test-native
  fi
elif [[ "$runtime" == win-x64 ]]; then
  if [[ "$integrity_only" == false ]]; then
    "$extract_dir/netratel-client-${runtime}/NetRatel.Client.exe" --version
  fi
else
  if [[ "$integrity_only" == false ]]; then
    "$extract_dir/netratel-client-${runtime}/NetRatel.Client" --version
  fi
fi

(
  cd "$artifacts"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum --check SHA256SUMS
  elif command -v shasum >/dev/null 2>&1; then
    while read -r expected file; do
      [[ -n "$expected" && -n "$file" ]] || continue
      actual="$(shasum -a 256 "$file" | awk '{print $1}')"
      [[ "$actual" == "$expected" ]] || {
        echo "Checksum mismatch: $file" >&2
        exit 1
      }
      echo "$file: OK"
    done < SHA256SUMS
  else
    echo "Neither sha256sum nor shasum is available for checksum verification." >&2
    exit 1
  fi
)

echo "Verified Client artifact integrity for $runtime (integrity-only=$integrity_only)."
