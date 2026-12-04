#!/usr/bin/env bash
# Runs the RequiresRoot test category (loop devices, mkfs, mount: tests/HyperVolume.Csi.Tests/Devices/RootDeviceTests.cs)
# inside a privileged .NET SDK container, so no root or sudo is needed on the machine itself, only Docker.
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: tools/run-root-tests.sh [extra dotnet test arguments]

Needs: Linux, Docker (your user in the docker group), the loop kernel module.
Runs `dotnet test tests/HyperVolume.Csi.Tests --filter Category=RequiresRoot` in a --privileged
mcr.microsoft.com/dotnet/sdk:11.0-alpine container (pinned by digest; override with HYPERVOLUME_SDK_IMAGE, which must
be Alpine-based) after installing xfsprogs, e2fsprogs and util-linux from Alpine: the same musl libc and the same
tool versions as the driver image (src/HyperVolume.Csi/Dockerfile, same Alpine release), so the pinned mkfs options
(which need xfsprogs >= 6.13) and the driver's libc calls are tested as they run in production.

- Results: pass `--results-directory /results` (with e.g. `--logger trx`) and they land in artifacts/test-results/.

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
# The driver image's build stage (src/HyperVolume.Csi/Dockerfile); bump both together.
image="${HYPERVOLUME_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:11.0-alpine@sha256:52556c0fb9d0f609ae9aeab9efeeba96f4acc2f7038f7696f2235ccbdbb8e290}"
results="$repo/artifacts/test-results"
mkdir -p "$results"

docker run --rm --privileged \
    -v /dev:/dev \
    -v "$repo":/src:ro \
    -v "$results":/results \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 -e HOST_UID="$(id -u)" -e HOST_GID="$(id -g)" \
    "$image" sh -c 'apk add --no-cache -q bash coreutils findutils gcompat util-linux losetup xfsprogs xfsprogs-extra e2fsprogs e2fsprogs-extra >/dev/null && exec bash -c "$0" "$@"' '
set -euo pipefail
cleanup() {
    losetup --list --noheadings --output NAME,BACK-FILE 2>/dev/null \
        | awk "\$2 ~ /hvcsi-loop/ {print \$1}" | xargs -r losetup --detach || true
    chown -R "$HOST_UID:$HOST_GID" /results || true
}
trap cleanup EXIT
echo "tools: $(mkfs.xfs -V) | $(mke2fs -V 2>&1 | head -1) | $(findmnt --version) | Alpine $(cat /etc/alpine-release)"
mkdir /work
tar -C /src --exclude=bin --exclude=obj --exclude=.git --exclude=artifacts -cf - . | tar -C /work -xf -
cd /work
dotnet test tests/HyperVolume.Csi.Tests --filter Category=RequiresRoot --logger "console;verbosity=normal" "$@"
' run-root-tests "$@"
