#!/usr/bin/env bash
# The Helm chart (charts/hypervolume-csi, the source of truth) and the plain manifests (deploy/kubernetes) must
# describe the same objects. Renders both and compares them object by object with test/chart/ChartCheck.cs.
#
#   plain: kubectl kustomize deploy/kubernetes + storageclass-ext4.yaml (the optional class, outside the kustomization)
#   chart: helm template with the default values plus exactly two switches that turn on what the plain set has and the
#          chart's defaults leave out: namespace.create=true (Namespace) and storageClasses.ext4.enabled=true.
#
# Whitelisted differences (ChartCheck.cs, Allowed): Helm's labels on every object's metadata (helm.sh/chart,
# app.kubernetes.io/managed-by, instance, version; never on pod templates or selectors) and
# helm.sh/resource-policy: keep on the CSIDriver and the Namespace. Anything else fails.
#
# Needs helm, the .NET SDK, and kubectl (for kustomize) or Docker (registry.k8s.io/kubectl is used when kubectl isn't
# installed).
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
out="${1:-$(mktemp -d)}"
mkdir -p "$out"
namespace=hypervolume-system

kustomize() {
    if command -v kubectl >/dev/null 2>&1; then
        kubectl kustomize "$repo/deploy/kubernetes"
    else
        docker run --rm -v "$repo/deploy/kubernetes:/k:ro" registry.k8s.io/kubectl:v1.35.0 kustomize /k
    fi
}

{
    kustomize
    echo '---'
    cat "$repo/deploy/kubernetes/storageclass-ext4.yaml"
} > "$out/plain.yaml"

helm template hypervolume-csi "$repo/charts/hypervolume-csi" --namespace "$namespace" \
    --set namespace.create=true --set storageClasses.ext4.enabled=true > "$out/chart.yaml"

echo "==> equivalence: deploy/kubernetes vs charts/hypervolume-csi (rendered in $out)"
dotnet run --file "$repo/test/chart/ChartCheck.cs" -- equivalence "$out/plain.yaml" "$out/chart.yaml"
