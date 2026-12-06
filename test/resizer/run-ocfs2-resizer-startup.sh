#!/usr/bin/env bash
# Plan 07: the same check for the OCFS2 driver (ocfs2.hypervolume.io). Starts the pinned external-resizer against the OCFS2 binary in resizer mode and checks that it picks
# trivial mode (expansion node-side: NodeExpandVolume). No Kubernetes API server is needed: the resizer reads the driver's
# capabilities before it talks to the API, so a kubeconfig pointing at nothing is enough; it is stopped after that.
# Bash: the driver is Linux-only. Needs Docker and a built driver (or --image to run the driver image instead).
set -euo pipefail

usage() {
    cat <<'EOT'
Usage: test/resizer/run-ocfs2-resizer-startup.sh [--image <driver image>] [--configuration Debug|Release] [--chart <rendered.yaml>]

Default: runs the built driver (src/HyperVolume.Csi.Ocfs2/bin/<configuration>/net11.0/HyperVolume.Csi.Ocfs2.dll, default Debug) with
`dotnet`, in --mode resizer, on a Unix socket in a temp folder. With --image, runs that image (e.g.
ghcr.io/odickins/hypervolume-ocfs2:dev) as its default non-root user with a read-only root filesystem, as the resizer
Deployment does. Then runs registry.k8s.io/sig-storage/csi-resizer (pinned by digest) with --csi-address on the same
socket and expects, within 30 s, its log line "The CSI driver supports node resize only, using trivial resizer".
Exit 0 when it does; the logs are printed otherwise.

--chart <rendered.yaml>: take both containers' arguments from the resizer Deployment in that file (helm template
charts/hypervolume-csi with ocfs2.enabled=true) instead of the built-in ones: the driver's with its
--endpoint replaced by the test socket, external-resizer's verbatim (leader election included) plus a kubeconfig that
points nowhere and --v=5. Needs the .NET SDK (test/chart/ChartCheck.cs reads the file).
EOT
}

resizer_image="registry.k8s.io/sig-storage/csi-resizer:v2.3.1@sha256:d5b040c2f6ffb25127169feeb845aaf1fa3279e510d71fbebe386b5becc625cc"
driver_image=""
configuration="Debug"
chart=""
while (($#)); do
    case "$1" in
        -h|--help) usage; exit 0 ;;
        --image) driver_image="$2"; shift 2 ;;
        --configuration) configuration="$2"; shift 2 ;;
        --chart) chart="$2"; shift 2 ;;
        *) echo "Unknown argument: $1" >&2; usage >&2; exit 2 ;;
    esac
done

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"

# Arguments: built in, or the rendered resizer Deployment's (--chart).
driver_args=(--mode resizer --http-port 0)
resizer_args=(--csi-address=/csi/csi.sock --leader-election=false --timeout=120s)
if [[ -n "$chart" ]]; then
    read_args() { dotnet run --file "$repo/test/chart/ChartCheck.cs" -- args "$chart" Deployment hypervolume-ocfs2-resizer "$1"; }
    mapfile -t driver_args < <(read_args hypervolume-ocfs2 | grep -v '^--endpoint')
    mapfile -t resizer_args < <(read_args csi-resizer)
    ((${#driver_args[@]} && ${#resizer_args[@]})) || { echo "No resizer Deployment args in $chart." >&2; exit 2; }
    echo "==> arguments from $chart: driver ${driver_args[*]}; external-resizer ${resizer_args[*]}"
fi
tmp="$(mktemp -d /tmp/hvr.XXXX)"
chmod 777 "$tmp"
driver_pid=""
driver_container="hvocfs2-resizer-test-$$"
resizer_container="hvocfs2-external-resizer-test-$$"

cleanup() {
    local status=$?
    set +e
    docker rm -f "$resizer_container" "$driver_container" >/dev/null 2>&1
    [[ -n "$driver_pid" ]] && kill -TERM "$driver_pid" 2>/dev/null && wait "$driver_pid" 2>/dev/null
    rm -rf "$tmp"
    exit "$status"
}
trap cleanup EXIT

cat > "$tmp/kubeconfig" <<'EOT'
apiVersion: v1
kind: Config
clusters:
  - name: none
    cluster:
      server: https://127.0.0.1:1
contexts:
  - name: none
    context: {cluster: none, user: none}
current-context: none
users:
  - name: none
    user: {token: none}
EOT

if [[ -n "$driver_image" ]]; then
    echo "==> driver image $driver_image, --mode resizer (non-root, read-only rootfs)"
    docker run -d --name "$driver_container" --read-only --network none -v "$tmp:/csi" "$driver_image" \
        "${driver_args[@]}" --endpoint unix:///csi/csi.sock >/dev/null
else
    dll="$repo/src/HyperVolume.Csi.Ocfs2/bin/$configuration/net11.0/HyperVolume.Csi.Ocfs2.dll"
    [[ -f "$dll" ]] || { echo "$dll not found: build the solution first (or use --image)." >&2; exit 2; }
    echo "==> driver $dll, --mode resizer"
    dotnet "$dll" "${driver_args[@]}" --endpoint "unix://$tmp/csi.sock" >"$tmp/driver.log" 2>&1 &
    driver_pid=$!
fi

for _ in $(seq 1 100); do
    [[ -S "$tmp/csi.sock" ]] && break
    sleep 0.1
done
[[ -S "$tmp/csi.sock" ]] || { echo "The driver didn't create its socket." >&2; cat "$tmp/driver.log" 2>/dev/null; docker logs "$driver_container" 2>/dev/null; exit 1; }
chmod 666 "$tmp/csi.sock" 2>/dev/null || true

echo "==> external-resizer ${resizer_image%@*}"
docker run -d --name "$resizer_container" --network none -v "$tmp:/csi" "$resizer_image" \
    "${resizer_args[@]}" --kubeconfig=/csi/kubeconfig --v=5 >/dev/null

expected="The CSI driver supports node resize only, using trivial resizer"
for _ in $(seq 1 60); do
    if docker logs "$resizer_container" 2>&1 | grep -q "$expected"; then
        docker logs "$resizer_container" 2>&1 | grep -E "GRPC (call|response)|trivial resizer" | grep -v Probe | cut -c1-220
        echo "==> OK: external-resizer selected trivial mode"
        exit 0
    fi
    sleep 0.5
done

echo "==> FAILED: external-resizer didn't select trivial mode within 30 s" >&2
docker logs "$resizer_container" 2>&1 | grep -v '\[core\]' | tail -40 >&2
exit 1
