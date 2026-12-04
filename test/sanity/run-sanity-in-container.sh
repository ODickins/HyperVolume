#!/usr/bin/env bash
# Runs test/sanity/run-sanity.sh as root inside a privileged .NET SDK container (the tools/run-root-tests.sh approach),
# so the machine itself needs only Docker, no root or sudo.
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: test/sanity/run-sanity-in-container.sh [-- extra csi-sanity arguments]

Needs: Linux, Docker (your user in the docker group), the loop kernel module, and a csi-sanity v5.6.0 binary:
CSI_SANITY=<path>, else csi-sanity on PATH (build one with
`go install github.com/kubernetes-csi/csi-test/v5/cmd/csi-sanity@v5.6.0`; csi-test publishes no binaries).

- Runs in a --privileged mcr.microsoft.com/dotnet/sdk:11.0-alpine container (pinned by digest; override with
  HYPERVOLUME_SDK_IMAGE, which must be Alpine-based) after installing xfsprogs, e2fsprogs and util-linux from Alpine:
  the driver image's libc and tool versions (see tools/run-root-tests.sh). The csi-sanity binary is mounted
  read-only; build it static (CGO_ENABLED=0), though gcompat is installed for a glibc-linked one too.
- The repo is mounted read-only at /src and copied (without bin/, obj/, .git, artifacts/) into the container's own
  /work, so nothing root-owned is left in your checkout. Results (JUnit XML and logs) are copied back to
  artifacts/sanity/ and handed to you.
- The host's /dev is mounted so loop devices created by losetup appear (a container's own /dev is a snapshot).
  run-sanity.sh detaches the loop devices it created; anything still attached to an hvcsi-loop file at the end is
  detached here too. The container is removed afterwards (--rm).
EOF
}

case "${1:-}" in
    -h|--help) usage; exit 0 ;;
    --) shift ;;
esac

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
# The driver image's build stage (src/HyperVolume.Csi/Dockerfile); bump both together.
image="${HYPERVOLUME_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:11.0-alpine@sha256:52556c0fb9d0f609ae9aeab9efeeba96f4acc2f7038f7696f2235ccbdbb8e290}"
sanity="${CSI_SANITY:-$(command -v csi-sanity || true)}"
[[ -x "$sanity" ]] || { echo "csi-sanity not found: put it on PATH or set CSI_SANITY (see --help)." >&2; exit 2; }
results="$repo/artifacts/sanity"
mkdir -p "$results"

docker run --rm --privileged \
    -v /dev:/dev \
    -v "$repo":/src:ro \
    -v "$(readlink -f "$sanity")":/usr/local/bin/csi-sanity:ro \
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
echo "tools: $(mkfs.xfs -V) | $(findmnt --version) | Alpine $(cat /etc/alpine-release)"
mkdir /work
tar -C /src --exclude=bin --exclude=obj --exclude=.git --exclude=artifacts -cf - . | tar -C /work -xf -
/work/test/sanity/run-sanity.sh --results /results -- "$@"
' run-sanity-in-container "$@"
