# HyperVolume CSI driver — implementation plan

How to get from today (an empty `src/HyperVolume.Csi` Worker template) to a Helm chart you can install on a cluster after building the container image. The design it implements is [`csi-design.md`](csi-design.md); section references (§n) point there.

Each stage is one branch and one pull request into `development`, with its own exit criteria. A stage starts only when the one before it is merged. Stages 1–9 add up to the design's M0 and M1; 10–13 cover M2 and the M3 packaging; 14 is the first release.

**Ground rules for every stage**
- C# / .NET 11, the repo's conventions (CLAUDE.md): union-type results, warnings as errors, central package versions in `Directory.Packages.props`, no secrets in logs.
- The Agent stays the source of truth. The CSI never works around an agent refusal.
- Tests first for every rule table (error mapping, the final-code rule, format and unstage decisions).
- CLAUDE.md and the design doc are updated in the same PR whenever behaviour changes.
- The build has to stay green on Linux. Windows-only agent tests stay listed as such.

**Things only you can do** (flagged where needed):
- Capture a sysfs snapshot from a real Hyper-V Linux guest (Stage 5).
- Run the real-host tests on Hyper-V (Stages 9, 11 and the agent "verify on a real host" list).
- Push the first release tag and decide the GHCR packages' visibility and links (Stage 12, `docs/staging/releasing.md`); no repository secrets are needed.

Tools and versions: [`requirements.md`](requirements.md).

---

## Stage 0 — Finish the agent branch (now)
**Goal:** `auth-review-fixes` is complete and merged, so CSI work starts from a stable agent.

- Fix the R5-008 follow-up: the listener's back-off must also apply after a socket that was already listening fails (tight rebind loop otherwise). Test through the real bind-then-accept flow.
- V3-001 agent fix (design §9):
  - attach checks "attached to the caller" from the fresh VM listing before the file and lease checks;
  - a three-way file stat (found / confirmed not found / can't tell → `notReady`) replaces `File.Exists` in attach and delete. This fixes today's delete bug, where a transient CSV error returns `deleted:false` and would orphan the VHDX;
  - new `leaseConflict` code when the disk is attached to the caller but its lease conflicts;
  - the ordering stated as an invariant in CLAUDE.md, with a test per ordering.
- Open a PR `auth-review-fixes` → `development` and merge it.

**Exit:** branch merged; Agent tests green apart from the known Linux-only set.

## Stage 1 — Agent protocol additions for the CSI
**Goal:** everything the CSI needs from the agent exists before any CSI code is written.

- `expectedStorageId` (optional) on `createVolume`, `attachVolume`, `detachVolume`, `resizeVolume`, `deleteVolume`, `getVolume`. Mismatch → new non-retryable `storageIdMismatch`.
- `getVolume {name}` in `PoolRequestHandler`: read-only, caller's pool only, needs the key. Reply = the `listVolumes` entry shape plus the caller's fresh placement (`attachedToCaller`, `attachedThroughChain`, `controllerVmbusId`, `controllerLocation`) from a live VM listing. Missing → `notFound`. Uses the three-way stat.
- `volume show --pool <p> --name <n>` CLI (read-only, elevated, exit 0/1/2), reading lease files with `FileShare.ReadWrite | Delete`.
- Optional: the handshake skips `PoolFolders.Ensure` once the folder has been seen this process lifetime.
- Protocol: records, union cases, codec arms, converter arms, `[JsonSerializable]` entries, tests (CLAUDE.md's recipe for new messages).
- CLAUDE.md: wire protocol, volume requests, commands.

**Exit:** new requests covered by Protocol and Agent tests; the socat examples in README work for `getVolume`.

## Stage 2 — CSI project skeleton
**Goal:** a gRPC server that kubelet could talk to, doing nothing yet.

- Convert `src/HyperVolume.Csi` from a Worker to an ASP.NET Core gRPC app:
  - packages `Grpc.AspNetCore`, `Grpc.Tools`, `Google.Protobuf` (versions in `Directory.Packages.props`);
  - vendor the CSI spec's `csi.proto` (pinned v1.x, with its licence) under `src/HyperVolume.Csi/Protos`.
- Kestrel `ListenUnixSocket` with `HttpProtocols.Http2` explicitly; bind a private path, then rename it onto the CSI endpoint (a terminating old pod would otherwise delete the new pod's socket file when it exits).
- Command line / options: `--mode node|resizer`, `--endpoint`, key file path, log level. Options validated at startup. (The node ID is always the VM ID from the handshake.)
- Identity service: `GetPluginInfo` (`csi.hypervolume.io`, product `Version`), `GetPluginCapabilities` per mode (§4), `Probe` (process health only).
- Resizer mode: Identity, `ControllerGetCapabilities` (empty), `NodeGetCapabilities` (`EXPAND_VOLUME` only); never opens vsock.
- Structured JSON logging; port the agent's "never log a key" source-scan test.
- SIGTERM handling: stop accepting, wait for in-flight and detached operations within the grace period.
- New test project `tests/HyperVolume.Csi.Tests` (net11.0, Linux), added to the `.slnx`.

**Exit:** `grpcurl -unix` against the socket answers Identity in both modes; unit tests green.

Status: done (commits bb5e229, b806c8a, 6eb4df5 and the docs commit that adds this line).

## Stage 3 — Agent client and fake agent
**Goal:** the CSI can talk to the agent safely within its connection rules, and tests can talk to a fake one.

- `IAgentTransport`: vsock (via `HyperVolume.Transport`, CID 2, port 54810) and a Unix-socket transport for tests.
- `IAgentClient`: typed requests and union results over the existing `ProtocolCodec` and NDJSON reader/writer.
- Connection pool (§10):
  - 2 connections by default (max 3), opened one at a time, first request (`handshake`) in the same send as the connect;
  - keep-alive `handshake` 20 s after each reply, and immediately after any request that took more than 30 s;
  - retire connections unused for 2 minutes;
  - discard a connection after a timed-out request; exponential back-off while requests time out;
  - reconnect and resend on EOF/reset, with jitter;
  - timeouts start at enqueue (create/attach/resize 90 s, others 30 s).
- Key reader: re-read the mounted Secret file per request; on `invalidKey` re-read once and retry, with a minimum interval between such retries.
- Readiness loop: a handshake every 30 s that owns the cached handshake (NodeGetInfo, `/readyz`, topology checks, `VolumeCondition`, orphan check).
- **Fake agent** (`tests/HyperVolume.Csi.FakeAgent`, a library plus a small runnable host): real codec over a Unix socket; pools, keys, leases across two "VMs", quotas, checkpoint flags, `getVolume` with placement, `expectedStorageId`, the agent's connection rules, and the V3-001 orderings (corrupt lease plus attached-to-me → `leaseConflict`; transient stat failure → `notReady`).

**Exit:** pool tests against a model of the agent's connection rules (keep-alive timing, cumulative failure close, discarded timed-out connections); client tests against the fake agent.

Status: done (commits 0eba331, d9ab58d, aafc015, 23e5e2a and the docs commit that adds this line). Timeouts: create/attach/detach/resize/delete 90 s. Agent-rule notes from checking the code are in design §10.

## Stage 4 — Rule modules (pure code, no I/O)
**Goal:** every safety decision is a pure function with a table test before any device code exists.

- Volume names and IDs (§6): `<storageId>/<name>`, the ≤ 91-character rule, `v-<sha256 prefix>` fallback, strict parsing.
- Error mapping (§11) as a table: agent result × RPC → gRPC status.
- NodeStage final-code rule (§7) as (`attachVolume` not reached / returned success / returned each error) × exit point.
- Format decision (§7): the four checks, including `wipefs` exit 1 with empty output and `blkid`'s exit 2 for an unopenable device.
- NodeUnstage decision (§7): non-positive `getVolume` → error before anything; chain → `inCheckpointChain` without touching the device; not locatable → rescan then `Aborted`; busy → `Aborted`; malformed ID → OK.
- `max_volumes_per_node` rule (never ≤ 0, with the attached-disks exception).

**Exit:** table tests green; the tables are the review artefact for this PR.

Status: done (commits 1aa2865, a448e14, f52117e, f71b585, the design-wording commit a64f915 and the docs commit that adds this line). Code in `src/HyperVolume.Csi/Rules/`, tables in `tests/HyperVolume.Csi.Tests/Rules/`; CreateVolume's default size is 1 GiB.

## Stage 5 — Linux device layer
**Goal:** find, inspect, format and mount block devices behind seams that tests can fake.

- `IExec` wrapper for `blkid`, `wipefs`, `mkfs.xfs`, `mkfs.ext4`, `findmnt`, `mount`, `umount`, `blockdev`, `xfs_growfs`, `resize2fs`; argument lists only, no shell.
- `BlockDeviceLocator(vmbusId, lun)` over a configurable sysfs root (CLAUDE.md "Guest disk lookup"), including the targeted rescan.
- `DeviceInspector`: `open(O_RDONLY|O_EXCL)` busy check, `BLKGETSIZE64` ioctl, first/last 1 MiB zero check with `O_DIRECT` through the same fd (P/Invoke, Linux-only).
- `Formatter`: pinned option sets per filesystem (`mkfs.xfs -K`, …); refuses once shutdown has started.
- `Mounter`: host-namespace view via `findmnt --task 1 -J`, paths compared after `realpath`; mount, bind, `ro` remount, unmount; post-publish host-namespace check.
- `VolumeLocks`: `flock` on `<pluginDir>/locks/<sha256(volumeId)>` plus the in-process operation table (join same op, `Aborted` otherwise; detached from gRPC cancellation). Lock files are never deleted.
- Startup self-check (§3): `kubeletDir` propagation and content, host `/dev`.
- **You:** run the capture script (added in this stage) on a Linux VM on Hyper-V with a few SCSI disks attached, to produce the synthetic sysfs fixture.

**Exit:** locator tests against the captured fixture; inspector/formatter/mounter tests against loop devices in a root-only test category (skipped with a reason when not root).

Status: done (commits 1441275, 79d80e3, 74195ec, 3ed9762, 60cb88e and the docs commit that adds this line) **except the real sysfs capture, which is pending**: the locator is tested against a synthetic fixture built from the verified facts (`Fixtures/sysfs-synthetic/manifest.txt`); `CapturedSysfs_EveryScsiDiskIsFoundByItsControllerAndLun` is skipped until `tools/capture-sysfs.sh`'s tarball is in `Fixtures/sysfs-captured/`. Root tests (`tools/run-root-tests.sh`, privileged `dotnet/sdk:11.0` container, xfsprogs 6.18, e2fsprogs 1.47.2): 9/9 pass.

## Stage 6 — Node service
**Goal:** stage, publish, unpublish and unstage under the §7 rules.

- `NodeGetInfo` (waits ≤ 60 s for readiness; VM ID; topology; `max_volumes_per_node` rule), `NodeGetCapabilities` (M1 set).
- `NodeStageVolume` steps 1–7 with the final-code rule, the busy-check fd held through the format checks, best-effort detach only after a located and checked device.
- `NodePublishVolume` / `NodeUnpublishVolume` (bind, `readonly`, host-namespace check; teardown never fails on a malformed ID).
- `NodeUnstageVolume` steps 1–6.
- Orphan check (log + metric): attached per the agent, no staging mount, no held flock, not in the Node's `status.volumesInUse` (needs a Kubernetes client with `nodes get`).

**Exit:** node tests against the fake agent + fake locator + loop devices, covering every row of the Stage 4 tables end to end.

Status: done (commits 4abed0c, 5b9c3fa, f0960a8, dc1d280, f49490e, d9cc56d, 9dfebfe, ce0d547 and the docs commit that adds this line), with today's owner decisions: topology mismatch → `ResourceExhausted`, mount-option allow-list, orphan check report-only, disk identity check (agent `virtualDiskId`; guest policy `--disk-identity`, default `warn` until verified on a real host). Node code in `src/HyperVolume.Csi/Staging/`; tests in `tests/HyperVolume.Csi.Tests/Staging/` against the fake agent and a fake device layer, plus `RootNodeLifecycleTests` (11/11 root tests pass). `/readyz` and `/metrics` deferred to Stage 10. **Still needs a real host:** the guest-side disk identity encoding (`tools/capture-sysfs.sh` v2) and what `VirtualDiskId` holds.

## Stage 7 — Controller service (node mode)
**Goal:** create and delete volumes through distributed provisioning.

- `ControllerGetCapabilities` (M1 set), `CreateVolume` (naming, topology requirement handling, xfs 300 MiB minimum, `expectedStorageId`), `DeleteVolume` (malformed → OK, `notReady` → `Unavailable`), `ValidateVolumeCapabilities` (via `getVolume`).

**Exit:** controller tests against the fake agent, including retries and idempotency by name.

Status: done (commits e2096fa, 0010f48, 7ab4055 and the docs commit that adds this line). Code in `src/HyperVolume.Csi/Provisioning/` (+ `Rules/ControllerRules.cs`); tests in `tests/HyperVolume.Csi.Tests/Provisioning/` against the fake agent, controller steps in `NodeServiceEndToEndTests` over gRPC, and Create/Delete in `RootNodeLifecycleTests` (11/11 root tests pass). Decisions: StorageClass parameters = only `--extra-create-metadata`'s three keys (anything else `InvalidArgument`); `volume_context` empty; CreateVolume not ready → `Unavailable` without waiting; mount flags refused at CreateVolume.

## Stage 8 — csi-sanity in CI
**Goal:** the driver passes the community conformance suite automatically.

- Run the prebuilt **`csi-sanity` command-line tool** (`kubernetes-csi/csi-test` v5.6.0; a test tool, not project code; the repository stays C#-only). The driver's malformed-ID handling (§5) makes sanity's default ID generator work, so no custom Go harness is needed.
- Harness (a PowerShell or bash script under `test/sanity/`): start the fake agent, the driver in node mode with a fake locator that maps each attach to a fresh `losetup` device, then run `csi-sanity --csi.endpoint=<socket> --csi.stagingdir=… --csi.mountdir=…`.
- `.github/workflows/ci.yml`: build and test the solution on Ubuntu; run sanity as root; upload results.

**Exit:** CI green on every PR from here on.

Status: done (commits 91c8b57, 5951865, the CI and test-fix commits after them and the docs commit that adds this line); first green run: https://github.com/ODickins/HyperVolume/actions/runs/47075526662. csi-sanity: 34 specs run, 34 pass, 0 fail, 68 skipped by csi-sanity itself for capabilities we don't advertise, no `--ginkgo.skip`. It found two driver bugs, both fixed with tests: NodePublish of a `SINGLE_NODE_SINGLE_WRITER` volume at a second target must be `FailedPrecondition` (`Rules/NodePublishRules`), and NodeStage/NodePublish must answer every `InvalidArgument` check before a malformed ID's `NotFound`. Harness: `test/sanity/run-sanity.sh` (bash; sanity is Linux-only), `run-sanity-in-container.sh`, sanity host `tests/HyperVolume.Csi.SanityHost`. CI jobs: `linux` (build, Transport/Protocol/Csi tests), `root` (RequiresRoot tests + csi-sanity with sudo), `windows` (`build.ps1 -SkipInstaller`: all tests incl. the Agent's, agent publish). The MSI isn't built in CI until the WiX v7 OSMF EULA is accepted (owner decision).

## Stage 9 — Container image and first deploy (= M1)
**Goal:** the driver runs on a real kubeadm cluster on Hyper-V from plain YAML.

- `src/HyperVolume.Csi/Dockerfile`: multi-stage (`mcr.microsoft.com/dotnet/sdk` build, self-contained linux-x64 publish) → `debian:bookworm-slim` plus `xfsprogs`, `e2fsprogs`, `util-linux`. One image for both modes; non-root by default (the node DaemonSet overrides to privileged).
- `build.ps1 -Csi` (or `build-csi.ps1`): build the image locally, tag with the product `Version`, optional push.
- `deploy/kubernetes/`: namespace (PSA `privileged`), `CSIDriver`, ServiceAccount and RBAC (union for the node pod, §8), DaemonSet (driver + external-provisioner `--node-deployment` + node-driver-registrar + livenessprobe; volumes and propagation per §2; `hostPID`; `terminationGracePeriodSeconds: 120`), xfs StorageClass. Sidecar images pinned by digest; minimum Kubernetes and sidecar versions recorded.
- Runbook `docs/staging/runbook.md`: install (agent key → Secret), stuck volume, orphaned volume, key rotation, interrupted mkfs.
- **You:** on a kubeadm cluster on Hyper-V, run the M1 checklist:
  - a WFFC PVC binds;
  - a pod writes data, moves to another node, and the data is intact;
  - deleting the PVC removes the VHDX;
  - kubelet restart, VM Off, checkpoint between NodeStage attempts, and killing the driver between `device/delete` and `detachVolume`.

**Exit:** the M1 checklist passes; results recorded in the PR.

Status: done **except the owner's M1 checklist, which is pending** ([`m1-checklist.md`](m1-checklist.md)). Image: `src/HyperVolume.Csi/Dockerfile` (self-contained single-file on digest-pinned `debian:bookworm-slim`, user 65532; pinned mkfs options checked against bookworm's xfsprogs 6.1: no change; since moved to `alpine:3.24` + `linux-musl-x64`, see `requirements.md`), `build-csi.ps1`; manifests `deploy/kubernetes/` (kustomize; kubeconform 1.35 + 1.37 in CI's `manifests` job); [`runbook.md`](runbook.md). Pinned: Kubernetes ≥ 1.35; external-provisioner v6.4.1, node-driver-registrar v2.18.1, livenessprobe v2.20.1, external-resizer v2.3.1 (digests in `requirements.md`). Checked here with Docker only (no cluster): `--help`, both modes answer Identity/capabilities over the socket, resizer as non-root, node mode's self-check and vsock attempt.

## Stage 10 — Robustness (M2)
**Goal:** expansion, stats, ext4, observability and the fault-injection suite.

- ext4 support (format options, `resize2fs`).
- `NodeExpandVolume` (agent `resizeVolume`, rescan, grow), node `EXPAND_VOLUME`, plugin `VolumeExpansion.ONLINE`.
- Resizer Deployment manifest (key-less, non-root, read-only rootfs) and a startup test against the pinned external-resizer image.
- `NodeGetVolumeStats` with `VolumeCondition`.
- Node events (orphans, storage-ID change, checkpoints, self-check, SCSI slots), metrics endpoint, `/readyz`.
- Fault-injection suite on real Hyper-V (§14.5), scripted where possible.

**Exit:** csi-sanity green with the new capabilities; fault suite run and recorded.

Status: done **except the real-Hyper-V items, which are pending** ([`m2-checklist.md`](m2-checklist.md): expansion on a real guest, kubelet's use of NodeGetVolumeHealth, the events/readiness/metrics on a cluster, and the real-host faults: live/quick migration, guest reboot, VM Off, host failure, transient CSV errors, Gen1 VM, rollout during mkfs, agent stopped). Commits 027ee97 (ext4), 1f178ff (NodeExpandVolume), ecd70b6 (stats + health), c59d347 (`/readyz`, `/metrics`, storage-ID tracking), 156e5d1 (Node events), c36d8f0 (resizer Deployment, expansion-enabled StorageClasses), 216b3b8 (resizer startup check in CI), d961460 (shutdown-test fix), afe4708 (fault suite) and the docs commit that adds this line. csi-sanity: 44 specs run, 44 pass (expansion, stats and health included), no `--ginkgo.skip`. Root/fault suite (`tools/run-root-tests.sh`): 21/21. Decisions: CSI v1.14 removed `VolumeCondition`, so the condition is `NodeGetVolumeHealth` (`GET_VOLUME_HEALTH`, alpha); ext4 is made with `-b 4096`, minimum 32 MiB; `/readyz` and `/metrics` on `--http-port` (default 9811) with a BCL-only Prometheus exporter (no new packages); `storageclass-ext4.yaml` is optional (not in the kustomization); the resizer runs with `--handle-volume-inuse-error=false` but keeps the upstream RBAC; the trivial-mode check runs in Docker without a cluster (the resizer reads the capabilities before it talks to the API server).

## Stage 11 — Helm chart
**Goal:** a chart you can `helm install` after building the image.

- `charts/hypervolume-csi/` built from the Stage 9–10 manifests:
  - values for every host path (`kubeletDir`, `pluginDir`, `registrationDir`), images (registry, repository, tag, digest) for the driver and each sidecar, `imagePullSecrets`, namespace, `nodeSelector`/`affinity`/`tolerations`, resources, `priorityClassName`, `hostNetwork` plus metrics ports, agent pool size, `maxVolumesHeadroom`, timeouts, StorageClasses (xfs default, optional ext4), log level, metrics, `storageCapacity` (off until Stage 13);
  - the Secret is **not** templated with a value: the chart expects `hypervolume-auth` to exist (or takes `auth.existingSecret`), and `NOTES.txt` prints the `auth show-key` → Secret steps;
  - `values.schema.json`, `values.k3s.yaml` preset, `helm.sh/resource-policy: keep` on the `CSIDriver`.
- CI: `helm lint`, `kubeconform` on rendered output for kubeadm and k3s values, `ct lint`, and a diff of the chart's RBAC against the pinned sidecars' upstream `rbac.yaml`.
- **You:** build and push the image (Stage 9 script), then `helm install hypervolume-csi charts/hypervolume-csi -n hypervolume-system --create-namespace` on kubeadm and on k3s, and repeat the M1 checklist.

**Exit (the goal of this plan):** the chart installs on kubeadm and k3s from a locally built image and passes the M1 checklist.

Status: done **except the owner's `helm install` on kubeadm and k3s with the M1 checklist, which is pending** ([`m1-checklist.md`](m1-checklist.md) §7). Commits 327d418 (chart), 585fc75 (CI) and the docs commit that adds this line. Chart [`charts/hypervolume-csi`](../../charts/hypervolume-csi/README.md) (version = appVersion = product `Version`, `kubeVersion >=1.35.0-0`, `values.schema.json` draft 2020-12, `values.k3s.yaml`, NOTES with the Secret steps and a guarded `lookup` warning). Decisions: **the chart is the source of truth**; `deploy/kubernetes` stays hand-written (its comments and the kustomize `images:` workflow are worth keeping) and CI fails when it differs from the chart's default render (`test/chart/check-equivalence.sh`, whitelist: Helm's labels on object metadata and `helm.sh/resource-policy: keep` on the CSIDriver/Namespace); the plain manifests now spell out the driver's default options as the chart does; no value can hold the key (`auth.*` other than `existingSecret`/`secretKey` fails the render); `namespace.create` defaults to false (the Secret has to exist first); a **PodMonitor** (no Service needed) instead of a ServiceMonitor, and the PrometheusRule with the runbook's alerts, both only when the `monitoring.coreos.com/v1` API exists; object names, selectors, security settings, `volumeBindingMode` and StorageClass parameters aren't configurable. CI `chart` job: `test/chart/check-chart.sh` (version check; `helm lint --strict` default/k3s/all-on; `helm template` + `kubeconform -strict` 1.35.0 and 1.37.0 with the datreeio CRDs catalog pinned by commit; render guards; equivalence; RBAC diff against external-provisioner v6.4.1's and external-resizer v2.3.1's upstream `rbac.yaml`: no additions, omissions must match a recorded list) and `run-resizer-startup.sh --chart` with the chart-rendered resizer arguments (leader election included). The YAML comparisons are a .NET file-based app, `test/chart/ChartCheck.cs` (YamlDotNet). `ct lint` not run (needs Python yamale/yamllint).

## Stage 12 — Publishing pipeline
**Status (2026-12-03): workflow done, first tag pending owner.** `.github/workflows/release.yml` + `release-build.yml`
(`docs/staging/releasing.md`); CI's `Release dry run` job builds every artifact on each push (green). What the owner still does:
the GHCR settings and the first tag, both in `docs/staging/releasing.md` ("Owner: one-time GitHub settings"); signing and
pushing can only be exercised by a real tag (a `v0.1.0-rc.1` first is suggested).

**Goal:** images and the chart publish from GitHub, not your machine.

- `.github/workflows/release.yml` on tag: build and push `ghcr.io/odickins/hypervolume-csi:<Version>`, cosign keyless signing (GitHub OIDC), SBOM and provenance (buildx); package and push the chart as an OCI artifact to GHCR; attach rendered manifests to the GitHub release.
- **You:** make the GHCR package public (or configure pull secrets) and allow Actions to write packages. (Writing packages needs no setting: the publish jobs request `packages: write` themselves.)

**Exit:** a test tag produces a signed image and a chart installable with `helm install oci://ghcr.io/odickins/charts/hypervolume-csi`.

## Stage 13 — Topology and capacity (rest of M3)
- Multi-segment testing (two storage IDs).
- Capacity tracking: controller `GET_CAPACITY`, provisioner `--enable-capacity --capacity-ownerref-level=0` with `NAMESPACE`/`POD_NAME`, `maximum_volume_size` = 0 when CSV space is exhausted, chart `storageCapacity: true`.
- Storage-ID-change runbook tested end to end.
- Kubernetes external storage e2e suite (`e2e.test` with a testdriver YAML) on kubeadm and k3s.

## Stage 14 — Release hardening (M4) and v0.1.0
- Upgrade and uninstall procedures, tested.
- CSI ↔ agent version-skew enforcement; agent `protocolVersion` versioning starts with this tag.
- VHDX-without-PV report.
- Runbooks complete; README "Kubernetes" section.
- Tag v0.1.0: agent MSI plus CSI image and chart.

---

## Open decisions (none block Stages 0–8)
- ~~**Orphan check**~~ decided 2026-12-03: report only (log + metric; Node event in M2).
- ~~**Disk identity check**~~ decided 2026-12-03: yes; the agent returns `virtualDiskId`, the guest checks it (policy default `warn` until verified on a real host; `strict` since 2026-12-03).
- ~~**CreateVolume topology mismatch**~~ decided 2026-12-03: `ResourceExhausted` (reschedule), not `FailedPrecondition`. ~~**mountOptions**~~: allow-list (`Rules/MountFlagRules.cs`).
- ~~**Minimum Kubernetes and sidecar versions**~~ pinned in Stage 9 (2026-12-03): Kubernetes ≥ 1.35, sidecars in `requirements.md`.
