#!/usr/bin/env bash
# Every static check of the Helm chart (charts/hypervolume-csi); CI's chart job runs it, and it runs locally too.
#   1. chart version and appVersion = the product Version in Directory.Build.props;
#   2. helm lint --strict with the default values, values.k3s.yaml and ci/all-on-values.yaml;
#   3. helm template for kubeadm (defaults), k3s and all-on, then kubeconform -strict against Kubernetes 1.35.0 (the
#      minimum) and 1.37.0 (the latest), with the Prometheus Operator CRD schemas (PodMonitor, PrometheusRule) from
#      the datreeio/CRDs-catalog, pinned by commit;
#   4. the render guards: a key value under auth and clashing ports must fail with their messages;
#   5. test/chart/check-equivalence.sh (chart vs deploy/kubernetes);
#   6. the RBAC diff against the pinned external-provisioner's and external-resizer's upstream rbac.yaml, fetched at
#      the tags the chart pins;
#   7. OCFS2 (plan 07): the existing objects render byte-identically with ocfs2.enabled true and false (defaults and
#      all-on), the OCFS2 render guards, and the OCFS2 RBAC against the same upstream rbac.yaml.
# Renders land in the directory given as $1 (default: a temp dir), e.g. for test/resizer/run-resizer-startup.sh --chart.
# Needs helm (v4), kubeconform, the .NET SDK, curl, and kubectl or Docker (for kustomize).
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
chart="$repo/charts/hypervolume-csi"
out="${1:-$(mktemp -d)}"
mkdir -p "$out"
namespace=hypervolume-system
crds_catalog="https://raw.githubusercontent.com/datreeio/CRDs-catalog/a156431e79b70bc42c4a280a90abc1d5f1045e69/{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json"
monitoring_apis=(--api-versions monitoring.coreos.com/v1/PodMonitor --api-versions monitoring.coreos.com/v1/PrometheusRule)
chartcheck=(dotnet run --file "$repo/test/chart/ChartCheck.cs" --)

echo "==> 1. chart version = product version"
product="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/Directory.Build.props" | head -n1)"
chart_version="$(sed -n 's/^version:[[:space:]]*"\{0,1\}\([^"]*\)"\{0,1\}[[:space:]]*$/\1/p' "$chart/Chart.yaml")"
app_version="$(sed -n 's/^appVersion:[[:space:]]*"\{0,1\}\([^"]*\)"\{0,1\}[[:space:]]*$/\1/p' "$chart/Chart.yaml")"
echo "    Directory.Build.props $product, Chart.yaml version $chart_version, appVersion $app_version"
if [[ -z "$product" || "$chart_version" != "$product" || "$app_version" != "$product" ]]; then
    echo "FAILED: set version and appVersion in charts/hypervolume-csi/Chart.yaml to $product (Directory.Build.props)." >&2
    exit 1
fi

echo "==> 2. helm lint --strict"
helm lint --strict "$chart"
helm lint --strict "$chart" -f "$chart/values.k3s.yaml"
# (helm lint has no --api-versions: the PodMonitor/PrometheusRule are skipped here and rendered in step 3.)
helm lint --strict "$chart" -f "$chart/ci/all-on-values.yaml"

echo "==> 3. helm template + kubeconform (1.35.0, 1.37.0)"
helm template hypervolume-csi "$chart" -n "$namespace" > "$out/kubeadm.yaml"
helm template hypervolume-csi "$chart" -n "$namespace" -f "$chart/values.k3s.yaml" > "$out/k3s.yaml"
helm template hypervolume-csi "$chart" -n "$namespace" -f "$chart/ci/all-on-values.yaml" "${monitoring_apis[@]}" > "$out/all-on.yaml"
grep -q '^kind: PodMonitor' "$out/all-on.yaml" && grep -q '^kind: PrometheusRule' "$out/all-on.yaml" \
    || { echo "FAILED: the all-on render has no PodMonitor/PrometheusRule." >&2; exit 1; }
if grep -q 'monitoring.coreos.com' "$out/kubeadm.yaml"; then
    echo "FAILED: the default render contains Prometheus Operator objects." >&2; exit 1
fi
for version in 1.35.0 1.37.0; do
    echo "    Kubernetes $version"
    kubeconform -strict -summary -kubernetes-version "$version" \
        -schema-location default -schema-location "$crds_catalog" \
        "$out/kubeadm.yaml" "$out/k3s.yaml" "$out/all-on.yaml"
done

echo "==> 4. render guards"
expect_failure() {
    local message="$1"; shift
    local output
    if output="$(helm template hypervolume-csi "$chart" -n "$namespace" "$@" 2>&1)"; then
        echo "FAILED: helm template $* rendered; it must fail." >&2; exit 1
    fi
    grep -qF -- "$message" <<<"$output" || { echo "FAILED: helm template $* failed without '$message':" >&2; echo "$output" >&2; exit 1; }
    echo "    refused as expected: $*"
}
# Placeholder values only: the guard is what's being tested.
expect_failure "auth.key is not supported: this chart never takes the pool key as a value" --set auth.key=placeholder
expect_failure "auth.authKey is not supported" --set auth.authKey=placeholder
expect_failure "the node pod's ports must differ" --set node.registrar.port=9811
expect_failure "must be below node.terminationGracePeriodSeconds" --set node.terminationGracePeriodSeconds=100
expect_failure "value must be one of 'off', 'warn', 'strict'" --set driver.diskIdentity=on
expect_failure "maximum: got 4, want 3" --set driver.agent.connections=4

echo "==> 5. chart vs deploy/kubernetes"
"$repo/test/chart/check-equivalence.sh" "$out/equivalence"

echo "==> 6. RBAC vs the pinned sidecars' upstream rbac.yaml"
tag_of() { grep -o "sig-storage/$1:v[0-9][^@\"]*" "$out/kubeadm.yaml" | head -n1 | cut -d: -f2; }
provisioner_tag="$(tag_of csi-provisioner)"
resizer_tag="$(tag_of csi-resizer)"
[[ -n "$provisioner_tag" && -n "$resizer_tag" ]] || { echo "FAILED: no csi-provisioner/csi-resizer tag in the render." >&2; exit 1; }
echo "    external-provisioner $provisioner_tag, external-resizer $resizer_tag"
curl -sSfL -o "$out/provisioner-rbac.yaml" \
    "https://raw.githubusercontent.com/kubernetes-csi/external-provisioner/$provisioner_tag/deploy/kubernetes/rbac.yaml"
curl -sSfL -o "$out/resizer-rbac.yaml" \
    "https://raw.githubusercontent.com/kubernetes-csi/external-resizer/$resizer_tag/deploy/kubernetes/rbac.yaml"
"${chartcheck[@]}" rbac "$out/kubeadm.yaml" "$out/provisioner-rbac.yaml" "$out/resizer-rbac.yaml"

echo "==> 7. OCFS2: existing objects unchanged with ocfs2.enabled on and off, guards, RBAC"
helm template hypervolume-csi "$chart" -n "$namespace" --set ocfs2.enabled=false > "$out/ocfs2-off.yaml"
helm template hypervolume-csi "$chart" -n "$namespace" --set ocfs2.enabled=true > "$out/ocfs2-on.yaml"
"${chartcheck[@]}" ocfs2-onoff "$out/ocfs2-off.yaml" "$out/ocfs2-on.yaml"
cmp -s "$out/ocfs2-off.yaml" "$out/kubeadm.yaml" || { echo "FAILED: the default render isn't the ocfs2.enabled=false render." >&2; exit 1; }
helm template hypervolume-csi "$chart" -n "$namespace" -f "$chart/ci/all-on-values.yaml" "${monitoring_apis[@]}" --set ocfs2.enabled=false > "$out/all-on-ocfs2-off.yaml"
"${chartcheck[@]}" ocfs2-onoff "$out/all-on-ocfs2-off.yaml" "$out/all-on.yaml"
expect_failure "the OCFS2 pod is hostNetwork, so its ports are host ports" --set ocfs2.enabled=true --set ocfs2.httpPort=9811
expect_failure "the OCFS2 pod is hostNetwork, so its ports are host ports" --set ocfs2.enabled=true --set ocfs2.registrar.httpPort=9821
expect_failure "driver.maxVolumesHeadroom (1) must be at least ocfs2.maxVolumesPerNode + 1 (9)" --set ocfs2.enabled=true --set ocfs2.enforceHeadroom=true
expect_failure "ocfs2.storageClass.name must differ" --set ocfs2.enabled=true --set ocfs2.storageClass.name=hypervolume-xfs
expect_failure "ocfs2.shutdownTimeoutSeconds (120) must be below" --set ocfs2.enabled=true --set ocfs2.shutdownTimeoutSeconds=120
helm template hypervolume-csi "$chart" -n "$namespace" --set ocfs2.enabled=true --set driver.maxVolumesHeadroom=9 --set ocfs2.enforceHeadroom=true > /dev/null
"${chartcheck[@]}" rbac-ocfs2 "$out/all-on.yaml" "$out/provisioner-rbac.yaml" "$out/resizer-rbac.yaml"

# helm upgrade --reuse-values from a release whose values have no ocfs2 key (v0.1.0-rc.5 and earlier) must still
# render, and render exactly what the defaults do.
helm template hypervolume-csi "$chart" -n "$namespace" --set ocfs2=null > "$out/no-ocfs2-key.yaml"
cmp -s "$out/no-ocfs2-key.yaml" "$out/ocfs2-off.yaml" || { echo "FAILED: values without an ocfs2 key render differently from ocfs2.enabled=false" >&2; exit 1; }
echo "OK: values without an ocfs2 key (helm upgrade --reuse-values from rc.5) render the same as ocfs2 off"

echo "==> OK: chart checks passed (renders in $out)"
