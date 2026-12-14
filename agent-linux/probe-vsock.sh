#!/bin/sh
# Report whether this Linux guest can run the hyperward agent's hv_sock transport.
# Read-only except for one optional `modprobe` attempt (skipped unless root).
# Exit status: 0 if an AF_VSOCK socket could be created, 1 if not, 2 if undecided.

echo "== kernel"
uname -srvm
[ -r /etc/os-release ] && . /etc/os-release && echo "distro: ${PRETTY_NAME:-$ID}"

echo "== /dev/vsock"
if [ -c /dev/vsock ]; then ls -l /dev/vsock; else echo "absent"; fi

echo "== kernel config"
cfg=
for f in "/boot/config-$(uname -r)" /proc/config.gz "/lib/modules/$(uname -r)/config"; do
	[ -r "$f" ] && cfg=$f && break
done
if [ -z "$cfg" ]; then
	echo "no config file found (/boot/config-*, /proc/config.gz)"
else
	echo "source: $cfg"
	case $cfg in
	*.gz) zcat "$cfg" ;;
	*) cat "$cfg" ;;
	esac | grep -E '^(# )?CONFIG_(VSOCKETS|HYPERV_VSOCKETS|HYPERV|HYPERV_UTILS)[= ]'
fi

echo "== modules"
if [ -r /proc/modules ]; then
	grep -E '^(hv_sock|vsock|hv_vmbus|hv_utils|vsock_loopback) ' /proc/modules | cut -d' ' -f1,3 || true
fi
if command -v modinfo >/dev/null 2>&1; then
	modinfo -F filename hv_sock 2>/dev/null || echo "modinfo: hv_sock not found (built in or absent)"
fi
if [ "$(id -u)" = 0 ] && command -v modprobe >/dev/null 2>&1; then
	modprobe hv_sock 2>&1 && echo "modprobe hv_sock: ok" || echo "modprobe hv_sock: failed"
else
	echo "modprobe hv_sock: skipped (not root)"
fi
command -v mokutil >/dev/null 2>&1 && mokutil --sb-state 2>&1

echo "== python AF_VSOCK"
if command -v python3 >/dev/null 2>&1; then
	python3 - <<'EOF'
import socket
import sys
if not hasattr(socket, "AF_VSOCK"):
    print("python lacks socket.AF_VSOCK"); sys.exit(2)
try:
    s = socket.socket(socket.AF_VSOCK, socket.SOCK_STREAM)
except OSError as e:
    print("socket(AF_VSOCK) failed: %s" % e); sys.exit(1)
print("socket(AF_VSOCK) ok")
try:
    import fcntl, struct
    with open("/dev/vsock", "rb") as f:
        buf = fcntl.ioctl(f, 0x07B9, b"\0\0\0\0")  # IOCTL_VM_SOCKETS_GET_LOCAL_CID
    print("local cid: %#x" % struct.unpack("I", buf)[0])
except Exception as e:
    print("local cid: unavailable (%s)" % e)
EOF
	exit $?
fi
echo "python3 not installed; the kernel lines above are the evidence"
exit 2
