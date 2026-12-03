#!/usr/bin/env bash
# Runs the community CSI conformance suite (csi-sanity, kubernetes-csi/csi-test) against the real driver in node mode,
# with the fake agent standing in for the Hyper-V host and loop devices for the hot-added disks.
# Bash, not PowerShell: sanity needs Linux and root (loop devices, mkfs, mount), so it never runs on Windows.
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: test/sanity/run-sanity.sh [--no-build] [--results <dir>] [-- extra csi-sanity arguments]

Needs: Linux, root, the .NET SDK (global.json), csi-sanity v5.6.0 on PATH (or CSI_SANITY=<path>), and losetup,
mkfs.xfs, blkid, wipefs, findmnt, mount (util-linux, xfsprogs). Without root, use run-sanity-in-container.sh.

1. Builds tests/HyperVolume.Csi.FakeAgent and tests/HyperVolume.Csi.SanityHost (Release) unless --no-build.
2. Starts the fake agent's console host (one pool, one VM, a fixed storage ID) on a Unix socket in a fresh
   mktemp -d /tmp/hvs.XXXX folder (short: Unix socket paths are limited to 108 bytes, the driver allows 98).
3. Starts the sanity host (the real driver, CsiApp.Build in node mode, agent over that socket, loop devices) and
   waits until its readiness loop has a successful handshake (what NodeGetInfo waits for).
4. Runs csi-sanity against it; JUnit XML goes to <results>/csi-sanity.xml (default artifacts/sanity), logs beside it.
5. Tears down on any exit: SIGTERM to both hosts, lazy unmount of anything under the temp folder, detaches the
   loop devices the sanity host created (backing file hvcsi-loop.img) and removes the temp folder.
Exit code: csi-sanity's (0 = every spec passed).
EOF
}

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
results="$repo/artifacts/sanity"
build=1
extra=()
while (($#)); do
    case "$1" in
        -h|--help) usage; exit 0 ;;
        --no-build) build=0; shift ;;
        --results) results="$2"; shift 2 ;;
        --) shift; extra=("$@"); break ;;
        *) echo "Unknown argument: $1" >&2; usage >&2; exit 2 ;;
    esac
done

if [[ "$(id -u)" != 0 ]]; then
    echo "run-sanity.sh needs root (loop devices, mkfs, mount). Use test/sanity/run-sanity-in-container.sh instead." >&2
    exit 2
fi

sanity="${CSI_SANITY:-$(command -v csi-sanity || true)}"
[[ -x "$sanity" ]] || { echo "csi-sanity not found: put it on PATH or set CSI_SANITY." >&2; exit 2; }
for tool in dotnet losetup mkfs.xfs blkid wipefs findmnt mount umount; do
    command -v "$tool" >/dev/null || { echo "$tool not found." >&2; exit 2; }
done

if ((build)); then
    dotnet build "$repo/tests/HyperVolume.Csi.FakeAgent" -c Release --nologo -v q
    dotnet build "$repo/tests/HyperVolume.Csi.SanityHost" -c Release --nologo -v q
fi

fake_agent="$repo/tests/HyperVolume.Csi.FakeAgent/bin/Release/net11.0/HyperVolume.Csi.FakeAgent.dll"
sanity_host="$repo/tests/HyperVolume.Csi.SanityHost/bin/Release/net11.0/HyperVolume.Csi.SanityHost.dll"

mkdir -p "$results"
results="$(cd "$results" && pwd)"
tmp="$(mktemp -d /tmp/hvs.XXXX)"
agent_pid=""
host_pid=""

cleanup() {
    local status=$?
    set +e
    for pid in $host_pid $agent_pid; do
        kill -TERM "$pid" 2>/dev/null
    done
    for pid in $host_pid $agent_pid; do
        # The driver drains for up to its --shutdown-timeout (set to 20 s below).
        timeout 30 tail --pid="$pid" -f /dev/null 2>/dev/null || kill -KILL "$pid" 2>/dev/null
    done
    findmnt --list --noheadings --output TARGET | grep "^$tmp/" | sort -r | xargs -r -n1 umount --lazy
    # The sanity host detaches its loop devices on exit; anything left (a killed host) goes here.
    losetup --list --noheadings --output NAME,BACK-FILE 2>/dev/null \
        | awk '$2 ~ /\/hvcsi-[^/]*\/hvcsi-loop\.img/ {print $1}' | xargs -r losetup --detach
    rm -rf "$tmp" /tmp/hvcsi-*/hvcsi-loop.img 2>/dev/null
    find /tmp -maxdepth 1 -name 'hvcsi-*' -type d -empty -delete 2>/dev/null
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

key_file="$tmp/authKey"
agent_socket="$tmp/agent.sock"
csi_socket="$tmp/csi.sock"
kubelet_dir="$tmp/kubelet"
mkdir -p "$kubelet_dir/pods" "$kubelet_dir/plugins" "$tmp/plugin"
cat /proc/sys/kernel/random/uuid > "$key_file"
chmod 600 "$key_file"
storage_id="$(cat /proc/sys/kernel/random/uuid)"

echo "==> fake agent on $agent_socket (storage $storage_id)"
dotnet "$fake_agent" --socket "$agent_socket" --key-file "$key_file" --storage-id "$storage_id" --pool sanity \
    >"$results/fake-agent.log" 2>&1 &
agent_pid=$!
for _ in $(seq 1 100); do
    [[ -S "$agent_socket" ]] && break
    kill -0 "$agent_pid" 2>/dev/null || { cat "$results/fake-agent.log" >&2; exit 1; }
    sleep 0.1
done
[[ -S "$agent_socket" ]] || { echo "The fake agent didn't start listening." >&2; exit 1; }

echo "==> sanity host (driver, node mode) on $csi_socket"
dotnet "$sanity_host" --agent-socket "$agent_socket" --ready-file "$tmp/ready" \
    --endpoint "unix://$csi_socket" --key-file "$key_file" --kubelet-dir "$kubelet_dir" --plugin-dir "$tmp/plugin" \
    --shutdown-timeout 20 --log-level Debug --disk-identity warn \
    >"$results/driver.log" 2>&1 &
host_pid=$!
for _ in $(seq 1 600); do
    [[ -f "$tmp/ready" ]] && break
    kill -0 "$host_pid" 2>/dev/null || { tail -50 "$results/driver.log" >&2; exit 1; }
    sleep 0.1
done
[[ -f "$tmp/ready" ]] || { echo "The driver didn't become ready in 60 s." >&2; tail -50 "$results/driver.log" >&2; exit 1; }

# Staging and target paths laid out as kubelet does (plugins/…, pods/…): the driver counts a SINGLE_NODE_SINGLE_WRITER
# volume's other publishes only under <kubeletDir>/pods. csi-sanity creates both paths itself (mkdir, not -p).
# Default test volume size (10 GiB): loop backing files are sparse, so this costs only what mkfs.xfs writes.
echo "==> csi-sanity"
set +e
"$sanity" \
    --csi.endpoint="unix://$csi_socket" \
    --csi.stagingdir="$kubelet_dir/plugins/staging" \
    --csi.mountdir="$kubelet_dir/pods/target" \
    --ginkgo.junit-report="$results/csi-sanity.xml" \
    --ginkgo.no-color \
    --ginkgo.v \
    "${extra[@]}" 2>&1 | tee "$results/csi-sanity.log"
status=${PIPESTATUS[0]}
set -e
echo "==> csi-sanity exited with $status; results in $results"
exit "$status"
