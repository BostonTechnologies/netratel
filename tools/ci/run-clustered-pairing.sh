#!/usr/bin/env bash
# Uses the same Debug builds and Playwright installation as run-pairing-acceptance.sh.
set -euo pipefail
umask 077
: "${NETRATEL_PAIRING_SOURCE_ROOT:?Set the NetRatel checkout}"
: "${RATELDESK_PAIRING_SOURCE_ROOT:?Set the RatelDesk checkout}"
: "${NETRATEL_PAIRING_RUNTIME_ROOT:?Set the private runtime directory}"
helper="$NETRATEL_PAIRING_SOURCE_ROOT/tools/testing/pairing"
browser="$NETRATEL_PAIRING_RUNTIME_ROOT/browser"
test -f "$browser/node_modules/@playwright/test/package.json"
command -v certutil >/dev/null
export PAIRING_CLUSTER=1
export NETRATEL_PAIRING_RUNTIME_ROOT="$NETRATEL_PAIRING_RUNTIME_ROOT/cluster"
mkdir "$NETRATEL_PAIRING_RUNTIME_ROOT"
ln -s "$browser" "$NETRATEL_PAIRING_RUNTIME_ROOT/browser"
fixture="$NETRATEL_PAIRING_RUNTIME_ROOT/actual-pair"
cleanup() {
    local result=$?
    trap - EXIT
    python3 "$helper/native_pair.py" cleanup --purge
    exit "$result"
}
trap cleanup EXIT
python3 "$helper/native_pair.py" start
# Trust the disposable CA only in this browser profile and the Node request client.
export NODE_EXTRA_CA_CERTS="$fixture/netratel/keys/client-trust-bundle.pem"
export HOME="$fixture/browser-home"
for db in "$HOME/.pki/nssdb" "$HOME/.local/share/pki/nssdb"; do
    mkdir -p "$db"
    certutil -N --empty-password -d "sql:$db"
    certutil -A -d "sql:$db" -n 'Pairing fixture' -t 'C,,' -i "$fixture/netratel/keys/ca.pem"
done
node "$helper/cluster_pair.js"
