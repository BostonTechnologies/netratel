#!/usr/bin/env bash
# Run inside the disposable provider build or API image, with --network none.
set -euo pipefail
root=
if [[ -x /gateway/usr/sbin/guacd ]]; then root=/gateway; fi
export LD_LIBRARY_PATH="$root/usr/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
guacd="$root/usr/sbin/guacd"
"$guacd" -v
dpkg-query -W -f='${Package} ${Version}\n' libfreerdp-client3-3
test -f "$root/usr/lib/netratel-rdp-input-v1"
plugin=$(find "$root/usr/lib" -name libguacai-client.so -print -quit)
test -n "$plugin"
printf '%s\n' "$plugin"
for library in "$plugin" "$root/usr/lib/libguac-client-rdp.so"; do
    linked=$(ldd "$library")
    if [[ "$linked" == *"not found"* ]]; then printf '%s\n' "$linked" >&2; exit 1; fi
done
"$guacd" -f -b 127.0.0.1 -l 14822 -L error &
pid=$!
trap 'kill "$pid" 2>/dev/null || true' EXIT
for _ in {1..20}; do
    if { exec 3<>/dev/tcp/127.0.0.1/14822; } 2>/dev/null; then break; fi
    sleep 0.1
done
kill -0 "$pid"
printf '6.select,3.rdp;' >&3
IFS= read -r -t 5 -d ';' reply <&3
printf '10.disconnect;' >&3
exec 3>&-
[[ "$reply" == 4.args,* ]]
for name in disable-audio enable-audio-input disable-paste disable-copy cert-fingerprints; do
    [[ ",$reply," == *",${#name}.$name,"* ]] || { echo "Missing $name" >&2; exit 1; }
    echo "RDP argument $name available"
done
echo 'Provider preflight only. Windows channel and application tests still required.'
