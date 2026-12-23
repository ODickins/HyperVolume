# HyperVolume CSI: plain Kubernetes manifests

The node plugin and the resizer from plain YAML (kustomize-friendly). The Helm chart
[`charts/hypervolume-csi`](../../charts/hypervolume-csi/README.md) is the **source of truth** and the recommended install;
these files are the same objects for `kubectl apply -k`. Change the chart first, then these files: CI's chart job fails
when the chart's default render and these files differ (`test/chart/check-equivalence.sh`; the only allowed differences
are Helm's own labels and `helm.sh/resource-policy: keep` on the CSIDriver and Namespace).
Installation, verification and recovery procedures: [`docs/reference/runbook.md`](../../docs/reference/runbook.md).

| File | What |
|---|---|
| `namespace.yaml` | `hypervolume-system`, Pod Security Admission `privileged` |
| `csidriver.yaml` | `CSIDriver csi.hypervolume.io`: `attachRequired: false`, `podInfoOnMount: false`, `fsGroupPolicy: File`, `storageCapacity: true`, `Persistent` only |
| `rbac-node.yaml` | ServiceAccount `hypervolume-csi-node`, ClusterRole + binding (the union for every container in the node pod; the file's header lists each difference from the provisioner's upstream `rbac.yaml`), and the Role + binding `hypervolume-csi-node-capacity` for capacity tracking |
| `daemonset-node.yaml` | the node DaemonSet: driver + external-provisioner (`--node-deployment`) + node-driver-registrar + livenessprobe |
| `rbac-resizer.yaml` | ServiceAccount `hypervolume-csi-resizer`, ClusterRole + binding, leader-election Role + binding (the header compares it with external-resizer's upstream `rbac.yaml`) |
| `deployment-resizer.yaml` | the resizer Deployment: driver `--mode resizer` (key-less) + external-resizer in trivial mode, both non-root |
| `storageclass-xfs.yaml` | `hypervolume-xfs`: `WaitForFirstConsumer`, xfs, `allowVolumeExpansion: true`, `reclaimPolicy: Delete` |
| `storageclass-ext4.yaml` | `hypervolume-ext4`: the same with ext4 |
| `kustomization.yaml` | all of the above, plus the driver image setting |
| `examples/` | a test PVC and pod (not part of the kustomization) |

There is deliberately **no Secret manifest**: the pool key never goes into a file in this repository or onto a
command line. Create `hypervolume-auth` from `auth show-key` before applying (runbook, "Install" step 2):

```bash
umask 077
read -rs -p 'authKey: ' key && printf '%s' "$key" > ./authKey && unset key && echo
kubectl create namespace hypervolume-system --dry-run=client -o yaml | kubectl apply -f -
kubectl create secret generic hypervolume-auth -n hypervolume-system --from-file=authKey=./authKey
rm -f ./authKey
```

Then:

```bash
kubectl apply -k deploy/kubernetes
```

## Versions
- Kubernetes **1.35 or later** (the oldest upstream-supported minor on 2026-12-03; 1.37 is the latest). Linux nodes
  only; kubeadm, k3s and MicroK8s (kubelet directory: below).
- Sidecars, pinned by tag **and** digest (multi-arch index) in `daemonset-node.yaml`:

| Sidecar | Version | Digest |
|---|---|---|
| `registry.k8s.io/sig-storage/csi-provisioner` | v6.4.1 | `sha256:9e76a2c599ffd7a66f08feeb62ddec61e3545eaa442f8f8f6a495569c0b06829` |
| `registry.k8s.io/sig-storage/csi-node-driver-registrar` | v2.18.1 | `sha256:f847fb218cdf1d0f0fa79772ca6f46e11d25635eb49c06efb5dccd00b5245ef5` |
| `registry.k8s.io/sig-storage/livenessprobe` | v2.20.1 | `sha256:d06ac4f9242654f278d9c8a4e343b0516542bfc614218d469959c6428765e97f` |
| `registry.k8s.io/sig-storage/csi-resizer` (`deployment-resizer.yaml`) | v2.3.1 | `sha256:d5b040c2f6ffb25127169feeb845aaf1fa3279e510d71fbebe386b5becc625cc` |

To bump one: `docker buildx imagetools inspect registry.k8s.io/sig-storage/<image>:<tag>` gives the index digest;
check the flags used here still exist (`docker run --rm <image>@<digest> --help`), re-diff the RBAC against the
release's `deploy/kubernetes/rbac.yaml`, and update `docs/reference/requirements.md`.

## The driver image
`daemonset-node.yaml` and `deployment-resizer.yaml` name `ghcr.io/odickins/hypervolume-csi:0.1.1`; change it in one
place, `kustomization.yaml`:

```yaml
images:
  - name: ghcr.io/odickins/hypervolume-csi
    newName: registry.example.com/storage/hypervolume-csi   # your registry
    newTag: 0.1.1                                           # or dev, or a digest with `digest: sha256:…`
```

Build it with `./build-csi.ps1 [-Registry <registry/namespace>] [-Push]` (requirements: Docker with buildx). Releases
publish the image to GHCR (`docs/reference/releasing.md`), and each GitHub release attaches `hypervolume-csi-<version>.yaml`, this
same set of objects rendered from the chart with the image pinned by digest (`kubectl apply -f` it). For a build of
your own, push to a registry your nodes can pull from, or import
the image on every node (`docker save ghcr.io/odickins/hypervolume-csi:0.1.1 | ssh <node> sudo ctr -n k8s.io images import -`;
on k3s `sudo k3s ctr images import -`).

## Container settings worth knowing
- The driver's options are spelled out in `args` with the driver's defaults (`--log-level`, `--agent-*`,
  `--disk-identity`, `--max-volumes-headroom`, `--shutdown-timeout`), as the chart renders them (CLAUDE.md "CSI driver",
  Options).
- The **driver** runs as root and privileged, with `hostPID: true` (host mount table through `findmnt --task 1`),
  kubelet's directory with `mountPropagation: Bidirectional`, the host's `/dev` and `/sys`, and the `hypervolume-auth`
  Secret as a directory at `/etc/hypervolume/auth` (`defaultMode: 0400`, no `subPath`: a Secret update reaches the
  file, and the driver re-reads it per request, so a key rotation needs no restart). The key is in no other container.
- **Sidecars** run as their images' default user (root, needed to use the root-owned driver socket and kubelet's
  registration directory), with no capabilities, no privilege escalation and a read-only root filesystem.
- Ports (pod network, not the host's): livenessprobe `9808` (`/healthz`, the driver container's liveness probe),
  node-driver-registrar `9809` (`/healthz`, its own liveness probe), external-provisioner `9810` (`/metrics`), the
  driver's own `9811` (`--http-port`: `/readyz`, the driver container's readiness probe, and `/metrics`, Prometheus
  text format; names in the runbook's "Metrics"). In the resizer pod: driver `9811`, external-resizer `9812`
  (`/metrics`, `/healthz/leader-election`, its liveness probe).
- **Readiness** of the node pod = the driver's `/readyz`: the agent answers a handshake (inventory ready, a storage ID),
  the startup self-check passed, kubelet hasn't sent a path outside `--kubelet-dir`, and the node's storage ID hasn't
  changed since the driver started. A not-ready node
  pod is never restarted (liveness is process health only), but a DaemonSet rollout waits on it. Read the reasons
  with `kubectl get --raw /api/v1/namespaces/hypervolume-system/pods/<pod>:9811/proxy/readyz` (or the driver's log).
- **Node events**: the driver emits Warning events on its own Node (namespace `default`; reasons `OrphanedVolume`,
  `StorageIdChanged`, `CheckpointWarning`, `AgentWarning`, `SelfCheckFailed`, `KubeletDirMismatch`, `NoFreeScsiSlots`), at most one per
  condition per 30 minutes: `kubectl get events -n default --field-selector involvedObject.kind=Node,source=csi.hypervolume.io`.
  A refused expansion (pool quota, per-volume cap, volume count, CSV space, suspended pool) is an `ExpansionRefused`
  Warning on the PVC instead (`kubectl describe pvc`).
- Resources (requests / memory limit): driver 20m, 96Mi / 512Mi (mkfs runs in its cgroup); provisioner 10m, 32Mi /
  256Mi (it caches PVs and PVCs: raise it on large clusters); registrar and livenessprobe 10m, 16Mi / 64Mi. No CPU
  limits.
- The **resizer** Deployment: one replica, `--leader-election`, `--timeout=120s`, `--handle-volume-inuse-error=false`
  (no controller expansion that could fail "in use"), both containers as user 65532 with a read-only root filesystem,
  no capabilities and `RuntimeDefault` seccomp; the socket is an `emptyDir`. external-resizer chooses **trivial mode**
  (it only raises the PV's capacity); the node plugin grows the VHDX and the filesystem in NodeExpandVolume. Checked
  without a cluster by `test/resizer/run-resizer-startup.sh` (CI `linux` job). Resources: driver 10m, 48Mi / 128Mi;
  resizer 10m, 32Mi / 256Mi.
- `priorityClassName: system-node-critical`, tolerations `operator: Exists` (runs on every Linux node, tainted or not),
  `RollingUpdate` with `maxUnavailable: 1`, `terminationGracePeriodSeconds: 120`.
- vsock works from the pod network namespace (vsock isn't network-namespaced on current kernels; verified on k3s
  without `hostNetwork`). If the driver still logs `Can't connect to the agent` on a node where `socat - VSOCK-CONNECT:2:54810`
  works from the host, add `hostNetwork: true` and `dnsPolicy: ClusterFirstWithHostNet` to the pod spec (and pick
  ports free on the host).

## Other kubelet root directories
kubeadm uses `/var/lib/kubelet`. So does k3s: its kubelet runs with the upstream default root directory unless k3s
is rootless (`~/.rancher/k3s/agent/kubelet`, not supported by this driver) or started with
`--kubelet-arg=root-dir=<dir>`. Check on a node with `ps -o args= -C kubelet,k3s | tr ' ' '\n' | grep root-dir`
(no output = the default) or `ls /var/lib/kubelet/pods`. MicroK8s (the snap) uses
`/var/snap/microk8s/common/var/lib/kubelet` (`grep root-dir /var/snap/microk8s/current/args/kubelet`; no line = that
default): use the Helm chart with `values.microk8s.yaml`, or move every path below as for any other directory.

If kubelet uses another directory, every host path that contains `/var/lib/kubelet` must change together: the
driver's `--kubelet-dir`, the `kubelet-dir`, `plugin-dir` and `registration-dir` volumes, and the registrar's
`--kubelet-registration-path`. The driver's startup self-check logs an Error if `--kubelet-dir` isn't kubelet's
(no `pods/` and `plugins/`, or the mount isn't shared), and NodeStage and NodePublish refuse (`FailedPrecondition`,
nothing attached, `KubeletDirMismatch` Node event) any path kubelet sends outside `--kubelet-dir`, which also catches
a symlinked `/var/lib/kubelet` the self-check can't (MicroK8s creates one). A kustomize overlay, e.g. `overlays/custom-kubelet/kustomization.yaml`:

```yaml
apiVersion: kustomize.config.k8s.io/v1beta1
kind: Kustomization
resources:
  - ../../deploy/kubernetes          # adjust to where this overlay lives
patches:
  - target:
      kind: DaemonSet
      name: hypervolume-csi-node
    patch: |-
      - op: replace
        path: /spec/template/spec/containers/0/args/3
        value: --kubelet-dir=/data/kubelet
      - op: replace
        path: /spec/template/spec/containers/0/volumeMounts/0/mountPath
        value: /data/kubelet
      - op: replace
        path: /spec/template/spec/containers/2/args/1
        value: --kubelet-registration-path=/data/kubelet/plugins/csi.hypervolume.io/csi.sock
      - op: replace
        path: /spec/template/spec/volumes/0/hostPath/path
        value: /data/kubelet
      - op: replace
        path: /spec/template/spec/volumes/1/hostPath/path
        value: /data/kubelet/plugins/csi.hypervolume.io
      - op: replace
        path: /spec/template/spec/volumes/2/hostPath/path
        value: /data/kubelet/plugins_registry
```

(Container 0 is the driver, 2 the registrar; volumes 0–2 are `kubelet-dir`, `plugin-dir`, `registration-dir`.) With
the Helm chart this is `--set kubeletDir=/data/kubelet` (plus `pluginDir`/`registrationDir` if those move separately;
k3s preset `values.k3s.yaml`, MicroK8s preset `values.microk8s.yaml`).
