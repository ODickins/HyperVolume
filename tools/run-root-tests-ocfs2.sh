#!/usr/bin/env bash
# Runs the OCFS2 driver's RequiresRoot tests (tests/HyperVolume.Csi.Ocfs2.Tests/Root) in a privileged container of the
# driver image's base (Debian trixie) with ocfs2-tools: the existing runner (tools/run-root-tests.sh, Alpine) can't install ocfs2-tools and is unchanged.
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: tools/run-root-tests-ocfs2.sh [--kernel] [extra dotnet test arguments]

Needs: Linux, Docker (your user in the docker group), the loop kernel module.
Runs `dotnet test tests/HyperVolume.Csi.Ocfs2.Tests --filter Category=RequiresRoot` in a --privileged container of the
driver image's own base (the BASE_IMAGE that src/HyperVolume.Csi.Ocfs2/Dockerfile pins: Debian trixie-slim by digest),
after installing, from the same snapshot.debian.org timestamp the image uses (DEBIAN_SNAPSHOT), the exact ocfs2-tools
version the Dockerfile pins (OCFS2_TOOLS_VERSION; both read from the Dockerfile) and util-linux, and the SDK global.json pins with the Dockerfile's dotnet-install (same commit and SHA-256;
there is no Debian .NET 11 SDK image). So the tests cover the ocfs2-tools the image ships, printed at the start of
every run.

HYPERVOLUME_OCFS2_SDK_IMAGE=<image>: another apt-based image instead (one with the SDK skips dotnet-install). The tests
then cover that distribution's ocfs2-tools (e.g. mcr.microsoft.com/dotnet/sdk:11.0, Ubuntu 26.04: 1.8.9); the run
compares it with the image's pinned version and says whether they match.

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
dockerfile="$repo/src/HyperVolume.Csi.Ocfs2/Dockerfile"
arg_of() { sed -n "s/^ARG $1=//p" "$dockerfile" | head -1; }
base_image="$(arg_of BASE_IMAGE)"
install_commit="$(arg_of DOTNET_INSTALL_COMMIT)"
install_sha256="$(arg_of DOTNET_INSTALL_SHA256)"
tools_version="$(arg_of OCFS2_TOOLS_VERSION)"
snapshot="$(arg_of DEBIAN_SNAPSHOT)"
[[ -n "$base_image" && -n "$install_commit" && -n "$install_sha256" && -n "$tools_version" && -n "$snapshot" ]] \
    || { echo "can't read BASE_IMAGE/DOTNET_INSTALL_*/OCFS2_TOOLS_VERSION/DEBIAN_SNAPSHOT from $dockerfile" >&2; exit 1; }
image="${HYPERVOLUME_OCFS2_SDK_IMAGE:-$base_image}"
same_as_image=0
[[ "$image" == "$base_image" ]] && same_as_image=1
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
    -e INSTALL_COMMIT="$install_commit" -e INSTALL_SHA256="$install_sha256" -e SAME_AS_IMAGE="$same_as_image" -e TOOLS_VERSION="$tools_version" -e SNAPSHOT="$snapshot" \
    --platform linux/amd64 "$image" bash -c '
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
tools=ocfs2-tools
if [[ "$SAME_AS_IMAGE" == 1 ]]; then
    # Exactly the image'"'"'s package, from the same snapshot.debian.org timestamp as the Dockerfile.
    tools="ocfs2-tools=$TOOLS_VERSION"
    printf "%s\n" \
        "Types: deb" "URIs: http://snapshot.debian.org/archive/debian/$SNAPSHOT" "Suites: trixie trixie-updates" \
        "Components: main" "Signed-By: /usr/share/keyrings/debian-archive-keyring.pgp" "Check-Valid-Until: no" "" \
        "Types: deb" "URIs: http://snapshot.debian.org/archive/debian-security/$SNAPSHOT" "Suites: trixie-security" \
        "Components: main" "Signed-By: /usr/share/keyrings/debian-archive-keyring.pgp" "Check-Valid-Until: no" \
        > /etc/apt/sources.list.d/debian.sources
fi
apt-get update -qq >/dev/null && apt-get install -y -qq --no-install-recommends "$tools" util-linux mount kmod >/dev/null
if ! command -v dotnet >/dev/null; then
    # The SDK as the Dockerfile installs it: dotnet-install at the pinned commit, checked against its SHA-256.
    apt-get install -y -qq --no-install-recommends ca-certificates curl libssl3t64 libstdc++6 libgcc-s1 libicu76 >/dev/null
    curl -sSfL "https://raw.githubusercontent.com/dotnet/install-scripts/$INSTALL_COMMIT/src/dotnet-install.sh" -o /tmp/dotnet-install.sh
    echo "$INSTALL_SHA256  /tmp/dotnet-install.sh" | sha256sum -c - >/dev/null
    bash /tmp/dotnet-install.sh --jsonfile /src/global.json --install-dir /usr/share/dotnet --no-path >/dev/null
    export DOTNET_ROOT=/usr/share/dotnet PATH="/usr/share/dotnet:$PATH"
fi
cleanup() {
    losetup --list --noheadings --output NAME,BACK-FILE 2>/dev/null | grep hvocfs2-loop | cut -d" " -f1 | xargs -r losetup --detach || true
    chown -R "$HOST_UID:$HOST_GID" /results || true
}
trap cleanup EXIT
echo "tools: $(dpkg-query -W -f "ocfs2-tools \${Version}" ocfs2-tools) | $(findmnt --version) | $(. /etc/os-release && echo "$PRETTY_NAME")"
installed="$(dpkg-query -W -f "\${Version}" ocfs2-tools)"
if [[ "$installed" == "$TOOLS_VERSION" ]]; then
    echo "these tests cover ocfs2-tools $installed: the driver image'"'"'s pinned version"
else
    echo "NOTE: these tests cover ocfs2-tools $installed, NOT the driver image'"'"'s pinned $TOOLS_VERSION"
fi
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
