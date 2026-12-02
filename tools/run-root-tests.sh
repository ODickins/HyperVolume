#!/usr/bin/env bash
# Runs the RequiresRoot test category (loop devices, mkfs, mount: tests/HyperVolume.Csi.Tests/Devices/RootDeviceTests.cs)
# inside a privileged .NET SDK container, so no root or sudo is needed on the machine itself, only Docker.
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: tools/run-root-tests.sh [extra dotnet test arguments]

Needs: Linux, Docker (your user in the docker group), the loop kernel module.
Runs `dotnet test tests/HyperVolume.Csi.Tests --filter Category=RequiresRoot` in a --privileged
mcr.microsoft.com/dotnet/sdk:11.0 container (override with HYPERVOLUME_SDK_IMAGE) after installing
xfsprogs, e2fsprogs and util-linux in it.

- The repo is mounted read-only at /src and copied (without bin/, obj/, .git) into the container's own
  writable /work, so nothing root-owned is left in your checkout. The container is removed afterwards (--rm).
- The host's /dev is mounted so that loop devices created by losetup appear (a container's own /dev is a
  snapshot). The tests only touch loop devices they create; any still attached to a test file at the end
  are detached.
EOF
}

case "${1:-}" in
    -h|--help) usage; exit 0 ;;
esac

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
image="${HYPERVOLUME_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:11.0}"

docker run --rm --privileged \
    -v /dev:/dev \
    -v "$repo":/src:ro \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    "$image" bash -c '
set -euo pipefail
cleanup() {
    losetup --list --noheadings --output NAME,BACK-FILE 2>/dev/null \
        | awk "\$2 ~ /hvcsi-loop/ {print \$1}" | xargs -r losetup --detach || true
}
trap cleanup EXIT
apt-get update -qq >/dev/null
DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends xfsprogs e2fsprogs util-linux >/dev/null
echo "tools: $(mkfs.xfs -V) | $(mke2fs -V 2>&1 | head -1) | $(findmnt --version)"
mkdir /work
tar -C /src --exclude=bin --exclude=obj --exclude=.git --exclude=artifacts -cf - . | tar -C /work -xf -
cd /work
dotnet test tests/HyperVolume.Csi.Tests --filter Category=RequiresRoot --logger "console;verbosity=normal" "$@"
' run-root-tests "$@"
