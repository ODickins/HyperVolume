# HyperVolume CSI driver — design (plan v4)

Status: `src/HyperVolume.Csi` is an empty .NET Worker template (references Protocol + Transport). The host-side Agent, wire protocol, leases, checkpoints, SCSI slot rules, attach response contract and guest disk lookup are specified in the repo's `CLAUDE.md`. v1–v3 of this plan were reviewed; v4 incorporates all three reviews and the owner's decisions. Agent connection rules referenced here are those on branch `auth-review-fixes` after the auth rewrite and the R5 fixes (re-check §10 against the final code in M0).

**Changes since v3:** §7 rewritten around agent evidence only (V3-001..004); cross-process per-volume lock for rollouts (V3-005); resizer mode answers NodeGetCapabilities (V3-006); §10 corrected to the real agent rules, 20 s keep-alive from reply receipt, readiness loop owns the handshake cache (V3-007..009); `expectedStorageId` on mutating agent requests; NodeGetInfo/registration, malformed IDs on teardown, `getVolume` shape, `hostPID`, events, RBAC/flags (V3-010..016); multipath/LVM note and agent-ordering tests (V3-017/018). The agent-side V3-001 fix (attach ordering, three-way stat, `leaseConflict`, delete bug) is being done now, ahead of M0.

## 1. Decisions (fixed)
| Topic | Decision |
|---|---|
| Architecture | **Distributed provisioning:** `external-provisioner --node-deployment` in the node DaemonSet; no agent-talking controller Deployment. Expansion node-side (agent `resizeVolume` in `NodeExpandVolume`); a key-less resizer Deployment runs `external-resizer` in trivial mode against the same image in `--mode resizer`. |
| Filesystems | **xfs (default)**, ext4 since M2 (Stage 10: `FileSystems.Enabled`); from `VolumeCapability.mount.fs_type`. |
| Volume modes | Filesystem only in v1. |
| Access modes | `SINGLE_NODE_WRITER`, `SINGLE_NODE_SINGLE_WRITER` + `SINGLE_NODE_MULTI_WRITER` (true RWOP), `SINGLE_NODE_READER_ONLY`; all `MULTI_NODE_*` refused by `csi.hypervolume.io`. ReadWriteMany is the separate OCFS2 driver's (§18). |
| ReadWriteMany (plan 07) | **A separate driver, `ocfs2.hypervolume.io`** (owner 2026-12-05; §18): OCFS2 on Hyper-V VHD Sets, run by the labelled node VMs themselves, its own project (`src/HyperVolume.Csi.Ocfs2`), image, CSIDriver, DaemonSet, resizer, RBAC and StorageClass `hypervolume-ocfs2`, all behind the chart's `ocfs2.enabled` (default off). `csi.hypervolume.io` (code, image, chart objects, `deploy/kubernetes`) is unchanged whether it is on or off (CI diffs the render). Raw-block RWX dropped. |
| Volume ID | `<storageId>/<name>` (§6). |
| Node ID | Hyper-V VM ID (`callerVmId`). The provisioner's ownership matching uses the Kubernetes node name (`NODE_NAME`); the two are independent. |
| Packaging | Helm chart, every host path overridable (`kubeletDir` default `/var/lib/kubelet`, `pluginDir`, `registrationDir`), images overridable. |
| Images | GHCR `ghcr.io/odickins/hypervolume-csi`, GitHub Actions, amd64. |
| Target distros | kubeadm and k3s. Minimum Kubernetes = oldest upstream-supported minor at M1 time, pinned in M0. |
| Stuck volumes on a running VM | **No mutating agent command.** Read-only agent `volume show` (§9) + runbook: power off the lease-owner VM, or detach by hand on its host, or wait ≤ lease TTL. |
| Quota / space exhausted | Final error (`OutOfRange`) + event; no reschedule. Capacity reporting makes it rare (§5). |
| Capacity tracking | M1: off (`storageCapacity: false`). M3: on, owner-ref **level 0** (pod-owned). |
| Storage ID change on a node | **No automatic taint.** Event + metric + `/readyz` failing + `VolumeCondition`; admin cordons/relabels per runbook (§12). |
| CSI↔agent versions | Pre-release: free protocol changes; each CSI image documents its minimum agent version and logs `agentVersion`. From the first tag: refuse a different `protocolVersion`. |
| Checkpoints / VM-level backups of node VMs | Unsupported; detected and surfaced. |
| ListVolumes | Not in v1. |
| Interrupted mkfs | Manual recovery for v1 (event + runbook to wipe a never-used volume); no format marker. |
| Topology mismatch at CreateVolume | **`ResourceExhausted`** (decided 2026-12-03): the provisioner reschedules the pod, so a WFFC volume can be retried on a node that reaches the requested storage. Quota/space stays `OutOfRange` (final). |
| StorageClass `mountOptions` | **Allow-list** (decided 2026-12-03, `Rules/MountFlagRules.cs`): common `noatime`, `nodiratime`, `relatime`, `lazytime`, `discard`, `nodiscard`, `nosuid`, `nodev`, `noexec`; xfs `logbsize=`, `logbufs=`, `allocsize=` (values checked); ext4 `commit=`, `data=`, `errors=remount-ro\|panic`. Anything else → `InvalidArgument` at NodeStage; `nouuid` always refused. |
| Orphan check | **Report only** (decided 2026-12-03): log Warning + counter metric (M1), Node event (M2). Never an automatic unstage. |
| Disk identity check | **Yes** (decided 2026-12-03): the agent returns the VHDX's `virtualDiskId` on `volumeAttached` and `volumeInfo`; NodeStage compares it with what the guest device exposes before format or mount (§7). Policy `--disk-identity strict\|warn\|off`, default **`strict`** (verified on a real host 2026-12-03: VPD 0x83 T10 designator, mixed-endian); a positive mismatch refuses even in `warn`. |

## 2. Components
| Piece | Kind | Holds key | Contents |
|---|---|---|---|
| Node plugin | DaemonSet, `hypervolume-system` | **yes**, driver container only | driver (`--mode node`, privileged) + `external-provisioner` + `node-driver-registrar` + `livenessprobe` |
| Resizer | Deployment, 1 replica, leader election | no | driver (`--mode resizer`: Identity + `ControllerGetCapabilities` + `NodeGetCapabilities` only; never opens vsock; non-root, read-only rootfs) + `external-resizer` |
| `CSIDriver` | cluster | | `attachRequired: false`, `podInfoOnMount: false`, `fsGroupPolicy: File`, `storageCapacity` per milestone; `helm.sh/resource-policy: keep` |
| `StorageClass` (optional, per fs) | cluster | | `WaitForFirstConsumer`, `allowVolumeExpansion: true`, `csi.storage.k8s.io/fstype: xfs` |
| Secret `hypervolume-auth` | `hypervolume-system` | | `authKey` from `auth show-key` |
| OCFS2 node plugin (plan 07, `ocfs2.enabled`) | DaemonSet `hypervolume-ocfs2-node`, nodes labelled `hypervolume.io/ocfs2=true` | **yes**, its driver container only | the OCFS2 binary (`--mode node`: CSI node plugin + o2cb manager; privileged, `hostNetwork`, `hostPID`) + `external-provisioner` + `node-driver-registrar` + `livenessprobe` (§18) |
| OCFS2 resizer | Deployment `hypervolume-ocfs2-resizer` | no | the OCFS2 binary `--mode resizer` + `external-resizer` (trivial mode) |
| OCFS2 `CSIDriver`, `StorageClass` | cluster | | `ocfs2.hypervolume.io`; `hypervolume-ocfs2` (`allowedTopologies` on `ocfs2.hypervolume.io/enabled`) |

- Namespace `hypervolume-system`, PSA `privileged`, no other workloads.
- **Node pod has one ServiceAccount, so every container in it has the union of the RBAC below** (stated in docs; no "per-sidecar" least privilege).
- DaemonSet: `nodeSelector: kubernetes.io/os: linux` + overridable selector/affinity; tolerations `operator: Exists`; `priorityClassName: system-node-critical`; `RollingUpdate maxUnavailable: 1`; `terminationGracePeriodSeconds: 120`.
- **Driver container volumes (node mode):**
  - `kubeletDir` hostPath, `mountPropagation: Bidirectional`
  - `pluginDir` hostPath (socket), `registrationDir` hostPath (registrar)
  - `/dev` hostPath (hot-attached `sdX` must be visible; a privileged container's own `/dev` is a start-time snapshot)
  - `/sys` hostPath
  - `<pluginDir>/locks` (on the `pluginDir` hostPath) for cross-process per-volume locks (§7)
- **`hostPID: true`** (decided): host-namespace mount checks use `findmnt --task 1` (reads `/proc/1/mountinfo`); paths compared after `realpath`. The driver isn't PID 1, so .NET reaps exec'd children.
- registrar and livenessprobe get `--csi-address` pointing at the driver socket.
- Document that multipathd (`find_multipaths`) and LVM auto-activation must ignore HyperVolume disks (a claimed disk shows holders, so NodeStage stays `Aborted`: safe but confusing).
- vsock from the pod network namespace: **verify on target kernels**; chart `hostNetwork` escape hatch, with configurable, non-colliding sidecar `--http-endpoint` ports.

### Sidecar flags
- external-provisioner: `--node-deployment`, `--node-deployment-immediate-binding=false`, `--strict-topology`, `--immediate-topology=false`, `--timeout=120s` (≥ 70 s; also bounds its startup NodeGetInfo), snapshot orphan sweep disabled if the pinned version has the flag (else include the upstream snapshot RBAC), `--extra-create-metadata`, `--http-endpoint`; env `NODE_NAME`, `NAMESPACE`, `POD_NAME` from the downward API. M3 adds `--enable-capacity`, `--capacity-ownerref-level=0`. **Not** `--node-deployment-pv-label-filter` (breaks segment-wide delete).
- external-resizer: `--leader-election`, `--timeout=120s`, `--http-endpoint`, `--handle-volume-inuse-error=false` (trivial mode has no ControllerExpandVolume to fail "in use", so no Pod informer; Stage 10, `deploy/kubernetes/deployment-resizer.yaml`).
- node-driver-registrar: `--kubelet-registration-path=<kubeletDir>/plugins/csi.hypervolume.io/csi.sock`.
- Sidecar images pinned by digest. Pinned in Stage 9 (2026-12-03; `docs/reference/requirements.md`): minimum Kubernetes **1.35**; external-provisioner v6.4.1, node-driver-registrar v2.18.1, livenessprobe v2.20.1, external-resizer v2.3.1. The provisioner v6.4.1 has `--snapshot-orphan-sweep-interval` (set to `0`), so no snapshot RBAC; in `--node-deployment` mode it uses static Node/CSINode objects and no leader election (no lease Role). Manifests: `deploy/kubernetes/`.
- The provisioner calls `NodeGetInfo` at startup and exits on error, and keeps its topology from startup. NodeGetInfo waits internally up to 60 s for agent readiness before failing, so a new node usually needs no CrashLoopBackOff; documented when it does.

## 3. Driver image and process
- `alpine:3.24` (by digest) + `xfsprogs`, `e2fsprogs`, util-linux's own tools (never BusyBox applets: a build-time check resolves every tool in the driver's search order). Native AOT .NET 11 for `linux-musl-x64`, symbols stripped to a separate `.dbg` (`src/HyperVolume.Csi/Dockerfile`; built by `build-csi.ps1`). Default user 65532; the node DaemonSet runs it as root, privileged. The pinned mkfs options below need xfsprogs ≥ 6.13 (the image has 7.0.1, e2fsprogs 1.47.4); the filesystems they make were compared feature for feature with bookworm's xfsprogs 6.1 / e2fsprogs 1.47.0 (identical).
- gRPC: Kestrel `ListenUnixSocket`, `HttpProtocols.Http2` explicit, socket takeover by bind-then-rename (Kestrel binds `<endpoint>.<random>` and renames it onto the endpoint once listening; a dead socket file is removed first, a live one replaced atomically with a Warning; needed because .NET deletes a socket file when its socket closes, so a terminating old pod would delete the new pod's socket; endpoint paths ≤ 98 bytes), CSI `csi.proto` v1.x via `Grpc.Tools`.
- SIGTERM: stop accepting, finish in-flight calls within the grace period; never unmount/detach on shutdown.
- mkfs option sets pinned per fs (no feature flags beyond the minimum kernel); `mkfs.xfs -K` (no discard pass). Minimum guest kernel documented. Pinned (`Devices/Formatter.cs`): xfs `-K -m crc=1,finobt=1,reflink=1,rmapbt=0,bigtime=1,inobtcount=1,metadir=0 -i sparse=1,nrext64=0,exchange=0 -n ftype=1,parent=0` (newer xfsprogs default `rmapbt`, `nrext64`, and since 7.0 `exchange` (kernel 6.10) and `parent` (6.12) on; `metadir` (6.13) pinned off ahead of its default); ext4 `-b 4096 -E nodiscard -O ^orphan_file,^metadata_csum_seed` (e2fsprogs 1.47.4 on Alpine turns `metadata_csum_seed` on). Minimum guest kernel 5.10. Mount options (`Devices/Mounter.cs`): xfs kernel defaults, ext4 `errors=remount-ro`; never `nouuid` (a duplicate filesystem UUID must fail the mount) and no `discard`.
- **Startup self-check (node mode):** `kubeletDir` mount is `shared` in `/proc/self/mountinfo` and contains kubelet's `pods/` and `plugins/`; `/dev` is the host's. ("the host's" = the mount at `/dev` is `devtmpfs`: a runtime's own `/dev` is a `tmpfs` snapshot that never shows a hot-added disk.) Failure → not ready + event (catches wrong `kubeletDir` overrides and missing propagation).
- Structured JSON logs; "never log a key" rule + source-scan test ported from the agent; CSI `secrets` maps never logged.

## 4. Capabilities (advertise only what's implemented)
M2 is implemented (Stage 10, `Services/Capabilities.cs`); M3 is not yet.

| | M1 | M2 | M3 |
|---|---|---|---|
| Plugin (node mode) | `CONTROLLER_SERVICE`, `VOLUME_ACCESSIBILITY_CONSTRAINTS` | + `VolumeExpansion.ONLINE` | |
| Plugin (resizer mode) | `CONTROLLER_SERVICE` (required, else external-resizer errors), `VolumeExpansion.ONLINE` | | |
| Controller (node mode) | `CREATE_DELETE_VOLUME`, `SINGLE_NODE_MULTI_WRITER` | | + `GET_CAPACITY` (with capacity tracking) |
| Controller (resizer mode) | empty list | | |
| Node (resizer mode) | `EXPAND_VOLUME` only (external-resizer chooses trivial mode by calling NodeGetCapabilities); no other Node RPCs | startup test against the pinned resizer image: `test/resizer/run-resizer-startup.sh` (CI) | |
| Node (node mode) | `STAGE_UNSTAGE_VOLUME`, `SINGLE_NODE_MULTI_WRITER` | + `EXPAND_VOLUME`, `GET_VOLUME_STATS`, `GET_VOLUME_HEALTH` | |

`VOLUME_CONDITION` (planned for M2) no longer exists: CSI v1.14 (the vendored spec) removed the alpha
`VolumeCondition` (the capability value and the `NodeGetVolumeStats` field are reserved) in favour of
`NodeGetVolumeHealth` + `GET_VOLUME_HEALTH` (alpha), which carries the same condition (§5). Kubelet calls it when its
alpha `CSIVolumeHealth` feature gate is on (verified on k3s v1.37.2, 2026-12-05: about once a minute per mounted volume, the
result in the pod's `status.volumeHealth`); with the gate off (the default) nothing calls it.

Never: controller `EXPAND_VOLUME`, `LIST_VOLUMES`, `PUBLISH_UNPUBLISH_VOLUME`.

**OCFS2 driver (`ocfs2.hypervolume.io`, plan 07; `HyperVolume.Csi.Ocfs2/Services/Ocfs2Services.cs`):** plugin (node mode)
`CONTROLLER_SERVICE`, `VOLUME_ACCESSIBILITY_CONSTRAINTS`, `VolumeExpansion.ONLINE`; plugin (resizer mode)
`CONTROLLER_SERVICE`, `VolumeExpansion.ONLINE`; controller (node mode) `CREATE_DELETE_VOLUME`, `SINGLE_NODE_MULTI_WRITER`,
(resizer mode) empty; node (node mode) `STAGE_UNSTAGE_VOLUME`, `EXPAND_VOLUME`, `GET_VOLUME_STATS`, `GET_VOLUME_HEALTH`,
`SINGLE_NODE_MULTI_WRITER`, (resizer mode) `EXPAND_VOLUME` only (`test/resizer/run-ocfs2-resizer-startup.sh`). Access modes
`MULTI_NODE_MULTI_WRITER`, `SINGLE_NODE_WRITER`, `SINGLE_NODE_MULTI_WRITER`; `SINGLE_NODE_SINGLE_WRITER` refused on purpose.

## 5. RPC behaviour
| CSI | Agent | Behaviour |
|---|---|---|
| GetPluginInfo | — | `csi.hypervolume.io`, product `Version` |
| Probe | — | process/gRPC health only |
| NodeGetInfo | `handshake` | waits ≤ 60 s for `inventoryReady`, non-null `storageId` and `maxManagedVolumes`; then node ID = VM ID, topology `csi.hypervolume.io/storage` = `storageId`, `max_volumes_per_node` = `maxManagedVolumes` − headroom (default 1). **Never send ≤ 0** (0 = unlimited): if the result is ≤ 0 and `managedAttachedCount == 0`, fail `Unavailable` + Node event ("no free SCSI slots; add a SCSI controller"); if disks are already attached, report `max(result, 1)` + event, so the plugin can still register and unstage them. |
| CreateVolume | `createVolume` | §6 naming. Accessibility requirement **absent (or with no segments) → create locally**; present → some segment of `requisite` ∪ `preferred` must have `csi.hypervolume.io/storage` = this node's storage ID, else **`ResourceExhausted`** (decided: the provisioner reschedules; a segment without that key never matches). Size: `required_bytes` (both 0 → 1 GiB; only `limit_bytes` set → min(1 GiB, limit)), raised to the fs minimum (xfs 300 MiB), rounded up to a whole MiB, then ≤ `limit_bytes` and ≤ 64 TiB, else `OutOfRange`. Returns `accessible_topology` = storage ID. Idempotent by name + size. Implemented (Stage 7, `Provisioning/VolumeProvisioner.cs`): before the agent, `InvalidArgument` for an empty name, missing capabilities, any `volume_content_source` (no snapshots/clones in v1), unsupported capabilities, mount flags off the allow-list (refused here rather than first at NodeStage), unknown StorageClass parameters (none of our own; `--extra-create-metadata`'s `csi.storage.k8s.io/pvc/name`, `pvc/namespace`, `pv/name` accepted and ignored) and `mutable_parameters`; storage ID from the readiness loop's cached handshake (not ready → `Unavailable`), sent as `expectedStorageId`. **`volume_context` is empty.** |
| DeleteVolume | `deleteVolume` | empty ID → `InvalidArgument`; malformed ID → **OK** (can't be ours). Sends `expectedStorageId` (§9): agent refuses a mismatch → `FailedPrecondition` (never OK); confirmed `deleted:false` → OK; `notReady` (agent couldn't tell whether the file exists) → `Unavailable`. Cheap: parse, then one agent call, no handshake. Every node of the segment may call it at once (`--node-deployment`): no CSI-side lock; the agent serialises per volume and the losers get `deleted:false` → OK (tested with two nodes against the fake agent). |
| ValidateVolumeCapabilities | `getVolume` (new, §9) | empty ID or no capabilities → `InvalidArgument`; malformed ID or `notFound` → `NotFound`; `storageIdMismatch` → `FailedPrecondition`; else `confirmed` (echoing the capabilities and parameters) when every capability, mount flag and parameter is supported, `volume_context` is empty and there are no `mutable_parameters`; otherwise OK without `confirmed`, with a `message` (CSI: unsupported isn't an error). |
| GetCapacity (M3) | `capacity` | `available_capacity` = `allocatableBytes`; `maximum_volume_size` = **0 when `allocatableBytes` = 0** (no CSV space beyond the reserve, or no quota left), else min(64 TiB, `quotaBytes − usedVirtualBytes` when a quota is set). The CSV's own figures stay on the host (the agent's disclosure rule): `capacity` carries only `pool`, `quotaBytes`, `usedVirtualBytes`, `allocatableBytes`. Only for the node's own segment. |
| NodeStageVolume | `attachVolume` | §7 |
| NodePublishVolume | — | bind mount staging → target (the SP creates the target dir); `readonly` or `SINGLE_NODE_READER_ONLY` → `ro` remount; staging not mounted → `FailedPrecondition`; already published compatibly → OK, incompatibly → `AlreadyExists`; `SINGLE_NODE_SINGLE_WRITER` (RWOP) already published at another target under `<kubeletDir>/pods` (the staging device's host-namespace mounts; peers of a propagated kubelet dir outside it don't count) → `FailedPrecondition` (CSI "exceeds capabilities"; `Rules/NodePublishRules`, found by csi-sanity); post-publish check that the target is a mountpoint in the **host** mount namespace, failing → unmount + `Internal` (decided: a propagation misconfiguration, not a race); idempotent. |
| NodeUnpublishVolume | — | ignores the volume ID (malformed is fine): unmount target if mounted, then delete the target dir (CSI: the SP deletes what it created at `target_path`; a non-empty dir is left with a Warning); OK if absent. |
| NodeUnstageVolume | `detachVolume` | §7 |
| NodeExpandVolume (M2) | `getVolume`, `resizeVolume` | ID + storage-ID check; agent resize (grow only; quota checked here — with the trivial resizer the PV is already raised, so a quota failure shows as a pod event with the PVC `FileSystemResizePending`, documented with recovery); SCSI rescan; wait for new size; `xfs_growfs <mountpoint>` / `resize2fs <dev>`; accepts `staging_target_path` or `volume_path`. Offline-expanded volumes grow at next stage. Implemented (Stage 10, `Staging/NodeExpander.cs`, `Rules/NodeExpandRules.cs`): `InvalidArgument` for an empty ID or `volume_path`, a relative staging path, a block capability, a negative size; then malformed ID or a `volume_path` that doesn't exist or isn't a mount point → `NotFound`; target = `required_bytes` (else `limit_bytes`) rounded up to a whole MiB, ≤ limit and 64 TiB, else `OutOfRange`; neither → grow the filesystem only. Under the operation table + flock (key: target + paths): `getVolume(expectedStorageId)` must show the volume attached to this VM directly (chain → `FailedPrecondition` `inCheckpointChain`; not here → `FailedPrecondition`; no placement → `Aborted`), its device (VMBus + LUN) must be the mount's (else `Aborted`); `resizeVolume(target, expectedStorageId)` only when the agent's size is below the target (quota/space → `OutOfRange` + what to do); capacity rescan (`device/rescan`, every 5 s) until sysfs shows the agent's size (30 s, else `Aborted`); grow through a read-write mount of the device, staging path preferred (a read-only publish is a read-only bind; only read-only mounts → `FailedPrecondition`). Errors per §11's NodeExpand column. Idempotent. |
| NodeGetVolumeStats (M2) | — | `statfs`. Implemented (Stage 10, `Staging/VolumeStatsProvider.cs`): empty ID/path → `InvalidArgument`; malformed ID, a missing path or one that isn't a mount point (host view) → `NotFound`; `statvfs` bytes and inodes; `EIO` (a shut-down filesystem) → `Internal`. No lock, no agent call. |
| NodeGetVolumeHealth (M2; CSI v1.14 alpha, replaces the removed `VolumeCondition`) | — | Health entries from device presence, ro-after-error, I/O errors, a storage-ID change and the **cached** handshake's checkpoint state (never a fresh agent call): `Inaccessible` `DeviceMissing` / `FilesystemIoError`; `Degraded` `FilesystemReadOnly` / `StorageIdChanged` / `InCheckpointChain` (`Rules/VolumeHealthRules.cs`). Device from the publish or staging path's mount, else from the cached handshake's placement; nothing known → no entries. Empty ID → `InvalidArgument`, malformed → `NotFound`. |

Malformed volume IDs on node RPCs: NodeStage, NodePublish, NodeExpand, NodeGetVolumeStats, NodeGetVolumeHealth → `NotFound`, checked **after** every `InvalidArgument` check (missing fields, capability, mount flags), so a request missing a required field is `InvalidArgument` whatever its ID (csi-sanity sends such requests with made-up IDs). **Teardown never fails on a malformed ID** (kubelet retries teardown errors for ever, leaving pods stuck Terminating): NodeUnpublish as above; NodeUnstage unmounts staging if mounted, then OK (the agent never accepted such a name, so nothing was attached).

## 6. Volume names and IDs
- Agent names `[a-z0-9.-]{1,128}`, validated never sanitised; CSI string limit 128 bytes; `<36-char storageId>/` leaves 91.
- Name = CO name if it's a valid agent name of ≤ 91 chars (default `pvc-<uid>`), else `v-<first 32 hex of sha256(CO name)>`. Deterministic, so CreateVolume retries map to the same name.
- ID = `<storageId>/<name>`, parsed strictly where it matters (malformed handling per §5). The storage-ID part is sent as `expectedStorageId` on every mutating agent request (§9), so the agent itself refuses a volume on a different root — atomically, with no reliance on a cached handshake. Mismatch → `FailedPrecondition` (CreateVolume, DeleteVolume, NodeExpand), **`Aborted` at NodeStage** (§7: never final once a disk may be attached).

## 7. Node stage / unstage safety
**Locks.** Each Stage/Unstage/Expand holds a **cross-process** per-volume lock: `flock` on `<pluginDir>/locks/<sha256(volumeId)>` (hostPath shared by the old and new pod during a DaemonSet rollout, which overlap for up to the grace period). Inside one process an operation table lets a retry of the same operation with the same arguments join the running one; a different operation on the same volume, or failure to get the flock within ~1 s, → `Aborted`. Joined operations run **detached from the gRPC call's cancellation**. On SIGTERM the process waits for detached operations too (within `terminationGracePeriodSeconds: 120`). A new pod always takes over the endpoint by bind-then-rename (§3), since kubelet must reach it; the flock provides the safety.

**Final-code rule (NodeStage), stated purely in agent evidence.** kubelet treats any final code as "not staged" and then never calls NodeUnstage; the driver can't know whether kubelet holds an uncertain state (driver restarts, kubelet reconstruction), so it always assumes it might:
- **Before `attachVolume` is sent:** final codes only for request validation that can't involve an attached disk (malformed ID, unsupported capability, missing fields).
- **`attachVolume` answers** (after the agent-side V3-001 fix, §9): `notFound` (confirmed by a three-way stat), `volumeInUse` (attach checks "attached to the caller" first; a conflict while attached to the caller is the distinct `leaseConflict`), and `noFreeSlot` are positive evidence → may be final. `noFreeSlot` maps to `ResourceExhausted`, which kubelet treats as non-final; that's harmless (Unstage succeeds when nothing is staged) and kept for the scheduler semantics.
- **Everything else** — any other agent code (`leaseConflict`, `vmHasCheckpoints`, `inCheckpointChain`, `unauthorized`, `poolRefused`, `notReady`, `hyperVError`, `controllerUnresolved`, storage-ID mismatch, …), timeouts, and any failure after a successful `attachVolume` (`alreadyAttached` true **or** false) — returns `Aborted`/`Unavailable`, **unless a `detachVolume` returned success within this same call**.
- Unit-tested as a table: (`attachVolume` not reached / returned success / returned each error code) × exit point.

**NodeStage steps** (implemented: `Staging/NodeStager.cs`; the operation key is the staging path, fs type, access mode and canonical mount flags; the device wait gets what is left of a 110 s budget, ≤ 60 s, ≥ 10 s):
1. Parse ID, capability check (final on failure — nothing involved yet).
2. **Fast OK path only:** if staging is mounted and its major:minor equals the device located from the cached handshake's VMBus + LUN → OK. Any other state of a mounted staging path falls through (never a final code from inventory data).
3. `attachVolume` with `expectedStorageId`. The reply carries the fresh placement (VMBus ID, LUN, `virtualSizeBytes`). If staging was mounted (step 2 fell through): its device now matches → OK; mismatch → `Aborted` + log.
4. Guest disk lookup (CLAUDE.md steps: VMBus ID + LUN, 30 s poll, one scan, keep waiting within budget).
5. Size check vs `virtualSizeBytes`; guest smaller and `alreadyAttached:true` → one `device/rescan`, re-check. Mismatch → `Aborted`; never detach on a size mismatch.
5b. **Disk identity check** (decided 2026-12-03; `Rules/DiskIdentityRules.cs`, `Devices/DiskIdentityProbe.cs`): the attach reply's `virtualDiskId` (the VHDX's `Msvm_VirtualHardDiskSettingData.VirtualDiskId`) is looked for in what the guest device exposes: VPD page 0x83 designators, page 0x80 serial, `wwid`, `/dev/disk/by-id` link names. Which of these Hyper-V fills, and how, is **unverified**, so every plausible encoding counts as a match (the GUID's bytes in RFC or Windows mixed-endian order, as bytes in a binary designator or hex digits in text). A **positive mismatch** (a GUID written as text that isn't ours, and isn't the controller's VMBus ID) refuses in every mode but `off`; nothing to compare (no identity found, or the agent sent none) refuses only with `--disk-identity strict`, and is a Warning with `warn`. Default `strict` since the real capture showed the encoding. Refusal → `Aborted`, never a detach (it may not be our disk).
6. **Busy check before format or mount:** `open(dev, O_RDONLY|O_EXCL)` must succeed (fails with `EBUSY` while any filesystem in any mount namespace has it mounted, or it has holders); `findmnt`/holders used for the diagnostic message only.
7. Format decision (below), then mount with pinned options.
- An identity refusal (5b) is `Aborted` without a detach, like a size mismatch.
- Failure in 4–7: best-effort detach only if the device was **located**, the busy check passed and nothing is mounted (a lookup failure → `Aborted`, never a detach), using the same teardown as unstage (flush, `device/delete`, `detachVolume`); detach success → a final code is allowed; otherwise `Aborted`/`Unavailable`. The detach is tried only where the failure is persistent: wrong filesystem or unknown data (→ `FailedPrecondition` after the detach), mkfs or mount failed (→ `Internal`). Read errors, a `blkid`/`wipefs` failure, a size mismatch, a busy device and shutdown return `Aborted` without a detach (`Rules/NodeStageRules.cs`).
- **Shutdown:** once SIGTERM has been received, don't start mkfs; return `Aborted` (a rollout must not kill mkfs mid-way and leave a never-used volume needing the manual runbook).

**Format only when all hold** (unit-tested against a fake exec layer):
The busy-check fd (`O_RDONLY|O_EXCL`) stays open through checks 1–4, so nothing can mount or claim the device in between; it is closed just before mkfs (`blkid -p` and `wipefs -n` open without `O_EXCL`, so they still work).
1. `BLKGETSIZE64` on that fd equals `virtualSizeBytes` (also guards `blkid`'s exit 2 for unopenable devices).
2. First and last 1 MiB, read through that fd with `O_DIRECT`, are zeros.
3. `blkid -p -o export` exits exactly 2.
4. `wipefs -n -J` exits 0 **and** its parsed JSON has `"signatures": []` (it exits 1 with empty output when it can't open the device: never read empty output as "blank").
Before checks 2–4: `blkid -p` exit 0 with `TYPE` = the requested type → mount it (no format); exit 0 with another `TYPE`, a partition table or anything else → refuse. Data in the edges, or `wipefs` signatures, with `blkid` exit 2 → refuse as unknown data (an interrupted mkfs). Never `-f`/`-F`. Existing filesystem of another type → nothing mounted, busy check passes → best-effort detach → `FailedPrecondition` on detach success, else `Aborted`. Any other `blkid` result → `Aborted`. An interrupted mkfs leaves a never-used volume refusing to format → message + runbook (manual `wipefs` after confirming it never held data).

**NodeUnstage** (implemented: `Staging/NodeUnstager.cs` drives `Rules/NodeUnstageRules.Next`):
1. Malformed ID → unmount staging if mounted, OK.
2. `getVolume` (fresh placement, §9). **Any non-positive result** (error, timeout, `notReady`, `storageIdMismatch`, …) → return the §11 error **before touching anything else**; never fall through to a detach.
3. Unmount staging if mounted.
4. If `getVolume` says the volume is attached to this VM **through a checkpoint chain** → return `inCheckpointChain` now, without touching the guest device (detach would refuse anyway; deleting the guest device on every retry is pointless).
5. If `getVolume` says the volume is attached to this VM directly:
   - Device identity always comes from `getVolume`'s VMBus ID + LUN via the locator; the staging mount's device (if any) is only a cross-check (a mismatch → `Aborted`), because unmounting can free an sd index for a concurrent hot-add.
   - Not locatable → one **targeted rescan** (`echo "0 0 <lun>" > /sys/class/scsi_host/hostN/scan`) and look again — this recovers a retry after an earlier attempt deleted the guest device and then failed to detach. Still not locatable → `Aborted` (never a blind detach).
   - Busy check (`O_EXCL`) fails → `Aborted` + log (orphaned pod bind mount after a kubelet restart, a mount in another namespace, holders).
   - Else `blockdev --flushbufs`, then re-check the `N:0:0:<lun>` device's major:minor and write `delete` through that sysfs path.
   If `getVolume` says not attached to this VM, or `notFound`, skip to step 6. Attached to this VM without a VMBus ID or LUN → `Aborted`.
   A failed unmount → `Internal`; a failed rescan, flush or `device/delete` → `Aborted`.
6. `detachVolume` (with `expectedStorageId`). `wasAttached:false` → OK. `inCheckpointChain` → error (disk stays attached, kubelet retries).

**Lock files:** files under `<pluginDir>/locks` are never deleted (deleting one while another process waits on it lets both believe they hold the lock).

**Forgotten uncertain stages (kubelet limitation).** kubelet rebuilds its state from pod volume directories, which exist only after publish. If NodeStage attaches and returns a non-final error, and the pod is deleted while kubelet is down, NodeUnstage is never called and the disk stays attached and leased. M1 includes a minimal **orphan check** (log + metric; Node event from M2): a volume attached to this VM per the agent, with no staging mount, no held flock, and absent from the Node's `status.volumesInUse`. Runbook: confirm and run the unstage teardown by hand (or detach on the host). Automatic unstage on that predicate is an open decision (§17).

## 8. Security
- Key only in the node DaemonSet's driver container: Secret volume, no `subPath`, `defaultMode: 0400`, not in env or sidecars. Re-read per request so rotation needs no restart. On `invalidKey`, re-read once and retry, with a per-process minimum interval between `invalidKey` retries and reconnect jitter (avoid tight loops against the agent's 3-failure connection close).
- After a rotation the agent may answer `invalidKey` to the new key for up to ~5 s (≤ 30 s worst case): retried, not surfaced until it persists.
- Rotation runbook: `auth rotate-key --confirm --grace-minutes 60` → update Secret → watch the agent log for "previous key used" per VM. Leaked key: `--grace-minutes 0`, expect ~1–2 min of retried operations.
- Who can read the key: secret `get`, pod create or `exec` in `hypervolume-system`, node root. Documented.
- **Node ServiceAccount (union; diffed against the pinned sidecars' upstream `rbac.yaml` in CI):** PV get/list/watch/create/delete/patch; PVC get/list/watch/update; storageclasses, csinodes, nodes get/list/watch; events create/patch/list/watch/update; M3: csistoragecapacities CRUD, pods get. **No `nodes patch`.**
- **OCFS2 (plan 07):** the pool key is in **both** drivers' containers (the OCFS2 driver talks to the agent directly);
  both are privileged on the node, so no new exposure. OCFS2 node ServiceAccount: the node ServiceAccount's rules above
  plus namespaced `leases` get/list/watch/create/update (the per-node Leases); OCFS2 resizer: as the resizer's. Both
  checked against the pinned sidecars' upstream `rbac.yaml` (`ChartCheck.cs rbac-ocfs2`): nothing beyond them.
- **Resizer ServiceAccount:** PV get/list/watch/patch; PVC get/list/watch + status patch; pods get/list/watch; volumeattributesclasses get/list/watch; leases; events. Implemented (Stage 10, `deploy/kubernetes/rbac-resizer.yaml`): identical to external-resizer v2.3.1's upstream `rbac.yaml` (the lease Role in `hypervolume-system`); pods and volumeattributesclasses are kept although unused with `--handle-volume-inuse-error=false` and no ModifyVolume, so a flag change can't break resizing.

## 9. Agent changes this plan needs
**Being done now (ahead of M0), V3-001:**
- `attachVolume`: compute "attached to the caller" from the fresh VM listing **before** the file-existence and lease checks. Attached to the caller → `alreadyAttached:true` regardless of the file probe; attached to the caller but the lease is held by another VM or corrupt → new distinct code `leaseConflict` (CSI: non-final).
- Three-way file stat (found / confirmed not found / can't tell → `notReady`) replaces `File.Exists` in attach **and delete**. Fixes today's bug: a transient CSV error made `deleteVolume` answer `deleted:false`, so the CSI would delete the PV and orphan the VHDX.
- Ordering stated as an invariant in CLAUDE.md "Volume requests"; a test per ordering.

**M0:**
- **`expectedStorageId`** (optional field) on `createVolume`, `attachVolume`, `detachVolume`, `resizeVolume`, `deleteVolume`, `getVolume`: the agent refuses a mismatch with the root's current storage ID (`storageIdMismatch`, non-retryable). Atomic guard against acting on a different root or a copied root (CLAUDE.md "Duplicates").
- **`getVolume {name}`**: read-only, in `PoolRequestHandler` (no `VolumeLocks`, no change mark), caller's pool only, needs the key. Reply has the `listVolumes` entry shape (size, lease owner VM/host/expiry, `attached`, `inCheckpointChain`) **plus the caller's fresh attachment placement** (`attachedToCaller`, VMBus ID, LUN) from a live VM listing. Missing → `notFound` error; uses the three-way stat.
- **`volume show --pool <p> --name <n>`** CLI: read-only, CLI conventions (elevation, available root, exit 0/1/2); reads lease files with `FileShare.ReadWrite | Delete` so the service never sees `LeaseContended`. Prints lease owner VM/host, expiry, attachment on this host, chain state, and the fix ("power off VM Y", "detach on host X; lease released within `IntervalSeconds`", "wait ≤ TTL").
- **Lapse refresh:** authorised status (admission's `LastAuthorisedAt`) refreshed when an authorised reply completes, not only at the key check (in progress as R5-005; confirm the final behaviour).
- Optional: handshake skips `PoolFolders.Ensure` once the folder has been seen this process lifetime (a keep-alive shouldn't stat the CSV each time).
- CLAUDE.md updates (§16).

## 10. Agent client (against the agent rules after the R5 fixes — re-check in M0)
Agent rules: one request at a time per connection; idle close 30 s, measured from the previous reply being sent; authorised status lapses 60 s after the last authorised request (refreshed at reply completion, R5-005) and the connection is then closed; per VM 16 connections, of which at most 4 **not authorised** (never-authorised **or lapsed**); new connections younger than 2 s aren't evicted (R5-002); a connection is protected while a request is in flight; unauthorised replies don't hold the in-flight mark and every reply write is time-bounded (R5-001); **3 failures per connection, cumulative** (`unauthorized`, plus `poolKeyUnavailable`/`vhdRootUnavailable` on never-authorised connections) close it.
- Seams: `IAgentTransport` (vsock / Unix socket), `IAgentClient` (typed requests, union results).
- **Pool of 2 connections** (configurable, max 3). Open new connections **one at a time** (at most one pre-auth connection per process), first request (a `handshake`) in the same send as the connect.
- **Keep-alive:** a `handshake` **20 s after the previous reply was received** on each pooled connection; also immediately after any request that took > 30 s. Connections unused for 2 minutes are retired.
- **After a timed-out request:** discard that connection (a late reply would desynchronise it); don't open a replacement only for keep-alive; back off exponentially while requests are timing out (a hung CSV mustn't fill the VM's 16 slots with stuck keep-alives).
- EOF/reset after a request was sent, or on an idle connection → reconnect and resend (agent operations are idempotent), with jitter.
- **Readiness loop owns the handshake cache:** a background handshake every 30 s (through the pool) feeds NodeGetInfo, `/readyz`, topology/storage-ID checks, `VolumeCondition` and the orphan report. Nothing else depends on a "recent handshake" existing.
- Timeouts start **at enqueue**: agent create/attach/detach/resize/delete 90 s, others 30 s, all below the sidecars' 120 s and kubelet's ~2 min; exceeded → `DeadlineExceeded`.
- **Checked against the agent's code in Stage 3** (`ConnectionSession`, `ConnectionAdmission`, `ConnectionLimits`, `RequestDispatcher`, `RequestAuthoriser`); the client follows the code where it differs from the summary above:
  - Idle close runs from when the agent finished dispatching the previous request (`lastRequest`, set before the reply is written), so slightly before "the reply being sent"; any decoded line counts, `ping` included. The client times its keep-alive from receiving the reply, which is later, so 20 s stays well inside 30 s.
  - A connection that has never passed the key check is closed 30 s after opening (`UnauthenticatedLifetime`), whatever it sends; not in the summary above. The first `handshake` written at connect covers it.
  - The eviction grace isn't simply "younger than 2 s": it also ends as soon as the agent's session has looked at the connection and found nothing to read (R5-002). "In the same send as the connect" can't be literal on a stream socket: the client writes the handshake as soon as `connect` returns.
  - After a request that took > 30 s, the agent has already reset both the idle timer and the authorisation lapse at its completion (`AuthorisedRequestCompleted`), so the immediate keep-alive isn't needed by the agent's rules; it is kept (one cheap handshake) as specified.
  - The 3-failure count includes `poolKeyUnavailable`/`vhdRootUnavailable` only on a connection that has never been authorised (`IsFailure`), as stated; malformed messages close a connection after 10 (`MaxProtocolErrors`), which the client never sends.
  - "Back off while requests time out": a handshake doesn't touch the CSV (`PoolFolders.EnsureSeen`), so only a reply to a non-handshake request ends the timeout back-off; a successful connect ends the connect back-off.

## 11. Error mapping
Agent code always in the gRPC message (`agent: volumeInUse: …`). Node-RPC errors reach the **pod** as kubelet events through that message; CreateVolume/DeleteVolume errors reach the PVC/PV through the provisioner. The driver itself emits events only for background findings (§12), on the **Node** object.

| Agent result | CreateVolume | DeleteVolume | NodeStage | NodeUnstage | NodeExpand |
|---|---|---|---|---|---|
| `notReady`, `vhdRootUnavailable`, `clusterConfigUnavailable`, `poolKeyUnavailable`, connection failure | Unavailable | Unavailable | Unavailable | Unavailable | Unavailable |
| client timeout | DeadlineExceeded | DeadlineExceeded | DeadlineExceeded | DeadlineExceeded | DeadlineExceeded |
| `quotaExceeded` (the pool's quota, per-volume cap `MaxVolumeGB` or volume count `MaxVolumes`), `insufficientSpace` | OutOfRange | — | — | — | OutOfRange |
| `alreadyExists` | AlreadyExists | — | — | — | — |
| `invalidArgument` | InvalidArgument | InvalidArgument | Aborted | InvalidArgument | InvalidArgument |
| `notFound` (confirmed) | — | OK | NotFound | OK | NotFound |
| `volumeInUse` | — | FailedPrecondition | FailedPrecondition (agent message names the lease owner VM and host) | — | Unavailable |
| `leaseConflict` (attached to caller, lease conflict) | — | — | **Aborted** | — | Aborted |
| `noFreeSlot` | — | — | ResourceExhausted (non-final in kubelet; harmless) | — | — |
| `storageIdMismatch` | FailedPrecondition | FailedPrecondition | **Aborted** | Aborted | FailedPrecondition |
| `inCheckpointChain`, `vmHasCheckpoints` | — | FailedPrecondition | **Aborted** | FailedPrecondition | Unavailable |
| `poolSuspended` (an admin suspended the pool: creates and expansions refused until resumed) | FailedPrecondition | — | — | — | Unavailable |
| `controllerUnresolved`, `hyperVError`, other agent errors | Internal | Internal | **Aborted** | Internal | Internal |
| `unauthorized` (`missingKey`, `invalidKey`) | Unauthenticated | Unauthenticated | **Aborted** | Unauthenticated | Unauthenticated |
| `poolRefused` / `handshakeRefused` | FailedPrecondition | FailedPrecondition | **Aborted** | FailedPrecondition | FailedPrecondition |

NodeExpand never answers FailedPrecondition for a condition that clears by itself (`volumeInUse`, checkpoints, `poolSuspended`): kubelet reads it as "not expandable on this node until mounted again" and stops retrying until the pod restarts (found on a real host 2026-12-04); `Unavailable` is retried with back-off. NodeStage column follows §7's final-code rule; any post-attach failure is `Aborted`/`Unavailable` regardless of this table unless a detach succeeded in the same call.

A "—" cell (a result the RPC shouldn't see) maps like "other agent errors". Connection failures include an unreadable key file and an undecodable or unexpected reply. Two columns aren't shown. ValidateVolumeCapabilities (`getVolume`): first row `Unavailable`, timeout `DeadlineExceeded`, `invalidArgument` `InvalidArgument`, `notFound` `NotFound`, `storageIdMismatch` and `poolRefused` `FailedPrecondition`, `unauthorized` `Unauthenticated`, anything else `Internal`. NodeGetInfo (`handshake`): first row `Unavailable`, timeout `DeadlineExceeded`, `unauthorized` `Unauthenticated`, `poolRefused`/`handshakeRefused` `FailedPrecondition`, anything else `Internal`. The table as code: `Rules/ErrorMapping.cs`.

## 12. Operations
- **Driver-emitted events** go on the **Node** object (needs a Kubernetes client; `events create/patch` already in the union RBAC): orphans, storage-ID change, checkpoint warnings, self-check failures, SCSI-slot exhaustion. M1 can ship without them. Implemented (Stage 10, `Staging/NodeEvents.cs`): core/v1 Warning events in `default` involving the Node (UID from `nodes get`), source/reporting component `csi.hypervolume.io`; reasons `OrphanedVolume` (per volume), `StorageIdChanged`, `CheckpointWarning` (`checkpointsEnabled`/`hasCheckpoints`), `AgentWarning` (`configOutOfSync`/`storageIdMismatch`/`hyperVUnavailable`/`vmAutomaticStopSaves`, the last two with advice), `SelfCheckFailed`, `NoFreeScsiSlots` (handshake free slots ≤ 0, or `noFreeSlot` at NodeStage); and one not on the Node: `ExpansionRefused`, on the **PVC** (found through the PV's `spec.claimRef`; the PV in `default` if it can't be read) when NodeExpand's `resizeVolume` answers `quotaExceeded`, `insufficientSpace` or `poolSuspended`, because kubelet keeps those refusals in its own log only (per volume + agent code); one per reason + condition per 30 min; best effort (sent by a background loop; not in a pod or no node name → logged once, dropped); counted in `hypervolume_csi_node_events_total{reason}`.
- **Orphan report** (1 min after startup, then every 5 min, from the readiness loop's handshake): the §7 forgotten-stage predicate (attached per the agent, its device not mounted anywhere in the host namespace — kubelet's staging path isn't derivable, the device is —, no held flock or in-process operation, not in the Node's `status.volumesInUse` as `kubernetes.io/csi/csi.hypervolume.io^<volumeId>`). Anything unknown is not an orphan. M1 (done in Stage 6): Warning log with the runbook + metric (`hypervolume.csi.orphan_volumes.reported`, gauge `hypervolume.csi.orphan_volumes`); M2: + Node event. Report only (decided, §17). Needs `NODE_NAME` and in-cluster credentials (`nodes get`); otherwise it logs once that it is disabled.
- **Stuck volume runbook:** pod event names the lease owner → `volume show` on the owner's host → power that VM off / detach by hand / wait ≤ TTL. RWO isn't enforced across nodes by Kubernetes for `attachRequired: false`; the agent lease is the guard (`volumeInUse` during rollouts is expected). `node.kubernetes.io/out-of-service` does nothing here.
- **Storage ID:** null/unavailable → not ready, keep identity. Real change → Node event + metric + `/readyz` failing + `VolumeCondition` (implemented in Stage 10: `AgentHandshakeCache.StorageIdChange` = the first non-null storage ID this process saw vs a later different one, cleared if the original returns; a Warning log on the change, `StorageIdChanged` event, `hypervolume_csi_storage_id_changed` 1, `/readyz` 503, volume health `StorageIdChanged` for volumes whose ID names another storage; the driver never restarts or re-registers). Unpublish keeps working; **unstage of old-root volumes stays `Aborted`** (the agent's `expectedStorageId` check refuses the detach) and those disks stay attached: safe, but they need detaching by hand on the host (runbook step). Runbook: cordon; `kubectl label node <n> csi.hypervolume.io/storage=<new> --overwrite`; delete the plugin **pod**; uncordon. Don't relabel the last node of a segment while its PVs are being deleted. Never live-migrate node VMs across segments.
- **Checkpoints/backups:** handshake warnings → Node events + metrics + startup Warning (`Set-VM -CheckpointType Disabled`, exclude node VMs from VM-level backup).
- **Distributed delete fan-out:** every node in the segment calls DeleteVolume per PV; correct (idempotent) but tested at target scale.
- **Space reclaim:** `discard` off by default; `fstrim` CronJob example.
- **Readiness/liveness:** liveness = process alive; `/readyz` = readiness-loop handshake OK + startup self-check passed (+ no storage-ID change, + NodeGetInfo wouldn't refuse registration: no free SCSI slots and nothing attached). Implemented (Stage 10, `Hosting/HttpEndpoints.cs`, `Staging/NodeReadiness.cs`): an HTTP/1.1 listener on `--http-port` (default 9811, pod network, 0 = off) serving only `GET /readyz` (200 `ok`, or 503 with one reason per line) and `GET /metrics`; the node DaemonSet's driver container has it as its readiness probe; resizer mode is always ready. Probe and liveness stay process-only.
- **Metrics:** agent request latency/codes, per-RPC latency, orphan count, pool usage; sidecar `--http-endpoint`. Implemented (Stage 10): `System.Diagnostics.Metrics` (meter `HyperVolume.Csi`, scoped per host through `IMeterFactory`) exported by a small BCL-only Prometheus text exporter (`Hosting/PrometheusExporter.cs`; no new packages): `hypervolume_csi_rpc_duration_seconds{method,code}`, `hypervolume_csi_agent_request_duration_seconds{request,result}`, orphan gauge/counter, `hypervolume_csi_node_events_total{reason}`, readiness gauges (`ready`, `agent_ready`, `self_check_passed`, `storage_id_changed`), `handshake_warnings{code}`, SCSI slots and volume counts, pool quota/usage bytes, agent connections/waiting. Labels are bounded sets only (never a volume name or ID). Names and alerts: `docs/reference/runbook.md` §8.
- **Upgrade:** DaemonSet rolling update (old and new pod overlap; flock serialises them; staged mounts persist on the host), tested including a rollout during stage. **Uninstall:** delete workloads and PVCs first; CSIDriver kept; VHDXs remain on the CSV.
- **Supply chain:** cosign keyless signing, SBOM + provenance, sidecars by digest, image tag = product `Version`.
- **Future (M4 report):** VHDX without a PV (agent `listVolumes` vs PV list), e.g. after a selected node vanished mid-create and the pod moved segments.

## 13. Helm chart
Values: `kubeletDir`, `pluginDir`, `registrationDir`; images (registry/repo/tag/digest); `imagePullSecrets`; namespace; `nodeSelector`/`affinity`/`tolerations`; resources; `podAnnotations`; `priorityClassName`; `hostNetwork` + sidecar metrics ports; agent pool size; `maxVolumesHeadroom`; timeouts; StorageClasses (xfs default, optional ext4); log level; metrics; `storageCapacity`. `values.k3s.yaml`, `values.schema.json`, `NOTES.txt` with the `auth show-key` → Secret steps.

Implemented in Stage 11: [`charts/hypervolume-csi`](../../charts/hypervolume-csi/README.md). The chart is the source of truth for the deployment; `deploy/kubernetes` renders the same objects as plain YAML and CI checks the two are equivalent. No value takes the pool key (the render fails if one is set); the Secret is created from `auth show-key` through a file. Metrics: a `PodMonitor` and a `PrometheusRule` (runbook §8 alerts), each rendered only when the Prometheus Operator API exists.

## 14. Testing
1. **Unit:** error mapping; ID parsing/naming; the §7 final-code table as (`attachVolume` not reached / returned success / returned each error) × exit point; format-decision rules (fake exec, including `wipefs` always-0 and `blkid` unopenable-device cases); unstage rules (device not locatable while attached → Aborted; `O_EXCL` busy → Aborted; malformed ID → OK); flock + operation-table interplay with two processes; locator against a **synthetic sysfs tree** captured from a real Hyper-V guest; key re-read; connection pool vs a model of the agent's connection rules (keep-alive timing, cumulative failure close, timed-out connections discarded).
2. **Fake agent:** real NDJSON codec over a Unix socket; pools, keys, leases across two "VMs", quotas, checkpoint flags, `getVolume` with placement, `expectedStorageId`, the agent's connection rules, and the V3-001 orderings (corrupt lease + attached-to-me → `leaseConflict`; transient stat failure → `notReady`).
3. **csi-sanity** via the Go `sanity` package with a custom `IDGenerator` producing `<storageId>/<name>`, as root on an Ubuntu runner; fake agent + a fake locator mapping each attach to a fresh `losetup` device; only advertised capabilities tested.
4. **Kubernetes external storage e2e** (`e2e.test` + testdriver YAML) on real Hyper-V, kubeadm and k3s.
5. **Fault injection** (Stage 10): scripted where the fake agent and loop devices can stand in (`tests/HyperVolume.Csi.Tests/Faults/RootFaultTests.cs`, RequiresRoot, CI: driver process killed mid-stage and a new one finishing, agent unavailable, wrong key then rotation, checkpoint between attempts and a chain, full SCSI controller, interrupted mkfs + runbook recovery, two driver processes on one flock dir); the rest on real Hyper-V (`docs/testing/test-progress.md`): kubelet restart (incl. while a pod terminates — orphaned bind mount), guest reboot, VM Off (with StatefulSet pod force-delete), agent stopped, wrong key and rotation (grace 60 and 0), checkpoint taken between NodeStage attempts, transient CSV error during delete and attach, full SCSI controller and Gen1 VM, live migration during attach/detach/create and while staged, quick migration/Saved, host failure with cluster restart elsewhere, storage-ID change, interrupted mkfs, DaemonSet rollout during stage, driver killed between guest `device/delete` and `detachVolume` (retry must rescan and finish), pod deleted while kubelet is down after an uncertain stage (orphan check must report it), wrong `kubeletDir` override (self-check must catch it), resizer startup against the pinned image (M2).

## 15. Milestones
- **Now (agent, ahead of M0):** V3-001 attach ordering, three-way stat, `leaseConflict`, delete bug.
- **M0 — Foundations (no Kubernetes):** agent `expectedStorageId`, `getVolume`, `volume show`, lapse refresh (if not already done); agent client + pool + keep-alive + readiness loop + key reader; error mapping and §7 rule tables as code + tests; flock/operation table; fake agent; exec seams; synthetic-sysfs locator tests; startup self-check; key-logging scan; pin minimum Kubernetes and sidecar versions.
- **M1 — First end-to-end (single segment, real Hyper-V, kubeadm, xfs, topology on, capacity tracking off):** node DaemonSet from plain YAML: Identity, NodeGetInfo, CreateVolume, DeleteVolume, ValidateVolumeCapabilities (node-deployment), NodeStage/Unstage/Publish/Unpublish under §7; M1 capabilities only. Includes the orphan check (log + metric). Done when: a WFFC PVC binds; a pod writes data; the pod moves to another node with data intact; deleting the PVC removes the VHDX; kubelet-restart, VM-Off, checkpoint-between-attempts and kill-between-delete-and-detach tests pass; csi-sanity green in CI.
- **M2 — Robustness:** ext4; NodeExpandVolume + resizer Deployment (with NodeGetCapabilities); NodeGetVolumeStats + VolumeCondition; Node events; orphan report; checkpoint warnings; readiness/metrics; fault-injection suite.
- **M3 — Packaging and topology:** Helm chart; k3s; GHCR with signing/SBOM; multi-segment; capacity tracking (`GET_CAPACITY`, level-0 owner refs, `maximum_volume_size` = 0 on exhaustion); storage-ID-change runbook tested; e2e suite on kubeadm and k3s.
- **M4 — Release hardening:** upgrade/uninstall tests; version-skew enforcement; runbooks; VHDX-without-PV report; first tagged release (starts agent protocol versioning).

## 16. CLAUDE.md updates (to make with M0)
- Volume ID `<storageId>/<name>` and the §6 name derivation.
- "Future: CSI topology": replace the controller/`ResourceExhausted` model with distributed provisioning; replace "node plugin restarts on storage-ID change" with the §12 runbook.
- "Future CSI side" (auth): only the node DaemonSet holds the key; keep-alive handshake 20 s after each reply; readiness loop.
- Future CSI mapping: `max_volumes_per_node` never ≤ 0 (with the attached-disks exception); no ListVolumes in v1.
- Guest disk lookup: keep step 6 (now the `O_EXCL` busy check) and cross-reference §7; "verify on a real host" that guest block size equals `virtualSizeBytes`.
- Volume requests: the V3-001 ordering invariant; `expectedStorageId`; `leaseConflict` and `storageIdMismatch` codes.
- Commands: `volume show`; wire protocol: `getVolume`.

## 17. Open items
- O1: `nodeAllocatableUpdatePeriodSeconds` (dynamic `max_volumes_per_node`) once the minimum Kubernetes version allows.
- ~~O3~~ decided 2026-12-03: orphan check is **report only** (log + metric; Node event in M2), no automatic unstage.
- ~~O4~~ decided 2026-12-03: **yes**, the agent returns `virtualDiskId` and NodeStage checks it (§7); default policy `warn` until the guest-side encoding is verified on a real host.
- O5: CreateVolume topology mismatch → `ResourceExhausted` (decided 2026-12-03, was `FailedPrecondition`); StorageClass `mountOptions` through an allow-list (decided 2026-12-03).
- ~~O2~~ resolved in Stage 9: external-provisioner v6.4.1 has `--snapshot-orphan-sweep-interval`; the node DaemonSet sets it to `0` and ships no snapshot RBAC. Minimum Kubernetes and sidecar versions pinned (§2, `docs/reference/requirements.md`).

## 18. OCFS2 ReadWriteMany driver (`ocfs2.hypervolume.io`, plan 07)
Implemented in `src/HyperVolume.Csi.Ocfs2` (driver side; the agent side is plan 07's `Shared/`). Minimum agent version:
the release that ships the shared-volume requests (agent and driver are installed together until v0.1.0 final).

- **Separation.** A second CSI driver built on the existing project's public types (agent connection pool and handshake
  client, mounter, inspector, locator, `ProcessExec` with its own tool list, volume locks) without changing them: its own
  entry point, options (`--mode node|resizer|leave`, env `HYPERVOLUME_OCFS2_*`), DI, services, rules, error mapping,
  metrics (meter `HyperVolume.Csi.Ocfs2`, every series `hypervolume_ocfs2_*`; `CsiMetrics` is never built), Lease client
  and image. The only existing-code touches are the `AgentConnectionPool` switch arms for the new messages.
- **IDs.** `<storageId>/ocfs2/<name>` (≤ 128 bytes, names ≤ 85 chars, else `v-` + 32 hex); `VolumeIds.Parse` rejects it.
- **Topology.** `NodeGetInfo` waits up to 60 s, then `Unavailable` until the pre-flight and the o2cb bring-up have
  succeeded once in the process; then `{ocfs2.hypervolume.io/storage: <storageId>, ocfs2.hypervolume.io/enabled: "true"}`,
  node ID = VM ID, `max_volumes_per_node` = min(`ocfs2.maxVolumesPerNode`, free SCSI slots − 1 for the heartbeat disk unless
  attached), never below 1 (an event at ≤ 0). The StorageClass's `allowedTopologies` select `enabled: "true"`.
- **CreateVolume.** Mount `ocfs2` only; RWOP refused (`InvalidArgument`); parameter `ocfs2.hypervolume.io/slots` (2–32,
  default 8); size ≥ max(1 GiB, slots × 64 MiB + 256 MiB), ≤ 16 TiB (`OutOfRange`); o2cb not ready → `ResourceExhausted`;
  topology like §5 with the OCFS2 keys; `createSharedVolume`. `sharedRefused` → `FailedPrecondition` at Create/Delete/
  Validate and NodeExpand, `Aborted` at NodeStage/NodeUnstage (the final-code rule), `Unavailable` at NodeGetInfo.
- **o2cb manager** (`O2cb/O2cbManager.cs`, in the node process): node-wide lock `<pluginDir>/locks/ocfs2-node` → pre-flight
  (`getSharedNodeStatus`, cached 60 s: critical error action None, stop action not Save, cluster settings, no
  checkpoints; a failing VM never takes a node number) → host modules (`nsenter -t 1 -m -- modprobe`), configfs, dlmfs at
  `/dlm` → identity (UTS hostname, Kubernetes node name, VM ID, IPv4 in `ocfs2.network.cidr` or `status.hostIP`) → the
  cluster record through the agent (created from the Helm seed; fixed fields win afterwards) → configfs: adopt a live
  cluster when only node additions differ, rebuild one with no active region, never touch another cluster name →
  register (append with `nextNodeNumber`, nodeName-only change, re-bind only with the slot idle and the admin's
  `shared ocfs2-rebind` approval) → heartbeat volume (`_o2hb`, 1 GiB, formatted once under the D7 claim, its UUID in the
  record) → cluster.conf + `o2cb register-cluster` → the record's timeouts into configfs → shutdown unit → join barrier
  (two `debugfs.ocfs2 -R hb` reads; every other advancing number's Lease must report `appliedGeneration` ≥ the generation
  that added this node, and so must every other entry whose Lease is ready and renewed within 30 s, which covers a peer
  whose heartbeat writes stall longer than the 5 s between samples; this node's own slot advancing waits deadThreshold ×
  2 s + 10 s, then refuses) → `o2cb
  start-heartbeat` → the record re-read and late joiners added (two nodes passing the barrier together) → ready. Online
  additions write `ipv4_port`, `ipv4_address`, then `num` (o2nm refuses `num` first, and any of the three a second time
  with EBUSY), a half-made node dir removed on failure. o2nm shows unset attributes as zeros (`num` 0, `ipv4_address`
  0.0.0.0, `ipv4_port` 0), so a dir is half-made when its port is 0 or its address unset; a half-made dir with an
  attribute set is removed and made again. A dir with address and port set but `num` 0 whose entry isn't number 0 (or
  has no entry), not the local node, is a conflict (an addition that never got its num, or a live node 0): not ready +
  event, never remade (accepted limits: such an addition isn't finished online; a half-made dir of entry #0 reads as
  complete); one whose attributes can't be read → not ready, never removed; a complete dir that disagrees
  with the record → not ready + event, never changed online. Grow's own size in the Lease is dropped on unstage or once
  the disk leaves `getSharedNodeStatus`.
  Steady state: the record polled every 5 s (additions applied online, a failed addition or a change to a live entry →
  not ready + event), the per-node Lease `hypervolume-ocfs2-<node>-<hash>` renewed every 10 s (`appliedGeneration`, `vmId`,
  `ready`, `sizes`, `nodeName`), devices rescanned when a peer's `sizes` or `getSharedVolumeSize` (60 s fallback) show a
  larger size. The barrier and Grow trust a Lease only under its node's own name and with `nodeName` and `vmId` equal to
  the record entry's (any node's service account can write any node Lease: create can't be narrowed by name, and the
  names follow node names the chart can't know); the resizer's leader-election Role is limited to
  `external-resizer-ocfs2-hypervolume-io`.
- **NodeStage** (`Staging/Ocfs2Stager.cs`): o2cb ready (`Unavailable`) → `attachSharedVolume` → device, size never below
  the agent's (one rescan, else `Aborted`) → identity (D17: warn semantics when Hyper-V reports no disk ID) → formatted:
  recorded UUID and superblock size ≤ device, then `Mount`; else the D7 claim: ours → blank checks on an O_EXCL fd →
  `renew {uuid}` → mkfs (pinned arguments, `-U`, never `-F`, renewals every 60 s) → checked flush → `done`; a signature
  with the claim's `uuid` or the agent's `previousUuid` → `wipefs -a` and mkfs again; anything else → `abandon` +
  refuse; mkfs failure → checked flush → `abandon afterFailedMkfs`. Never `Mount` while unformatted. After mount: host
  view, then the post-mount size check (`getSharedVolumeSize`; still smaller, or the read fails → unmount + `Aborted`;
  an unmount that fails → `Internal`). The fast path (staging already mounted from the device) repeats the check: a
  failed read → `Unavailable`/`Aborted` without unmounting; a definitely short device is unmounted only when no publish
  target under `<kubeletDir>/pods` is mounted from it, else `Aborted`. Slot exhaustion →
  event, best-effort detach, `FailedPrecondition`. The table is `Rules/Ocfs2StageRules.cs`.
- **NodeUnstage / Publish / stats / health:** OCFS2 copies on the unchanged interfaces (§7's teardown order;
  `detachSharedVolume`; its `notReady` (the agent may not release the holder lease yet: disk removed, lease kept) →
  `Unavailable`, retried). **NodeExpand:** `resizeSharedVolume` → rescan → own size in the Lease → `Grow`: ≤ 90 s until
  every slotmap node reports the size tunefs will use (the larger of the target and this node's device size, re-read
  every round and right before tunefs), then `tunefs.ocfs2 -S <device> <blocks>` to exactly that size (a count of 4 KiB
  blocks: 1.8.8's suffixes multiply blocks), never to whatever the device grew to meanwhile; otherwise `Aborted`. The
  Lease is published under a lock, its sizes read inside it. The leave treats `notReady` from
  `detachSharedVolume(o2hb)` as harmless (reported, never blocking).
- **Leave** (`O2cb/ClusterLeaver.cs`): on every SIGTERM after the drain, and `--mode leave` by hand: any OCFS2 mount in
  any mount namespace → stay; else rmdir regions → nodes → cluster (EBUSY → refused, never forced) → remove the
  shutdown unit (not while the host shuts down) → `detachSharedVolume(o2hb)` (unreachable agent: stays attached,
  harmless). The shutdown unit `hypervolume-ocfs2-leave.service` runs `/opt/hypervolume/ocfs2-leave.sh` after kubelet and
  the runtime stop (never signals PID 1 or, in its second pass, the host mount namespace); installed for the record's
  cluster, it stops only that cluster's heartbeat regions, and only when the final OCFS2 mount table is empty. One
  bounded scan covers every mount; KILL goes only to the processes found again after the TERM grace; the second pass
  signals only container processes (cgroup kubepods, containerd, CRI-O, Docker, libpod) and counts a namespace as read
  only once its mountinfo read worked; pod bind mounts (under a kubelet `pods` dir) are unmounted before the staging
  mount. Time is **best effort**, not a hard bound: eight scans of ≤ 15 s (the maps read under `timeout` too), 12 s of
  grace, ≤ 10 s per umount attempt, and a 270 s deadline after which it starts nothing but the final check; systemd
  kills it at `TimeoutStopSec=300`. Why not a hard bound: every pod bind mount of a volume is an OCFS2 mount too (so
  "mounts" grows with pods), and a umount stuck in uninterruptible sleep (D state) can't be killed by `timeout`. The unit is removed with `systemctl disable` (no `--now`: stopping it would run the script),
  the files deleted, then `daemon-reload`.
- **Image:** `ghcr.io/odickins/hypervolume-ocfs2`, Debian trixie-slim + ocfs2-tools (1.8.8 in trixie) + util-linux, the
  binary AOT for linux-x64 (glibc) built on the same base; build-time checks: ocfs2-tools ≥ 1.8.7, `mkfs.ocfs2 -U`, the
  pinned mkfs arguments accepted, every tool resolves, no missing library.
- **Tests:** `tests/HyperVolume.Csi.Ocfs2.Tests` (rules tables, NodeStage/claim, unstage, expand, the manager over fakes,
  leave, the agent client over the fake agent's socket), root tests via `tools/run-root-tests-ocfs2.sh` (kernel tests only
  with `--kernel` on a disposable VM), the chart's on/off diff, `test/topology/` (kind), real-host steps in
  `docs/testing/test-progress.md` §OCFS2.
