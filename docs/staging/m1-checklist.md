# M1 checklist (owner, real Hyper-V)

The exit criteria of Stage 9 (design §15, M1) and the "verify on a real host" items M1 depends on. Run it on a
**kubeadm** cluster (and optionally k3s) whose Linux nodes are VMs on two or more Hyper-V hosts sharing one CSV.
Record each result (pass/fail, notes, log excerpts) in the Stage 9 pull request.

Host-side commands: elevated PowerShell on a Hyper-V host (`$agent = 'C:\Program Files\HyperVolume\Agent\HyperVolume.Agent.exe'`).
Node-side: bash as root on a node VM (`ssh <node>`, `sudo -i`). Cluster-side: bash with `kubectl`.

```bash
NS=hypervolume-system; DS=hypervolume-csi-node
drv() { kubectl -n "$NS" get pod -l app.kubernetes.io/name=hypervolume-csi --field-selector spec.nodeName="$1" -o name; }
pvof() { kubectl get pvc "$1" -o jsonpath='{.spec.volumeName}'; }
```

## 0. Setup
- [ ] Cluster: Kubernetes ≥ 1.35, ≥ 2 Linux worker VMs on **different** hosts, checkpoints disabled on every node VM
  (`Get-VM | Select Name, CheckpointType`), agent installed on every host, same VHDX root.
- [ ] Image built and reachable: `./build-csi.ps1 -Registry <registry> -Push` (or imported on every node); the
  image set in `deploy/kubernetes/kustomization.yaml`.
- [ ] Install per [`runbook.md`](runbook.md) §1 (Secret from `auth show-key`, `kubectl apply -k deploy/kubernetes`).
- [ ] Record: Kubernetes version (`kubectl version`), node kernels (`uname -r`), distro, Hyper-V host OS build,
  agent version (`(Get-Item $agent).VersionInfo.ProductVersion`), image digest
  (`kubectl -n $NS get pod -o jsonpath='{..imageID}'`).

## 1. Install and registration
- [ ] **Self-check on a real kubelet**: driver log on every node has `Startup self-check passed`
  (`kubectl -n $NS logs ds/$DS -c hypervolume-csi | grep -i self-check`). On k3s too, if tested.
- [ ] **vsock from the pod network namespace**: the driver log shows the agent ready (no repeating
  `Can't connect to the agent`), i.e. the AF_VSOCK connect to CID 2 works without `hostNetwork`. If it doesn't,
  record the kernel, retry with `hostNetwork: true`, and note it for the chart.
- [ ] `kubectl get csinode -o custom-columns='NODE:.metadata.name,ID:.spec.drivers[*].nodeID,KEYS:.spec.drivers[*].topologyKeys'`:
  node ID = the VM ID (`(Get-VM <vm>).Id` on its host), key `csi.hypervolume.io/storage`.
- [ ] `kubectl get nodes -L csi.hypervolume.io/storage` = `& $agent storage show` on every host.
- [ ] `kubectl -n $NS get pods`: 4/4 Running, no restarts after 10 minutes (the provisioner exits if NodeGetInfo
  fails at its start; it should not have to).
- [ ] The key never appears in any log (the key goes to `grep` through a pipe, never onto a command line):
  `kubectl -n $NS logs -l app.kubernetes.io/name=hypervolume-csi --all-containers --tail=-1 | grep -c -F -f <(kubectl -n $NS get secret hypervolume-auth -o jsonpath='{.data.authKey}' | base64 -d | cut -c1-8)` → `0`.

## 2. WFFC PVC binds, pod writes data
```bash
kubectl apply -f deploy/kubernetes/examples/pvc.yaml
kubectl get pvc hypervolume-test                        # Pending: WaitForFirstConsumer
kubectl apply -f deploy/kubernetes/examples/pod.yaml
kubectl wait --for=condition=Ready pod/hypervolume-test --timeout=3m
kubectl get pvc hypervolume-test                        # Bound
kubectl logs hypervolume-test                           # marker (time, hostname) + df: xfs ~1 GiB
kubectl exec hypervolume-test -- sh -c 'dd if=/dev/urandom of=/data/blob bs=1M count=64 && sync && md5sum /data/blob' | tee /tmp/hv-md5
N1=$(kubectl get pod hypervolume-test -o jsonpath='{.spec.nodeName}'); echo "$N1"
```
- [ ] The PV's `nodeAffinity` requires `csi.hypervolume.io/storage=<storage ID>`
  (`kubectl get pv $(pvof hypervolume-test) -o jsonpath='{.spec.nodeAffinity}'`).
- [ ] Host: `& $agent volume show --name <pv>`: lease owner = `N1`'s VM, attached on its host, no chain.
- [ ] Node `N1`: `lsblk -o NAME,HCTL,SIZE,FSTYPE,MOUNTPOINTS` shows the disk at `*:0:0:<location>` with xfs, mounted
  under `/var/lib/kubelet/plugins/kubernetes.io/csi/csi.hypervolume.io/…/globalmount` and the pod's volume dir.
- [ ] **`findmnt --task 1` from the hostPID pod** sees the host's mounts:
  `kubectl -n $NS exec $(drv $N1) -c hypervolume-csi -- findmnt --task 1 -n -o TARGET,SOURCE | grep csi.hypervolume.io`
  lists the staging and publish mounts.

## 3. The pod moves to another node, data intact
```bash
kubectl cordon "$N1"
kubectl delete pod hypervolume-test --wait=true
kubectl apply -f deploy/kubernetes/examples/pod.yaml
kubectl wait --for=condition=Ready pod/hypervolume-test --timeout=5m
N2=$(kubectl get pod hypervolume-test -o jsonpath='{.spec.nodeName}'); echo "$N2"      # ≠ N1
kubectl logs hypervolume-test                           # the ORIGINAL marker (written on N1)
kubectl exec hypervolume-test -- md5sum /data/blob      # = /tmp/hv-md5
kubectl uncordon "$N1"
```
- [ ] Same marker and checksum; `volume show` now names `N2`'s VM; `N1` no longer has the disk (`lsblk` on `N1`).
- [ ] If `N2` is on a different host than `N1`: the lease moved hosts (the cross-host path).

## 3b. Live migration of a node VM between hosts (needs two hosts on the same CSV)
The lease is keyed by volume + owner VM ID, not by host: after the move, the destination host's reconciler sees the
same VM with the disk attached and renews the lease as its own, rewriting `hostName` (`LeaseStore.Refresh`; generation
unchanged). The source host stops listing the VM and leaves the lease alone. Expected to need no action from anyone.

Preconditions: both hosts run the agent with the same VHDX root (same storage ID, `& $agent storage show` on each),
host clocks in sync, the node VM's checkpoints disabled.

```bash
kubectl apply -f deploy/kubernetes/examples/pvc.yaml -f deploy/kubernetes/examples/pod.yaml
kubectl wait --for=condition=Ready pod/hypervolume-test --timeout=3m
kubectl exec hypervolume-test -- sh -c 'dd if=/dev/urandom of=/data/blob bs=1M count=64 && sync && md5sum /data/blob' | tee /tmp/hv-md5
N=$(kubectl get pod hypervolume-test -o jsonpath='{.spec.nodeName}')
kubectl exec hypervolume-test -- sh -c 'while true; do date >> /data/ticks; sync; sleep 1; done' &   # writes during the move
```
On host A (elevated PowerShell): `& $agent volume show --name <pv>` → lease `hostName` = A. Then
`Move-ClusterVirtualMachineRole -Name <N's VM> -Node <host B> -MigrationType Live` (or Hyper-V Manager → Move).

- [ ] The pod keeps running through the move; `/data/ticks` has no gap longer than the switch-over (a few seconds);
  `md5sum /data/blob` = `/tmp/hv-md5`; no `FailedMount` or driver errors other than the reconnect.
- [ ] Within one `Reconciler:IntervalSeconds` after the move, `volume show` on **either** host shows the lease owned by
  the same VM ID, `hostName` = B, same generation, expiry in the future; it never expired or changed owner.
- [ ] Host A's agent log: no detach, release or split-brain Error for the volume; host B's: a renewal (Debug) or
  acquisition, no Error.
- [ ] Driver log: the vsock connection to the agent drops and reconnects; record **how** it looks from the guest
  (reset, EOF or `ETIMEDOUT`) and for how long; the handshake's `hostName` changes to B; storage ID unchanged,
  `/readyz` back to `ok`, no `StorageIdChanged`.
- [ ] **Operation during the move:** start a stage while the VM migrates (delete and recreate a second test pod with
  a new PVC on N, then start the move at once). Record what the agent answers mid-migration (expected `hyperVError`
  from Hyper-V refusing the change, or `notReady` "isn't visible on this host"), and that kubelet's retry completes on
  host B with the disk attached once, at one LUN.
- [ ] Move it back (B → A) and repeat the lease check.

## 4. Deleting the PVC removes the VHDX
```bash
kubectl delete pod hypervolume-test --wait=true
kubectl delete pvc hypervolume-test
kubectl get pv | grep csi.hypervolume.io               # gone within a minute
```
- [ ] Host: `Test-Path <pool folder>\<pv>.vhdx` → `False`; `& $agent volume show --name <pv>` → exit 1 (not found).
- [ ] Every node's provisioner logged the DeleteVolume (distributed delete fan-out; all OK, no errors left).

## 5. Fault tests
Start each with a fresh PVC + pod (`kubectl apply -f deploy/kubernetes/examples/pvc.yaml -f deploy/kubernetes/examples/pod.yaml`)
unless stated, and end with the pod Running and the data intact, or cleanly deleted.

- [ ] **Kubelet restart mid-stage.** Delete the pod and create it again on a node; while `kubectl get pod -w` shows
  `ContainerCreating`, on that node `systemctl restart kubelet` (k3s: `systemctl restart k3s-agent`). Expected: the pod
  becomes Running; one staging mount (`findmnt -S /dev/<dev>`: one `globalmount` + one pod mount); no orphan Warning in
  the driver log after 6 minutes. Repeat with the restart **while the pod is terminating** (orphaned bind mount case):
  the unpublish completes after kubelet is back.
- [ ] **VM Off.** With the pod Running on `N1`: on its host `Stop-VM -Name <N1 vm> -TurnOff`. Expected: the agent
  detaches the disk from the Off VM and releases the lease within `Reconciler:IntervalSeconds` (`volume show`). Then
  `kubectl delete pod hypervolume-test --force --grace-period=0` and recreate it: it runs on another node with the
  data intact. Start `N1` again: no stale mount, no orphan Warning on `N1`.
- [ ] **Checkpoint between NodeStage attempts.** Make the first NodeStage fail retryably (e.g. stop the agent on the
  node's host: `Stop-Service HyperVolumeAgent`), create the pod, then take a checkpoint of the node VM
  (`Set-VM <vm> -CheckpointType Standard; Checkpoint-VM <vm>`), start the agent. Expected: NodeStage refuses with a
  checkpoint error (`inCheckpointChain` / `vmHasCheckpoints` → `Aborted`, design §11: a refused attach is never final) and **never** detaches or touches
  the `.avhdx`; the driver and agent warn about checkpoints. Clean up: delete the checkpoint (merge) with
  `Remove-VMCheckpoint`, `Set-VM <vm> -CheckpointType Disabled`; the pod then runs.
- [ ] **Driver killed between `device/delete` and `detachVolume`.** On a node with the pod Running, delete the pod
  and, as soon as the unstage starts (driver log `NodeUnstage` for the volume), kill the driver on the node:
  `pkill -9 -f /usr/local/bin/hypervolume-csi`. (**Not** `kill 1` inside the container: with `hostPID` PID 1 is the
  node's init.) The window is
  small: if it's missed, repeat, or instead run the guest step by hand on the node (`echo 1 > /sys/block/<dev>/device/delete`
  while the driver is stopped). Expected: after the driver restarts, kubelet retries NodeUnstage, which rescans, finds
  the disk gone from the guest, calls `detachVolume` and succeeds; `volume show` shows it detached; the PVC can be
  used on another node.
- [ ] **Interrupted mkfs** (optional for M1, design §15): power off the node VM during the first NodeStage of a new
  volume (a large PVC makes mkfs longer); after restart NodeStage refuses with the interrupted-mkfs message; the
  runbook §5 recovers it.

## 6. "Verify on a real host" items (from CLAUDE.md and the design)
Each item: run the command, record the output in the PR, and tick it if it matches the expectation.

- [ ] **vsock handshake from the guest** (CLAUDE.md "Agent client"): already covered by §1 (the readiness loop
  connects to CID 2, sends `handshake`, reads the reply). Also note what the driver logs when the agent is stopped
  (`Stop-Service HyperVolumeAgent`): connection refused/reset, back-off, ready again after `Start-Service`.
- [ ] **sysfs layout** (Guest disk lookup): on a node with 2+ HyperVolume disks attached, run `tools/capture-sysfs.sh`
  (v2, also captures `vpd_pg83`/`vpd_pg80`/`wwid`/`by-id`) and commit the tarball to
  `tests/HyperVolume.Csi.Tests/Fixtures/sysfs-captured/` (un-skips `CapturedSysfs_EveryScsiDiskIsFoundByItsControllerAndLun`).
  Check storvsc addresses are always `N:0:0:<lun>` and the targeted scan (`echo "0 0 <lun>" > /sys/class/scsi_host/hostN/scan`)
  makes a hot-attached disk appear.
- [ ] **Disk identity encoding**: from the capture and `Get-VHD <path> | Select DiskIdentifier` (and the agent's
  `virtualDiskId` in the driver's NodeStage log), find which guest source (`vpd_pg83` designator, serial, `wwid`, by-id)
  holds the VHDX's disk ID and in which encoding, and that it is stable across detach/attach. Verified 2026-12-03 (VPD 0x83 T10, mixed-endian);
  the driver now defaults to `--disk-identity strict`: a NodeStage refused with `disk identity` means a real mismatch or a missing ID.
- [ ] **`O_EXCL` busy check**: with a volume staged (mounted only in the host namespace), the driver's busy check sees it:
  ```bash
  # on the node itself (the Alpine image has no python3); O_EXCL on a block device is a kernel-wide claim, so the
  # host sees what the driver's busy check sees
  sudo python3 -c "import os; os.open('/dev/<dev>', os.O_RDONLY|os.O_EXCL)"
  ```
  → `OSError: [Errno 16] Device or resource busy`. After the pod
  and its staging mount are gone, the same open succeeds.
- [ ] **`findmnt --task 1`** (Mounter): §2's check; also `findmnt --task 1 -J --list -o TARGET,SOURCE,MAJ:MIN,FSTYPE,OPTIONS,PROPAGATION`
  parses (no error) on the real node.
- [ ] **RWOP with the real kubelet layout** (`NodePublishRules`): create a `ReadWriteOncePod` PVC
  (`accessModes: ["ReadWriteOncePod"]`) and two pods using it on the same node. Expected: the second pod is refused
  by the scheduler/kubelet (`FailedPrecondition` from NodePublish if it gets that far); the publish targets are under
  `/var/lib/kubelet/pods/<uid>/volumes/kubernetes.io~csi/<pv>/mount`, as the rule assumes.
- [ ] **udev transient busy**: during NodeStage of a new disk, record whether the driver logs a busy device
  (`Aborted`) right after attach (udev/blkid probing the new disk) and that kubelet's retry succeeds within seconds.
- [ ] **Guest block size = `virtualSizeBytes`** (design §16): NodeStage succeeds (it refuses a size mismatch);
  `blockdev --getsize64 /dev/<dev>` = `volume show`'s virtual size.
- [ ] **Socket permissions with the hardened sidecars**: registrar, provisioner and livenessprobe run as root with
  all capabilities dropped and a read-only root filesystem; they must still reach `/csi/csi.sock` and the registration
  directory (no `permission denied` in their logs).
- [ ] **multipath/LVM** (if the distro runs multipathd or LVM auto-activation): a HyperVolume disk isn't claimed
  (`ls /sys/block/<dev>/holders` empty).

## 7. Helm install on kubeadm and k3s (Stage 11)
The Stage 11 exit: the chart installs from a locally built image and passes this checklist, on **kubeadm** and on
**k3s**. On each cluster:

- [ ] Image built and pushed: `./build-csi.ps1 -Registry <registry> -Push` (PowerShell 7, Docker Desktop).
- [ ] Namespace (PSA labels) and Secret per [`charts/hypervolume-csi/README.md`](../../charts/hypervolume-csi/README.md),
  install step 2; if the cluster ran the plain YAML before, remove it first (`kubectl delete -k deploy/kubernetes`
  with no HyperVolume PVs left; keep the Secret).
- [ ] Install:
  ```bash
  # kubeadm
  helm install hypervolume-csi charts/hypervolume-csi -n hypervolume-system --create-namespace --set image.registry=<registry>
  # k3s
  helm install hypervolume-csi charts/hypervolume-csi -n hypervolume-system --create-namespace --set image.registry=<registry> -f charts/hypervolume-csi/values.k3s.yaml
  ```
  NOTES prints no "Secret doesn't exist" warning; `helm status hypervolume-csi -n hypervolume-system` = deployed.
- [ ] k3s: the kubelet root directory is `/var/lib/kubelet` (`ps -o args= -C kubelet,k3s | tr ' ' '\n' | grep root-dir`
  prints nothing) or `kubeletDir` was set to it; the driver logs `Startup self-check passed`.
- [ ] Sections 1–4 above pass (5 and 6 once, on kubeadm, are enough unless k3s behaves differently).
- [ ] `helm upgrade` with a changed value (e.g. `--set driver.logLevel=Debug`) rolls the DaemonSet one node at a time
  and staged volumes stay mounted.
- [ ] `helm uninstall` (after deleting the test PVCs): the CSIDriver, the namespace and the Secret remain;
  `helm install` again adopts the CSIDriver.

## 8. Results
| Item | Result | Notes |
|---|---|---|
| Setup | k3s v1.37.2+k3s1, Ubuntu 26.04.1, kernel 7.0.0-44, 1 node VM (config 12.0, 2 SCSI controllers), 1 Hyper-V host, agent 0.1.0 @ 280bb8b, image `:dev` @ 280bb8b | 2026-12-03; single node, so §3 and the cross-host path not run |
| §1 install + registration | pass | self-check passed; vsock from pod netns (no hostNetwork); node ID = VM ID; label = storage ID; `max_volumes_per_node` 125; `/readyz` ok; 0 key fragments in logs |
| §2 WFFC PVC + pod | pass | PV nodeAffinity = storage ID; disk at 0:0:0:2 (after the controller-order fix); xfs; identity confirmed (`vpd_pg83 t10`); `findmnt --task 1` sees both mounts |
| §3 move to another node | pass (same host) | second node VM `setup2` (k3s agent, 1 SCSI controller → `max_volumes_per_node` 61) registered with the same storage ID; `setup` cordoned, pod recreated: Ready on `setup2` in 4 s, original marker and checksum, disk at LUN 2 on `setup2`'s controller, identity confirmed; `getVolume` from `setup` shows the lease owned by `setup2`'s VM, `attachedToCaller: false`, and `setup` has no disk. Cross-host path: §3b |
| §3b live migration between hosts | not run | needs a second host on the same CSV |
| Node removed, then its volume deleted | pass | volume created on `setup2`, pod deleted (unstaged, detached), `setup2` drained, deleted from the cluster and its k3s agent stopped; deleting the PVC: `setup`'s provisioner deleted the PV and the VHDX on its own (distributed delete with a node gone). `setup2` rejoined and re-registered with the same node ID and storage ID; the drain-evicted test pod came back with its data |
| §4 delete PVC removes VHDX | pass | PV gone; `_default` empty on the host |
| §5 kubelet restart mid-stage | pass | `systemctl restart k3s` during stage: pod Running, data intact, one staging + one pod mount |
| §5 driver killed between `device/delete` and `detachVolume` | pass | manual variant (driver stopped, guest teardown by hand): retry rescanned LUN 2, removed the device, detached; agent shows not attached, lease released |
| §5 agent stopped | pass | guest connect gives `ETIMEDOUT` (errno 110), not refused; NodeStage `Unavailable` before any attach, back-off; `/readyz` 503; recovers when the agent is back |
| §5 checkpoint between NodeStage attempts | pass | agent stopped → Checkpoint-VM (Standard) → agent started: NodeStage `Aborted` `vmHasCheckpoints`, nothing attached; two `CheckpointWarning` Node events (`hasCheckpoints`, `checkpointsEnabled` with the `Set-VM` fix) and handshake warnings; after `Remove-VMCheckpoint` + `-CheckpointType Disabled` the pod ran within ~60 s, data intact, warnings cleared |
| §5 VM Off | pass (single node) | `Stop-VM -TurnOff`: the reconciler detached the disk "because the VM is off" and released the lease (~25 s); `volume show` = nothing holds it. After `Start-VM`, kubelet re-staged by itself: pod Running ~15 s after boot, data intact, disk back at 0:0:0:2, one staging + one pod mount, no orphan Warning or `OrphanedVolume` event after 7 min, `/readyz` ok. The move-to-another-node part needs a second node |
| §5 interrupted mkfs | pass (with a runbook gap fixed) | 4 Ti volume on `setup2`, VM powered off from inside (`sysrq o`) on the driver's `making xfs` log line: the agent detached the disk from the Off VM and released the lease (file 45 MiB); after `Start-VM` the volume mounted cleanly: the cut had landed just after mkfs finished (`inprogress = 0`, clean mount, writes ok), since a 4 Ti `mkfs.xfs` finishes faster than a log watcher reacts. The truly interrupted state, reproduced on a loop device with Alpine's tools (superblock `inprogress = 1`): `blkid`/`wipefs` still report `TYPE=xfs`, so the driver mounts and the kernel refuses (`Data consistency error`) → `Internal`, detach, never a format. Runbook §5 now lists this symptom |
| §6 sysfs layout + disk identity | pass | real capture committed; identity = VPD 0x83 T10 `MSFT` + GUID mixed-endian; NAA/wwid carry 12 of 16 bytes |
| §6 `O_EXCL` busy check | pass | `OSError: [Errno 16] Device or resource busy` while staged |
| §6 RWOP | pass | second pod refused by the scheduler (`ReadWriteOncePod … already in-use`); publish path under `/var/lib/kubelet/pods/<uid>/volumes/kubernetes.io~csi/<pv>/mount` |
| §6 block size | pass | `blockdev --getsize64` = 1073741824 = virtual size |
| §6 sidecar permissions | pass | no `permission denied` in any container log |
| §6 multipath/LVM | pass | multipathd + LVM active on the node; no holders on the HyperVolume disk |
| §7 Helm (k3s) | pass | install; `helm upgrade --set driver.logLevel=Debug` rolled the DaemonSet with a staged volume kept mounted and data intact; uninstall kept CSIDriver, namespace, Secret; reinstall adopted the CSIDriver |
| M2 online expansion | pass | 1 Gi → 2 Gi with the pod running: VHDX grown, guest rescan, xfs grown (`df` 1.9G) |
| Alpine (musl) image on both nodes | pass | image @ d9dd3c9 (58.6 MB compressed): self-check passed and agent ready on both nodes, `/readyz` ok; a volume formatted by the old Debian image restaged by the Alpine driver on the other node, data intact; new xfs volume on the real 7.0 kernel: `xfs_db version` = `V5,…,CRC,FTYPE,FINOBT,SPARSE_INODES,REFLINK,INOBTCNT,BIGTIME` (no EXCHANGE, PARENT, METADIR, RMAPBT, NREXT64); new ext4: no `orphan_file`, no `metadata_csum_seed`, 4 KiB blocks, 256-byte inodes; both grown 1 Gi → 2 Gi online with data intact; disk identity `strict` confirmed every stage |
| Native AOT image on both nodes | pass | image @ fe0fe3e (15.3 MB compressed, 18 MB binary): self-check + agent ready + `/readyz` ok on both; existing volume survived the driver swap; new volume staged, written, grown 1 → 2 Gi online, moved to the other node with data intact; `/metrics` served. New in-cluster Kubernetes client (replaces KubernetesClient) against the real API server: a disk attached through the agent behind Kubernetes' back was reported by the orphan check (read the Node's `volumesInUse`) as a Warning log, metric `hypervolume_csi_orphan_volumes 1`, and an `OrphanedVolume` Warning Event on Node `setup` with the Node's UID and reporting component `csi.hypervolume.io`. Not exercised yet: the 401 token re-read after a bound-token rotation (≥ 1 h) |
| Found and fixed on the way | — | pool key locked out after the first attach (Hyper-V opens pool folder ACLs) → keys moved to `_keys` (5c4fd92); SCSI controllers numbered by InstanceID → WMI order (dc1b5ab); storage-ID change needs the runbook §6 relabel (as documented) plus a new step for a stale old-root unstage (280bb8b) |

When everything passes, mark Stage 9 done (and, with section 7 on both clusters, Stage 11) in [`csi-implementation-plan.md`](csi-implementation-plan.md) (remove
"owner's M1 checklist pending") and move the verified facts into CLAUDE.md (and switch `--disk-identity` to `strict`
once the encoding is known).
