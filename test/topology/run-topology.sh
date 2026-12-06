#!/usr/bin/env bash
# OCFS2 topology check in kind (plan 07 Tests): the chart's OCFS2 objects (pinned external-provisioner, registrar,
# StorageClass with allowedTopologies) with the OCFS2 driver replaced by tests/HyperVolume.Csi.Ocfs2.TopologyHost (the real
# driver, a fake agent, fake o2cb/device layers). Checks:
#   1. the OCFS2 driver registers only on the labelled worker, with both topology keys;
#   2. an OCFS2 PVC used by an unpinned pod is provisioned for, and the pod scheduled to, the labelled worker;
#   3. an OCFS2 PVC whose pod is pinned to the unlabelled worker is never provisioned (stays Pending);
#   4. after the opt-out runbook (remove the label, then the topology labels) a new OCFS2 pod schedules nowhere.
# NodeStage itself isn't exercised (no disks in kind). Needs Docker, kind, kubectl, helm and the .NET SDK. Keeps the cluster with KEEP=1.
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
cluster="${CLUSTER:-hvocfs2-topology}"
ns=hypervolume-system
image=hvocfs2-topology:dev

cleanup() {
    local status=$?
    if [[ "${KEEP:-0}" != 1 ]]; then kind delete cluster --name "$cluster" >/dev/null 2>&1 || true; fi
    exit "$status"
}
trap cleanup EXIT

echo "==> kind cluster $cluster (1 control plane, 2 workers)"
kind delete cluster --name "$cluster" >/dev/null 2>&1 || true
cat <<'EOF' | kind create cluster --name "$cluster" --wait 120s --config -
kind: Cluster
apiVersion: kind.x-k8s.io/v1alpha4
nodes:
  - role: control-plane
  - role: worker
  - role: worker
EOF
ctx="kind-$cluster"
k() { kubectl --context "$ctx" "$@"; }
workers=($(k get nodes -l '!node-role.kubernetes.io/control-plane' -o jsonpath='{.items[*].metadata.name}'))
labelled="${workers[0]}"; unlabelled="${workers[1]}"

echo "==> topology host image"
context="$(mktemp -d)"
# Self-contained: the host references the driver executables, which publish self-contained (NETSDK1151 otherwise).
dotnet publish "$repo/tests/HyperVolume.Csi.Ocfs2.TopologyHost" -c Release -r linux-x64 --self-contained -o "$context/app" -v q >/dev/null
docker build -q -f "$repo/test/topology/Dockerfile" -t "$image" "$context" >/dev/null
rm -rf "$context"
kind load docker-image --name "$cluster" "$image" >/dev/null

echo "==> chart (OCFS2 driver image = the topology host)"
k create namespace "$ns"
k label namespace "$ns" pod-security.kubernetes.io/enforce=privileged
k -n "$ns" create secret generic hypervolume-auth --from-literal=authKey=topology-key
helm --kube-context "$ctx" install hypervolume-csi "$repo/charts/hypervolume-csi" -n "$ns" \
    --set ocfs2.enabled=true --set ocfs2.image.registry= --set ocfs2.image.repository=hvocfs2-topology \
    --set ocfs2.image.tag=dev --set ocfs2.image.pullPolicy=Never --set ocfs2.resizer.enabled=false \
    --set node.nodeSelector.hypervolume\\.io/none=none >/dev/null    # keep the xfs/ext4 DaemonSet off (no agent here)
k label node "$labelled" hypervolume.io/ocfs2=true

echo "==> 1. registration on the labelled worker only"
for _ in $(seq 120); do
    [[ "$(k get node "$labelled" -o jsonpath='{.metadata.labels.ocfs2\.hypervolume\.io/enabled}')" == true ]] && break
    sleep 2
done
[[ "$(k get node "$labelled" -o jsonpath='{.metadata.labels.ocfs2\.hypervolume\.io/enabled}')" == true ]] \
    || { k -n "$ns" logs ds/hypervolume-ocfs2-node -c hypervolume-ocfs2 --tail=50 || true; echo "FAILED: no OCFS2 topology on $labelled" >&2; exit 1; }
[[ -n "$(k get node "$labelled" -o jsonpath='{.metadata.labels.ocfs2\.hypervolume\.io/storage}')" ]] || { echo "FAILED: no storage key" >&2; exit 1; }
[[ -z "$(k get node "$unlabelled" -o jsonpath='{.metadata.labels.ocfs2\.hypervolume\.io/enabled}')" ]] || { echo "FAILED: $unlabelled registered" >&2; exit 1; }
echo "    $labelled registered ocfs2.hypervolume.io with both keys; $unlabelled didn't"

pvc_pod() { # name, extra pod spec (yaml lines, indented 2)
    cat <<EOF | k apply -f - >/dev/null
apiVersion: v1
kind: PersistentVolumeClaim
metadata: {name: $1, namespace: default}
spec:
  accessModes: [ReadWriteMany]
  storageClassName: hypervolume-ocfs2
  resources: {requests: {storage: 1Gi}}
---
apiVersion: v1
kind: Pod
metadata: {name: $1, namespace: default}
spec:
$2
  containers: [{name: c, image: registry.k8s.io/pause:3.10, volumeMounts: [{name: v, mountPath: /data}]}]
  volumes: [{name: v, persistentVolumeClaim: {claimName: $1}}]
EOF
}

echo "==> 2. unpinned pod: provisioned on and scheduled to $labelled"
pvc_pod rwx-a "  terminationGracePeriodSeconds: 0"
for _ in $(seq 90); do [[ "$(k get pvc rwx-a -o jsonpath='{.status.phase}')" == Bound ]] && break; sleep 2; done
[[ "$(k get pvc rwx-a -o jsonpath='{.status.phase}')" == Bound ]] || { k describe pvc rwx-a; echo "FAILED: rwx-a not bound" >&2; exit 1; }
[[ "$(k get pod rwx-a -o jsonpath='{.spec.nodeName}')" == "$labelled" ]] || { echo "FAILED: rwx-a not on $labelled" >&2; exit 1; }
pv="$(k get pvc rwx-a -o jsonpath='{.spec.volumeName}')"
k get pv "$pv" -o jsonpath='{.spec.nodeAffinity}' | grep -q 'ocfs2.hypervolume.io/storage' || { echo "FAILED: PV without OCFS2 node affinity" >&2; exit 1; }
k get pv "$pv" -o jsonpath='{.spec.csi.volumeHandle}' | grep -q '/ocfs2/' || { echo "FAILED: volume handle isn't <storageId>/ocfs2/<name>" >&2; exit 1; }
echo "    bound $pv, pod on $labelled"

echo "==> 3. pod pinned to $unlabelled: never provisioned"
pvc_pod rwx-b "  nodeSelector: {kubernetes.io/hostname: $unlabelled}"
sleep 45
[[ "$(k get pvc rwx-b -o jsonpath='{.status.phase}')" == Pending ]] || { echo "FAILED: rwx-b bound on an unlabelled node" >&2; exit 1; }
echo "    rwx-b Pending as expected"

echo "==> 4. opt-out runbook: no stale scheduling"
k delete pod rwx-a rwx-b --wait=false >/dev/null
k label node "$labelled" hypervolume.io/ocfs2-
k label node "$labelled" ocfs2.hypervolume.io/enabled- ocfs2.hypervolume.io/storage-
for _ in $(seq 60); do [[ -z "$(k -n "$ns" get pods -l app.kubernetes.io/component=ocfs2-node -o name)" ]] && break; sleep 2; done
pvc_pod rwx-c "  terminationGracePeriodSeconds: 0"
sleep 45
[[ "$(k get pvc rwx-c -o jsonpath='{.status.phase}')" == Pending && -z "$(k get pod rwx-c -o jsonpath='{.spec.nodeName}')" ]] \
    || { echo "FAILED: rwx-c scheduled after the opt-out" >&2; exit 1; }
echo "    rwx-c Pending: no node left with the OCFS2 topology"

echo "==> OK: OCFS2 topology checks passed"
