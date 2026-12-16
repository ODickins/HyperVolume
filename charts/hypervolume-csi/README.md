# hypervolume-csi Helm chart

The HyperVolume CSI driver for Kubernetes on Hyper-V: the node plugin DaemonSet (driver + external-provisioner in
`--node-deployment` mode + node-driver-registrar + livenessprobe), the resizer Deployment (key-less driver +
external-resizer in trivial mode), the `CSIDriver`, RBAC and StorageClasses. Design: [`docs/reference/csi-design.md`](../../docs/reference/csi-design.md);
operations: [`docs/reference/runbook.md`](../../docs/reference/runbook.md).

- Chart `version` and `appVersion` = the product `Version` in `Directory.Build.props` (CI checks it).
- Kubernetes **≥ 1.35**, Linux nodes that are Hyper-V VMs, kubeadm, k3s or MicroK8s. One release per cluster (cluster-scoped
  objects with fixed names), installed into `hypervolume-system`.
- The chart is the **source of truth** for the deployment; [`deploy/kubernetes`](../../deploy/kubernetes) is the same
  thing as plain YAML for `kubectl apply -k`, and CI fails when the two differ (`test/chart/check-equivalence.sh`).

## Install

Prerequisites (runbook §1): the agent installed on every Hyper-V host, the node VMs with checkpoints disabled, and the
pool key from `auth show-key`.

**1. The driver image.** A release publishes it with this chart (`ghcr.io/odickins/hypervolume-csi:<version>`, the
chart's default; linux/amd64 only; `docs/reference/releasing.md`): installing a released chart from GHCR (step 3), skip this
step. For a build of your own (Windows PowerShell 7 with Docker Desktop in Linux-containers mode, or pwsh on Linux),
push to a registry your nodes can pull from:

```powershell
docker login registry.example.com
./build-csi.ps1 -Registry registry.example.com/storage -Push     # tags registry.example.com/storage/hypervolume-csi:0.1.0 and :dev
```

(Or build without `-Push` and import the image on every node: `docker save … | ssh <node> sudo ctr -n k8s.io images import -`,
on k3s `sudo k3s ctr images import -`; deploy README, "The driver image".)

**2. The namespace and the pool key Secret** (bash; the key goes in at a hidden prompt and through a file that is
deleted afterwards, never onto a command line):

```bash
kubectl create namespace hypervolume-system
kubectl label namespace hypervolume-system pod-security.kubernetes.io/enforce=privileged \
  pod-security.kubernetes.io/audit=privileged pod-security.kubernetes.io/warn=privileged
umask 077
read -rs -p 'authKey: ' key && printf '%s' "$key" > ./authKey && unset key && echo
kubectl create secret generic hypervolume-auth -n hypervolume-system --from-file=authKey=./authKey
rm -f ./authKey
```

PowerShell instead of bash: `kubectl create namespace` and `kubectl label` as above, then

```powershell
$k = Read-Host -AsSecureString 'authKey'
Set-Content -NoNewline -Path .\authKey -Value ([Net.NetworkCredential]::new('', $k).Password); Remove-Variable k
icacls .\authKey /inheritance:r /grant:r "${env:USERNAME}:R" | Out-Null
kubectl create secret generic hypervolume-auth -n hypervolume-system --from-file=authKey=./authKey
Remove-Item .\authKey
```

**3. Install the chart.** A released chart, from GHCR (its image is the release's; verify signatures with cosign,
`docs/reference/releasing.md`):

```bash
helm install hypervolume-csi oci://ghcr.io/odickins/charts/hypervolume-csi --version <version> -n hypervolume-system --create-namespace
# k3s with a kubelet root other than /var/lib/kubelet: add --set kubeletDir=<dir> (values.k3s.yaml explains)
# MicroK8s: add --set kubeletDir=/var/snap/microk8s/common/var/lib/kubelet (values.microk8s.yaml explains)
```

Or from a checkout of the repository (with your own image; the same command in bash and PowerShell):

```bash
# kubeadm
helm install hypervolume-csi charts/hypervolume-csi -n hypervolume-system --create-namespace --set image.registry=registry.example.com/storage

# k3s
helm install hypervolume-csi charts/hypervolume-csi -n hypervolume-system --create-namespace --set image.registry=registry.example.com/storage -f charts/hypervolume-csi/values.k3s.yaml

# MicroK8s (its own helm and kubectl: microk8s helm ..., microk8s kubectl ...)
microk8s helm install hypervolume-csi charts/hypervolume-csi -n hypervolume-system --create-namespace --set image.registry=registry.example.com/storage -f charts/hypervolume-csi/values.microk8s.yaml
```

`--create-namespace` does nothing when step 2 already made the namespace. `NOTES.txt` prints the Secret steps again
(and warns if the Secret is missing) plus the checks below.

**4. Verify** (runbook §1 step 4):

```bash
kubectl -n hypervolume-system rollout status ds/hypervolume-csi-node --timeout=5m
kubectl -n hypervolume-system rollout status deploy/hypervolume-csi-resizer --timeout=2m
kubectl get csinode -o custom-columns='NODE:.metadata.name,DRIVERS:.spec.drivers[*].name,NODEID:.spec.drivers[*].nodeID,KEYS:.spec.drivers[*].topologyKeys'
kubectl get --raw "/api/v1/namespaces/hypervolume-system/pods/<node pod>:9811/proxy/readyz"
```

## Upgrade

```bash
helm upgrade hypervolume-csi charts/hypervolume-csi -n hypervolume-system -f my-values.yaml   # k3s / MicroK8s: add -f charts/hypervolume-csi/values.k3s.yaml / values.microk8s.yaml first
```

Keep your overrides (at least `image.registry`) in a values file rather than using `--reuse-values`, which ignores
values a newer chart adds. A new chart version brings its own `appVersion`, i.e. the driver image tag: build and
push that image first.

The node DaemonSet rolls one node at a time (`maxUnavailable: 1`), each pod waiting for the new one's `/readyz`;
staged volumes stay mounted on the host while a node pod restarts (stage/unstage calls wait). The selectors are fixed,
so an upgrade never has to recreate the DaemonSet or Deployment. Bumping a sidecar: change its `tag` **and**
`digest` together (deploy README, "Versions").

## Uninstall

1. Delete every workload and PVC that uses a `hypervolume-*` StorageClass and wait until their PVs are gone
   (`kubectl get pv | grep csi.hypervolume.io` empty): deletes need the node plugin running.
2. `helm uninstall hypervolume-csi -n hypervolume-system`.

Left behind on purpose:
- the `CSIDriver csi.hypervolume.io` (`helm.sh/resource-policy: keep`: kubelet needs it to unmount any volume still
  mounted). Delete it with `kubectl delete csidriver csi.hypervolume.io` once no PV of the driver remains. A later
  `helm install` with the same release name and namespace adopts it again;
- the `hypervolume-auth` Secret and the namespace (never part of the release unless `namespace.create`, and then also
  kept): `kubectl delete namespace hypervolume-system`;
- volumes that were `Retain`ed or not deleted: VHDX files in the pool folder on the CSV (runbook §9);
- on the hosts, the pool key: `auth rotate-key --confirm --grace-minutes 0` if the cluster is gone for good.

## Values

Every value, with its default. `values.yaml` has the same descriptions; `values.schema.json` checks types, enums and
ranges, and the templates refuse combinations the schema can't express (clashing ports, a shutdown timeout not below
the grace period, more than one resizer replica without leader election, two default StorageClasses, any key value
under `auth`).

### Host paths
| Value | Default | |
|---|---|---|
| `kubeletDir` | `/var/lib/kubelet` | kubelet's `--root-dir`. Feeds the driver's `--kubelet-dir`, the `kubelet-dir` hostPath (mounted at the same path, `Bidirectional`), and the defaults of the two below. kubeadm and k3s use the default (`values.k3s.yaml`); MicroK8s uses `/var/snap/microk8s/common/var/lib/kubelet` (`values.microk8s.yaml`). |
| `pluginDir` | `""` = `<kubeletDir>/plugins/csi.hypervolume.io` | The driver's directory: socket `csi.sock` (mounted at `/csi` in every container), `locks/`. The registrar's `--kubelet-registration-path` is `<pluginDir>/csi.sock`. When set, the driver also gets `--plugin-dir`, and a path outside `kubeletDir` is mounted into the driver at its host path. |
| `registrationDir` | `""` = `<kubeletDir>/plugins_registry` | kubelet's plugin registration directory (the registrar's `/registration`). |

### Images and namespace
| Value | Default | |
|---|---|---|
| `image.registry` / `.repository` | `ghcr.io/odickins` / `hypervolume-csi` | The driver image (both pods): `<registry>/<repository>:<tag>[@<digest>]`. |
| `image.tag` | `""` = `appVersion` | `./build-csi.ps1` tags `<Version>` and `dev`. |
| `image.digest` | `""` | Optional `sha256:…`, appended after the tag. |
| `image.pullPolicy` | `IfNotPresent` | |
| `node.provisioner.image` | `registry.k8s.io` `sig-storage/csi-provisioner` `v6.4.1` `sha256:9e76a2c5…` | Every sidecar image has `registry`, `repository`, `tag`, `digest`, `pullPolicy`; defaults are the pinned versions in `docs/reference/requirements.md`. |
| `node.registrar.image` | `…/csi-node-driver-registrar` `v2.18.1` `sha256:f847fb21…` | |
| `node.livenessProbe.image` | `…/livenessprobe` `v2.20.1` `sha256:d06ac4f9…` | |
| `resizer.externalResizer.image` | `…/csi-resizer` `v2.3.1` `sha256:d5b040c2…` | |
| `imagePullSecrets` | `[]` | `[{name: …}]`, for both pods. |
| `namespace.create` | `false` | Create the release namespace (PSA `privileged` labels, `helm.sh/resource-policy: keep`). Off by default because the Secret must exist first; don't combine with `--create-namespace` or an existing namespace. |

### Key and CSIDriver
| Value | Default | |
|---|---|---|
| `auth.existingSecret` | `hypervolume-auth` | The Secret with the pool key, created by you (install step 2). Mounted as a directory (`defaultMode: 0400`) in the driver container only. |
| `auth.secretKey` | `authKey` | The key in that Secret; the driver reads `/etc/hypervolume/auth/<secretKey>`. |
| — | | **There is no value for the key itself.** `auth.key`, `auth.authKey` or anything else under `auth` fails the render with an explanation. |
| `csiDriver.storageCapacity` | `true` | Capacity tracking (opt-out): the CSIDriver's `storageCapacity`, the provisioner's `--enable-capacity --capacity-ownerref-level=0` and the `hypervolume-csi-node-capacity` Role, all together. Each node publishes a `CSIStorageCapacity` per StorageClass, so the scheduler won't place a pod whose new volume can't be created (no CSV space beyond the reserve, or bigger than the pool's quota left). The CSIDriver always has `helm.sh/resource-policy: keep`. |

### Driver options (rendered as explicit arguments)
| Value | Default | Driver option |
|---|---|---|
| `driver.logLevel` | `Information` | `--log-level` (both modes): Trace, Debug, Information, Warning, Error, Critical |
| `driver.httpPort` | `9811` | `--http-port` (both modes): `/readyz`, `/metrics`; the readiness probes use it |
| `driver.agent.port` | `54810` | `--agent-port` (vsock; the agent's listener port) |
| `driver.agent.connections` | `2` | `--agent-connections`, 1–3 |
| `driver.agent.timeoutSeconds` | `30` | `--agent-timeout`, 1–115 |
| `driver.agent.volumeTimeoutSeconds` | `90` | `--agent-volume-timeout`, 1–115 |
| `driver.diskIdentity` | `strict` | `--disk-identity`: `off`, `warn`, `strict` |
| `driver.maxVolumesHeadroom` | `1` | `--max-volumes-headroom`, 0–64 |
| `driver.shutdownTimeoutSeconds` | `110` | `--shutdown-timeout`; must be below `node.terminationGracePeriodSeconds` |

### Node DaemonSet
| Value | Default | |
|---|---|---|
| `node.hostNetwork` | `false` | Escape hatch if vsock doesn't work from the pod network (deploy README). Adds `dnsPolicy: ClusterFirstWithHostNet`; the ports become host ports. |
| `node.terminationGracePeriodSeconds` | `120` | |
| `node.priorityClassName` | `system-node-critical` | |
| `node.maxUnavailable` | `1` | rolling update |
| `node.nodeSelector` | `kubernetes.io/os: linux` | |
| `node.affinity` | `{}` | |
| `node.tolerations` | `[{operator: Exists}]` | every node, tainted or not |
| `node.podAnnotations`, `node.podLabels` | `{}` | extra; the chart's own pod labels can't be overridden |
| `node.driver.resources` | requests 20m / 96Mi, limit 512Mi | mkfs runs in this cgroup |
| `node.driver.readinessProbe` | period 10, timeout 3, failures 3 | timing of `GET /readyz` on `driver.httpPort` |
| `node.driver.livenessProbe` | delay 10, period 10, timeout 3, failures 5 | timing of `GET /healthz` on the livenessprobe sidecar |
| `node.provisioner.timeout` | `120s` | `--timeout` (≥ 70 s, design §2) |
| `node.provisioner.port` | `9810` | `--http-endpoint` (`/metrics`) |
| `node.provisioner.resources` | 10m / 32Mi, limit 256Mi | |
| `node.registrar.port` | `9809` | `--http-endpoint` (`/healthz`) |
| `node.registrar.livenessProbe` | delay 5, period 10, timeout 3, failures 5 | |
| `node.registrar.resources` | 10m / 16Mi, limit 64Mi | |
| `node.livenessProbe.port` | `9808` | `--http-endpoint` (the driver's liveness) |
| `node.livenessProbe.resources` | 10m / 16Mi, limit 64Mi | |

### Resizer Deployment
| Value | Default | |
|---|---|---|
| `resizer.enabled` | `true` | without it PVC expansion stays pending |
| `resizer.replicas` | `1` | > 1 needs leader election |
| `resizer.priorityClassName` | `""` | |
| `resizer.nodeSelector` / `.affinity` / `.tolerations` | `kubernetes.io/os: linux` / `{}` / `[]` | |
| `resizer.podAnnotations`, `resizer.podLabels` | `{}` | |
| `resizer.driver.resources` | 10m / 48Mi, limit 128Mi | |
| `resizer.driver.readinessProbe` / `.livenessProbe` | period 10, timeout 3 / delay 10, period 20, timeout 3, failures 3 | both `GET /readyz` |
| `resizer.externalResizer.leaderElection` | `true` | `--leader-election`; the lease Role is rendered only with it, and so is the `/healthz/leader-election` liveness probe |
| `resizer.externalResizer.handleVolumeInuseError` | `false` | `--handle-volume-inuse-error` |
| `resizer.externalResizer.timeout` | `120s` | `--timeout` |
| `resizer.externalResizer.port` | `9812` | `--http-endpoint` |
| `resizer.externalResizer.livenessProbe` | delay 10, period 20, timeout 10, failures 3 | |
| `resizer.externalResizer.resources` | 10m / 32Mi, limit 256Mi | |

### StorageClasses
`storageClasses.xfs` and `storageClasses.ext4`, both enabled by default (a PVC picks one by `storageClassName`; make at most one the cluster default with `isDefault`), each with:

| Value | Default | |
|---|---|---|
| `enabled` | `true` | |
| `name` | `hypervolume-xfs` / `hypervolume-ext4` | |
| `isDefault` | `false` | `storageclass.kubernetes.io/is-default-class: "true"` (at most one) |
| `reclaimPolicy` | `Delete` | or `Retain` |
| `allowVolumeExpansion` | `true` | online growth (needs the resizer) |
| `mountOptions` | `[]` | one option per entry, from the driver's allow-list: `noatime`, `nodiratime`, `relatime`, `lazytime`, `discard`, `nodiscard`, `nosuid`, `nodev`, `noexec`; xfs `logbsize=` (16k–256k), `logbufs=` (2–8), `allocsize=` (power of two, 4 KiB–1 GiB); ext4 `commit=` (1–300), `data=ordered\|writeback\|journal`, `errors=remount-ro\|panic`. The schema checks the names, the driver the values and conflicts (NodeStage fails with `InvalidArgument`). |

Not configurable, on purpose: `volumeBindingMode` (always `WaitForFirstConsumer`: distributed provisioning never
provisions an `Immediate` claim) and `parameters` (only `csi.storage.k8s.io/fstype`; the driver refuses any other).

### Metrics
| Value | Default | |
|---|---|---|
| `metrics.podMonitor.enabled` | `false` | A Prometheus Operator `PodMonitor` for the driver's `/metrics` (port `http`, both pods). Rendered only when the cluster serves `monitoring.coreos.com/v1/PodMonitor` (with `helm template`, pass `--api-versions monitoring.coreos.com/v1/PodMonitor`); NOTES warns otherwise. |
| `metrics.podMonitor.sidecars` | `true` | also external-provisioner's and external-resizer's `/metrics` |
| `metrics.podMonitor.interval` / `.scrapeTimeout` | `30s` / `10s` | |
| `metrics.podMonitor.labels` | `{}` | e.g. the label your Prometheus selects by |
| `metrics.prometheusRule.enabled` | `false` | A `PrometheusRule` with runbook §8's alerts: `HyperVolumeCsiNotReady`, `…StorageIdChanged`, `…OrphanVolumes`, `…HandshakeWarnings`, `…NoFreeScsiSlots`, `…AgentErrors`. Same API check (`monitoring.coreos.com/v1/PrometheusRule`). |
| `metrics.prometheusRule.labels` | `{}` | |
| `metrics.prometheusRule.notReadyFor` | `10m` | |
| `metrics.prometheusRule.agentErrorRate` / `.agentErrorsFor` | `0.1` / `15m` | non-`ok` agent requests per second per pod, over 10 minutes |
| `metrics.prometheusRule.severity` | `warning` | StorageIdChanged and NoFreeScsiSlots are always `critical` |

### Not configurable, on purpose
- Object names (`hypervolume-csi-node`, `hypervolume-csi-resizer`, …), selectors and the driver name
  `csi.hypervolume.io`: runbooks and the `CSIDriver` refer to them; one release per cluster.
- The security settings: the node driver root + privileged with `hostPID` and the Secret only in its container; the
  sidecars without capabilities and with a read-only root filesystem; the resizer non-root (65532), `RuntimeDefault`
  seccomp. The RBAC (diffed against the sidecars' upstream `rbac.yaml` in CI).
- The provisioner's mode flags (`--node-deployment`, `--strict-topology`, `--immediate-topology=false`, …), the
  CSIDriver's `attachRequired`/`podInfoOnMount`/`fsGroupPolicy`, the socket path inside the pods (`/csi/csi.sock`)
  and the key file directory (`/etc/hypervolume/auth`).

## Development
- `test/chart/check-chart.sh [<out dir>]` runs every static check CI runs (version, `helm lint --strict` for the
  default, k3s, MicroK8s and `ci/all-on-values.yaml` values, `helm template` + `kubeconform -strict` for 1.35.0 and 1.37.0, the
  render guards, the equivalence check, the RBAC diff); `test/resizer/run-resizer-startup.sh --chart <out dir>/kubeadm.yaml`
  starts the pinned external-resizer with the chart's resizer arguments.
- A change to the deployment goes into the chart first, then into `deploy/kubernetes`; `test/chart/check-equivalence.sh`
  says what differs.
