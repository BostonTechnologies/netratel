#!/bin/sh
set -eu
export DEBIAN_FRONTEND=noninteractive
apt-get update --error-on=any
apt-get install -y --no-install-recommends build-essential autoconf automake libtool pkg-config \
    libcairo2-dev libjpeg-dev libpng-dev uuid-dev freerdp3-dev ca-certificates curl
curl -fsSL https://codeload.github.com/apache/guacamole-server/tar.gz/2f75f485f7939faa90a1c4cb97441699fcd2e113 -o /tmp/guac.tar.gz
echo '743d11f5cc9910b433ab0c0b51660274c16853407f5d84eb47b0ac7b279960e6  /tmp/guac.tar.gz' | sha256sum -c -
tar -C /tmp -xzf /tmp/guac.tar.gz
cd /tmp/guacamole-server-2f75f485f7939faa90a1c4cb97441699fcd2e113
patch -p1 --fuzz=0 < /tmp/browser-rdp-clipboard.patch
patch -p1 --fuzz=0 < /tmp/browser-rdp-audio.patch
autoreconf -fi
CFLAGS="-O2 -Wno-error=deprecated-declarations" ./configure --prefix=/usr --libdir=/usr/lib --with-rdp --without-vnc --without-ssh --without-telnet --without-kubernetes
make -j2
make DESTDIR=/gateway install
test -x /gateway/usr/sbin/guacd
test -f /gateway/usr/lib/libguac-client-rdp.so
test -n "$(find /gateway/usr/lib -name libguacai-client.so -print -quit)"
touch /gateway/usr/lib/netratel-rdp-input-v1
install -Dm644 LICENSE /gateway/usr/share/doc/guacamole-server/LICENSE
install -Dm644 NOTICE /gateway/usr/share/doc/guacamole-server/NOTICE
