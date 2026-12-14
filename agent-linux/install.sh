#!/bin/sh
# Installs hyperward-agent in this guest and starts it. Run as root: ./install.sh [path-to-binary]
# Needs systemd and a vsock-capable kernel (CONFIG_HYPERV_VSOCKETS, the hv_sock module). Builds with
# `make` if no binary is given and none sits beside this script.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
bin=${1:-$here/hyperward-agent}

[ "$(id -u)" -eq 0 ] || { echo "install.sh: run as root" >&2; exit 1; }
command -v systemctl >/dev/null 2>&1 || { echo "install.sh: systemd not found" >&2; exit 1; }

if [ ! -x "$bin" ]; then
    command -v make >/dev/null 2>&1 || { echo "install.sh: no binary at $bin and no make to build one" >&2; exit 1; }
    make -C "$here" hyperward-agent
    bin=$here/hyperward-agent
fi

install -D -m 0755 "$bin" /usr/local/bin/hyperward-agent
install -D -m 0644 "$here/hyperward-agent.service" /etc/systemd/system/hyperward-agent.service
echo hv_sock > /etc/modules-load.d/hyperward.conf
chmod 0644 /etc/modules-load.d/hyperward.conf

modprobe hv_sock 2>/dev/null || true
if [ ! -e /dev/vsock ]; then
    echo "install.sh: warning: /dev/vsock is missing; the agent will not start until the kernel has vsock (hv_sock)" >&2
fi

systemctl daemon-reload
systemctl enable hyperward-agent.service
systemctl restart hyperward-agent.service
systemctl --no-pager --lines=5 status hyperward-agent.service || true
