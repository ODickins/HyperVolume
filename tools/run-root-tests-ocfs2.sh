#!/usr/bin/env bash
# Runs the OCFS2 driver's RequiresRoot tests (tests/HyperVolume.Csi.Ocfs2.Tests/Root) in a privileged Debian container
# with ocfs2-tools: the existing runner (tools/run-root-tests.sh, Alpine) can't install ocfs2-tools and is unchanged.
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: tools/run-root-tests-ocfs2.sh [--kernel] [extra dotnet test arguments]

Needs: Linux, Docker (your user in the docker group), the loop kernel module.
Runs `dotnet test tests/HyperVolume.Csi.Ocfs2.Tests --filter Category=RequiresRoot` in a --privileged
mcr.microsoft.com/dotnet/sdk:11.0 container (Ubuntu 26.04: there is no Debian .NET 11 SDK image; override with
HYPERVOLUME_OCFS2_SDK_IMAGE, apt-based) after installing ocfs2-tools and util-linux: ocfs2-tools 1.8.9, the version
src/HyperVolume.Csi.Ocfs2/Dockerfile installs from Debian trixie (the build-time check there pins >= 1.8.7 and -U).

Default: the tool tests only (mkfs.ocfs2 -U and the pinned arguments, debugfs.ocfs2 stats/slotmap/hb, tunefs.ocfs2 -S
offline). No kernel module is loaded and nothing touches configfs.

--kernel: also the kernel tests (local mount, a one-node global-heartbeat cluster in configfs, online grow, the
region's EBUSY while mounted, leave). They load the ocfs2 modules into THIS machine's kernel and start an o2hb heartbeat
on a loop device: if that device stalls the kernel self-fences (reboots the machine). Use a disposable VM only. When the
kernel has no ocfs2 module the tests are skipped and say so (one run on a host with the modules is required before a
release, plan 07).

- Results: pass `--results-directory /results` (with e.g. `--logger trx`) and they land in artifacts/test-results/.
- The repo is mounted read-only and copied into the container; the container is removed afterwards (--rm).
EOF
}

kernel=0
case "${1:-}" in
    -h|--help) usage; exit 0 ;;
    --kernel) kernel=1; shift ;;
esac

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
image="${HYPERVOLUME_OCFS2_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:11.0}"
results="$repo/artifacts/test-results"
mkdir -p "$results"

extra=()
if [[ "$kernel" == 1 ]]; then
    echo "WARNING: --kernel loads the ocfs2 modules into this machine's kernel and runs an o2hb heartbeat; a stalled device reboots it." >&2
    extra=(-v /lib/modules:/lib/modules:ro -e HYPERVOLUME_OCFS2_KERNEL_TESTS=1)
fi

docker run --rm --privileged \
    -v /dev:/dev \
    -v "$repo":/src:ro \
    -v "$results":/results \
    "${extra[@]}" \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 -e HOST_UID="$(id -u)" -e HOST_GID="$(id -g)" -e HYPERVOLUME_OCFS2_ROOT_TESTS=1 \
    "$image" bash -c '
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq >/dev/null && apt-get install -y -qq --no-install-recommends ocfs2-tools util-linux kmod >/dev/null
cleanup() {
    losetup --list --noheadings --output NAME,BACK-FILE 2>/dev/null | grep hvocfs2-loop | cut -d" " -f1 | xargs -r losetup --detach || true
    chown -R "$HOST_UID:$HOST_GID" /results || true
}
trap cleanup EXIT
echo "tools: $(dpkg-query -W -f "ocfs2-tools \${Version}" ocfs2-tools) | $(findmnt --version) | $(. /etc/os-release && echo "$PRETTY_NAME")"
usage_text="$(mkfs.ocfs2 --help 2>&1 || true)"
grep -q -- "-U uuid" <<<"$usage_text" && echo "mkfs.ocfs2 accepts -U" || { echo "FAILED: mkfs.ocfs2 has no -U" >&2; exit 1; }
if [[ "${HYPERVOLUME_OCFS2_KERNEL_TESTS:-0}" == 1 ]]; then
    for m in ocfs2_stack_o2cb ocfs2_dlmfs ocfs2; do modprobe "$m" 2>/dev/null || echo "no $m module in this kernel: the kernel tests skip"; done
    mountpoint -q /sys/kernel/config || mount -t configfs configfs /sys/kernel/config || true
    mkdir -p /dlm && (mountpoint -q /dlm || mount -t ocfs2_dlmfs ocfs2_dlmfs /dlm || true)
fi
mkdir /work
tar -C /src --exclude=bin --exclude=obj --exclude=.git --exclude=artifacts -cf - . | tar -C /work -xf -
cd /work
dotnet test tests/HyperVolume.Csi.Ocfs2.Tests --filter Category=RequiresRoot --logger "console;verbosity=normal" "$@"
' run-root-tests-ocfs2 "$@"
