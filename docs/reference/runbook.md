# HyperVolume CSI runbook

Procedures for installing and operating the HyperVolume CSI driver (node DaemonSet and resizer Deployment), installed with the
Helm chart [`charts/hypervolume-csi`](../../charts/hypervolume-csi/README.md) or, the same objects as plain YAML, from
[`deploy/kubernetes`](../../deploy/kubernetes/README.md).
Host-side commands are PowerShell, run **elevated** on a Hyper-V host; cluster-side commands are bash with `kubectl`
pointed at the cluster. Design background: [`csi-design.md`](csi-design.md) (§n references point there).

Shorthands used below (set them once per shell):

```powershell
# Hyper-V host (elevated PowerShell)
$agent = 'C:\Program Files\HyperVolume\Agent\HyperVolume.Agent.exe'
```

```bash
# cluster side
NS=hypervolume-system
DS=hypervolume-csi-node
```

Names: a PersistentVolume `pvc-<uuid>` is the agent volume `pvc-<uuid>` (file `<pool folder>\pvc-<uuid>.vhdx`); its CSI
volume ID (`kubectl get pv <pv> -o jsonpath='{.spec.csi.volumeHandle}'`) is `<storageId>/pvc-<uuid>`.

---

## 1. Install

### Prerequisites
- Kubernetes **≥ 1.35** (kubeadm, k3s or MicroK8s), Linux nodes that are Hyper-V VMs, guest kernel ≥ 5.10, each VM with a SCSI
  controller (Gen 2 VMs have one) and **checkpoints disabled**:
  ```powershell
  Get-VM <node-vm> | Set-VM -CheckpointType Disabled
  ```
- Node VMs should **shut down** when their host does, not be saved (Hyper-V's default automatic stop action is Save,
  which keeps a VM's volumes held, with their state in its saved memory, until it is resumed or turned off; §12).
  Hyper-V changes the stop action **only while the VM is off** (on a running VM `Set-VM` fails with a bare
  `0x80041001`), so set it before the VM's first start, or drain the node and shut the VM down first:
  ```powershell
  Stop-VM <node-vm>
  Set-VM <node-vm> -AutomaticStopAction ShutDown
  Start-VM <node-vm>
  ```
- Exclude node VMs from VM-level backup (a backup checkpoint chains the attached VHDXs; design §12).
- The node VMs must reach the agent over vsock. From a node (needs `socat`): `echo '{"type":"ping"}' | socat -t 5 - VSOCK-CONNECT:2:54810`
  must print a `pong` line.
- multipathd and LVM auto-activation must ignore HyperVolume disks (a claimed disk keeps NodeStage `Aborted`).
- The driver image in a registry the nodes can pull from (`./build-csi.ps1 -Registry <registry/namespace> -Push`;
  the chart takes it as `--set image.registry=<registry/namespace>`, the plain YAML in
  `deploy/kubernetes/kustomization.yaml`), or imported on every node (deploy README).
- Helm v4 (`docs/reference/requirements.md`) for the chart; `kubectl` either way.

### Step 1: the agent on every Hyper-V host
Install the MSI on every host that runs node VMs, with the **same** VHDX root path (on a CSV) everywhere:

```powershell
msiexec /i HyperVolume.Agent-0.1.0.msi VHDROOT="C:\ClusterStorage\Volume1\hypervolume" /qn
Get-Service HyperVolumeAgent        # Running
& $agent storage show              # the root's storage ID: the same on every host sharing the CSV
```

The MSI also adds a Microsoft Defender Antivirus exclusion for the VHDX root (`& $agent defender show` checks it; opt out
with `DEFENDEREXCLUSION=0`, and with another antivirus product exclude the root there: §13).

Pools: one pool per Kubernetes cluster (README "Pools"; configured in `cluster.json`). The default pool is used unless the
cluster's VMs are matched by a pool override; `Reconciler.AllowedVmNamePatterns` must include the node VMs. Manage pools
with `& $agent pool list|add|set|add-pattern|…` rather than editing the file (`& $agent pool --help`), and check where a
node VM lands with `& $agent pool resolve --vm <name>`.

### Step 2: the pool key into a Secret
On **one** host (the key lives on the CSV in `<VhdRoot>\_keys\<pool>.json`, `_keys\_default.json` for the default pool, so
every host sees it):

```powershell
& $agent auth init                  # creates the pool folder and key if missing; never replaces a key
& $agent auth show-key              # add --pool <name> for a non-default pool
```

`auth show-key` refuses a key whose file ACL, or `_keys` folder ACL, the agent wouldn't trust (fix the ACL, then
`auth rotate-key --confirm --grace-minutes 0`). It prints the key and the steps below. Copy the key to the clipboard
from that window; **never put it on a command line or in a file in a repository.**

`_keys` and each key file are SYSTEM + Administrators only (inheritance
disabled); `auth list` shows both verdicts. If someone else owns `_keys` or can create, delete or re-permission files in
it, **every** pool's requests get `poolKeyUnavailable` until it is restricted and every pool's key rotated with
`--grace-minutes 0`. Pool folders are not checked: Hyper-V adds its own entries to a pool folder on the first attach.

Upgrading from a build that kept keys in `<pool folder>\_pool.json`: that file is ignored (the agent logs a warning once
per pool, and won't create a new key for that pool on its own). Run `auth init [--pool <name>]`, put the new key into
the cluster's Secret (below), then delete the old `_pool.json` and `_pool.lock` by hand.

Before upgrading the agent on any host, run `HyperVolume.Agent.exe config validate <VhdRoot>\_config\cluster.json`.
Newer agents reject wrongly shaped values that older ones silently ignored (e.g. `"AllowedVmNamePatterns": "prod-*"`
instead of a list, which an older agent read as "allow no VM"). An upgraded agent that finds such a value in both
`cluster.json` and its last-known-good copy starts with no cluster settings and answers `notReady` until it is fixed.

On a machine with `kubectl` (bash), paste the key at the hidden prompt:

```bash
umask 077
read -rs -p 'authKey: ' key && printf '%s' "$key" > ./authKey && unset key && echo
kubectl create namespace "$NS" --dry-run=client -o yaml | kubectl apply -f -
kubectl label namespace "$NS" --overwrite pod-security.kubernetes.io/enforce=privileged \
  pod-security.kubernetes.io/audit=privileged pod-security.kubernetes.io/warn=privileged
kubectl create secret generic hypervolume-auth -n "$NS" --from-file=authKey=./authKey
rm -f ./authKey
```

(The namespace labels let the privileged node pods in under Pod Security Admission; `kubectl apply -k` also applies
them from `namespace.yaml`.) (From Windows PowerShell instead: `$k = Read-Host -AsSecureString 'authKey'`, write
`[Net.NetworkCredential]::new('', $k).Password` with `Set-Content -NoNewline -Path .\authKey`, restrict it with
`icacls .\authKey /inheritance:r /grant:r "${env:USERNAME}:R"`, run the same `kubectl create secret` and
`Remove-Item .\authKey`.)

Who can read the key afterwards: anyone with `get` on Secrets in `hypervolume-system`, anyone who can create pods or
`exec` there, and root on any node. Keep the namespace for the driver only.

### Step 3: install the driver
**With Helm (recommended)**, from the repository root ([chart README](../../charts/hypervolume-csi/README.md) for every value).
A released chart installs straight from GHCR with its own image instead (`docs/reference/releasing.md`):
`helm install hypervolume-csi oci://ghcr.io/odickins/charts/hypervolume-csi --version <version> -n "$NS"` (k3s: the
same; `--set kubeletDir=<dir>` only for a non-default kubelet root).

```bash
# kubeadm
helm install hypervolume-csi charts/hypervolume-csi -n "$NS" --create-namespace --set image.registry=<registry/namespace>
# k3s: the same plus the preset
helm install hypervolume-csi charts/hypervolume-csi -n "$NS" --create-namespace --set image.registry=<registry/namespace> \
  -f charts/hypervolume-csi/values.k3s.yaml
# MicroK8s: its kubelet root is /var/snap/microk8s/common/var/lib/kubelet, so use the preset (and microk8s helm/kubectl)
microk8s helm install hypervolume-csi charts/hypervolume-csi -n "$NS" --create-namespace --set image.registry=<registry/namespace> \
  -f charts/hypervolume-csi/values.microk8s.yaml
# both StorageClasses (hypervolume-xfs, hypervolume-ext4) are installed; leave one out with --set storageClasses.<fs>.enabled=false
kubectl -n "$NS" rollout status ds/"$DS" --timeout=5m
kubectl -n "$NS" rollout status deploy/hypervolume-csi-resizer --timeout=2m
```

A kubelet root directory other than `/var/lib/kubelet` is `--set kubeletDir=<dir>`; the `hostNetwork` escape hatch is
`--set node.hostNetwork=true`.

**Or plain YAML** (the same objects; set the image in `deploy/kubernetes/kustomization.yaml` first):

```bash
kubectl apply -k deploy/kubernetes
kubectl -n "$NS" rollout status ds/"$DS" --timeout=5m
kubectl -n "$NS" rollout status deploy/hypervolume-csi-resizer --timeout=2m
# both StorageClasses (hypervolume-xfs, hypervolume-ext4) are in the kustomization
```

### Step 4: verify

```bash
kubectl -n "$NS" get pods -o wide                       # one node pod per Linux node, 4/4 Running and Ready; resizer 2/2
kubectl get --raw "/api/v1/namespaces/$NS/pods/<node pod>:9811/proxy/readyz"   # ok (else one reason per line)
kubectl -n "$NS" logs deploy/hypervolume-csi-resizer -c csi-resizer | grep "trivial resizer"
kubectl get csidriver csi.hypervolume.io
kubectl get csinode -o custom-columns='NODE:.metadata.name,DRIVERS:.spec.drivers[*].name,NODEID:.spec.drivers[*].nodeID,KEYS:.spec.drivers[*].topologyKeys'
#   every node lists csi.hypervolume.io, NODEID = its Hyper-V VM ID, KEYS = csi.hypervolume.io/storage
kubectl get nodes -L csi.hypervolume.io/storage           # every node labelled with the host's storage ID
kubectl -n "$NS" logs ds/"$DS" -c hypervolume-csi | head -20
```

The driver log (JSON lines) should show, in order: `starting in Node mode`, `Startup self-check passed`,
`Serving CSI on /csi/csi.sock`, and the agent becoming ready. Problems and what they mean:

| Log / symptom | Cause | Fix |
|---|---|---|
| `Startup self-check` Error: kubelet dir not shared / no `pods/` | wrong kubelet root directory, or no Bidirectional propagation | chart: `kubeletDir`; plain YAML: deploy README, "Other kubelet root directories" |
| `Kubelet directory mismatch` Error, NodeStage `FailedPrecondition` "isn't under the driver's kubelet directory" | the chart's `kubeletDir` isn't kubelet's root directory (MicroK8s with the defaults passes the self-check through its `/var/lib/kubelet` symlink) | chart: the distribution's preset or `kubeletDir`; plain YAML: deploy README, "Other kubelet root directories" |
| `Can't connect to the agent at vsock:2:54810` | agent not running on this VM's host, or vsock blocked from the pod network namespace | `Get-Service HyperVolumeAgent` on the host; then the `hostNetwork` note in the deploy README (chart: `node.hostNetwork=true`) |
| `invalidKey` / `missingKey` | Secret missing, wrong or from another pool | redo step 2 (`--pool` must match the VMs' pool) |
| `handshakeRefused` (`noPool`, `vmNotAllowed`, …) | VM not assigned a pool or not on the allow-list | `pool resolve --vm <name>` on the host says why; `cluster.json` (`pool` commands); the agent log names the VM and reason (`& $agent logs --level wrn --grep <vm>`) |
| provisioner container restarting, log `Failed to get node info` | agent not ready within 60 s of start (e.g. a brand-new VM the agent hasn't inventoried yet) | wait; it settles once the agent's inventory includes the VM |
| `checkpointsEnabled` / `hasCheckpoints` warnings (and a `CheckpointWarning` Node event) | node VM can take checkpoints | `Set-VM -CheckpointType Disabled`; remove existing checkpoints (README "Live migration and backups") |
| `vmAutomaticStopSaves` warning (and an `AgentWarning` Node event) | the node VM's automatic stop action is Save | `Set-VM -AutomaticStopAction ShutDown` (§12) |
| node pod 3/4 Ready: the driver container isn't Ready | `/readyz` failing: agent not ready, self-check failed, storage ID changed, or no free SCSI slots (no controller) | read the reasons (`readyz` above, or the driver log); §8 |

### First PVC

```bash
kubectl apply -f deploy/kubernetes/examples/pvc.yaml
kubectl get pvc hypervolume-test                   # Pending (WaitForFirstConsumer) until the pod exists
kubectl apply -f deploy/kubernetes/examples/pod.yaml
kubectl wait --for=condition=Ready pod/hypervolume-test --timeout=3m
kubectl logs hypervolume-test                      # marker + df: an xfs filesystem of ~1 GiB on /data
kubectl get pv "$(kubectl get pvc hypervolume-test -o jsonpath='{.spec.volumeName}')" -o yaml | grep -A8 'csi:'
```

On the host: `& $agent volume show --name <pv name>` shows the VHDX, its lease (the pod's node VM) and the attachment.
`& $agent volume list` lists every volume in every pool (`--pool <name>` for one), one line each: virtual size, file
size, the lease's VM (HELD BY) and host (HOST), its state (LEASE: live, pinned, expired, unreadable, busy, none) and
the VM on this host that has it.

Clean up: `kubectl delete -f deploy/kubernetes/examples/pod.yaml -f deploy/kubernetes/examples/pvc.yaml`; the VHDX
is deleted (reclaim policy `Delete`).

---

## 2. Stuck volume ("in use" on another VM)
Symptom: a pod stays `ContainerCreating`; `kubectl describe pod` shows `MountVolume.MountDevice failed … agent: volumeInUse: …`
naming the VM and host that hold the lease. RWO isn't enforced across nodes by Kubernetes for a driver without
attach; the agent's lease is the guard, so during a rollout this is **expected** for up to the time the old pod takes
to stop (kubelet retries).

When it persists:

```powershell
& $agent volume show --name <pv name>           # add --pool <name> for a non-default pool; run it on the lease owner's host
```

It prints the lease owner (VM, host, live or expired), which VMs on this host have the disk attached, any checkpoint
chain, a one-line verdict (`Verdict:`, the same words a support snapshot's `volumes.txt` uses) and the suggested fix. Then one of:
- the owner VM is gone or broken: **power it off** (`Stop-VM -Name <vm> -TurnOff`). The agent detaches disks from Off
  VMs and releases the lease within `Reconciler:IntervalSeconds`;
- the owner VM must keep running: find the old pod / staging mount on that node and remove it, or detach by hand on
  its host: `Get-VMHardDiskDrive -VMName <vm> | Where-Object Path -like '*\<pv name>.vhdx' | Remove-VMHardDiskDrive`
  (the data stays; that VM loses the disk);
- the owner's host is down: **wait** for the lease to expire (`Leases.TtlSeconds`, 120 s by default); `volume show`
  prints when. A **pinned** lease (`volume show`: "held while the VM is saved: expires never") never expires: its VM is
  saved (§12). Resume it or discard its saved state on its host; if that VM or its host is gone for good,
  `& $agent volume release-lease --name <pv name> --confirm` (§12);
- the owner's host can't list its VMs (`volume show`: "can't list its VMs since …"): its agent holds the lease on
  purpose until Hyper-V answers again (§11).

Never delete a `.lease` file or the `.vhdx` by hand: `volume release-lease` is the only way to free a lease yourself. `node.kubernetes.io/out-of-service` taints do nothing here.

## 3. Orphaned volume
The driver checks every 5 minutes (first after 1 minute) for disks the agent says are attached to its VM that nothing
uses (not mounted, no lock held, and still attached when it asks the agent about that volume), and logs a Warning, emits an `OrphanedVolume` Node event (once per volume per 30 minutes; §8) and counts it in
`hypervolume_csi_orphan_volumes` (report only, nothing is changed):

```bash
kubectl -n "$NS" logs -l app.kubernetes.io/name=hypervolume-csi -c hypervolume-csi --tail=-1 --prefix | grep "but nothing uses it"
#  "Volume <storageId>/<name> is attached to this VM (SCSI c:l) but nothing uses it: … Runbook: …"
```

Typical cause: a pod was deleted while kubelet was down, so kubelet never unstaged its volume. Steps, on the node
named in the log (`kubectl -n "$NS" get pod -o wide` maps the pod to the node):

1. Confirm no pod uses it: find the PV's claim (`kubectl get pv <name> -o jsonpath='{.spec.claimRef.namespace}/{.spec.claimRef.name}'`)
   and check that no pod on this node mounts that claim
   (`kubectl get pods -A --field-selector spec.nodeName=<node> -o jsonpath='{range .items[*]}{.metadata.namespace}/{.metadata.name}: {.spec.volumes[*].persistentVolumeClaim.claimName}{"\n"}{end}'`).
2. Find the device from the SCSI address in the log (`lsblk -o NAME,HCTL,SIZE,MOUNTPOINTS` on the node: HCTL `*:0:0:<l>`
   whose host is the VMBus controller in `volume show`).
3. On the node (root): `findmnt -S /dev/<dev>` (must be empty; if not, `umount` each target), then
   `blockdev --flushbufs /dev/<dev>` and `echo 1 > /sys/block/<dev>/device/delete`.
4. On the host: `Get-VMHardDiskDrive -VMName <vm> | Where-Object Path -like '*\<name>.vhdx' | Remove-VMHardDiskDrive`.
   The agent releases the lease within `Reconciler:IntervalSeconds`.

If the volume **is** in use after all (the check's view was stale), stop: kubelet will unstage it normally.

Simpler, when the claim still exists: start a pod on **that** node that mounts the claim (any image, `sleep`), wait for
it to be Running, then delete it. kubelet stages it again (the driver finds it already attached and formatted) and
unstages and detaches it normally when the pod goes. Verified on kubeadm (2026-12-05).

### A VHDX with no PV
Rare: a node is lost between the agent creating a volume and the provisioner writing its PV, or someone deletes a PV
whose reclaim policy was `Retain`. The VHDX then only takes space (no lease, attached nowhere); nothing reports it
(an automatic report is deferred until requested). To find one, compare a host's `volume list` with the PVs:

```powershell
& $agent volume list --pool <pool>        # NAME, LEASE "none", ON <HOST> "-": candidates
```

```bash
kubectl get pv -o jsonpath='{range .items[?(@.spec.csi.driver=="csi.hypervolume.io")]}{.spec.csi.volumeHandle}{"\n"}{end}'
```

A name in `volume list` that isn't the part after `/` in any volume handle, with no lease, is a leftover (skip any
just created: a pending claim's PV appears seconds after its VHDX). Never delete the file by hand: give Kubernetes a PV
for it with reclaim policy `Delete` and a claim reference that doesn't exist, so it is Released at once and the
provisioner deletes it through the agent, whose usual checks (no lease, attached nowhere) still apply:

```bash
NAME=<pvc-…>                       # the leftover's name
STORAGE=<storage ID>               # & $agent storage show
kubectl apply -f - <<EOF
apiVersion: v1
kind: PersistentVolume
metadata:
  name: $NAME
  annotations: {pv.kubernetes.io/provisioned-by: csi.hypervolume.io}
spec:
  capacity: {storage: 1Gi}
  accessModes: [ReadWriteOnce]
  persistentVolumeReclaimPolicy: Delete
  storageClassName: hypervolume-xfs
  claimRef: {namespace: default, name: leftover-cleanup, uid: 00000000-0000-0000-0000-000000000000}
  csi: {driver: csi.hypervolume.io, volumeHandle: $STORAGE/$NAME, fsType: xfs}
  nodeAffinity:
    required:
      nodeSelectorTerms:
        - matchExpressions: [{key: csi.hypervolume.io/storage, operator: In, values: ["$STORAGE"]}]
EOF
kubectl get pv "$NAME" -w                 # disappears within seconds
```

The driver logs `DeleteVolume <storage>/<name>: deleted` on one node (`already gone` on the others), and `volume list`
no longer shows it. A refusal (`volumeInUse`) means it isn't a leftover after all: something holds it (`volume show`).
Verified on MicroK8s (2026-12-16, rc.10).

## 4. Key rotation
Normal rotation (old key accepted for 60 minutes):

```powershell
& $agent auth rotate-key --confirm --grace-minutes 60      # --pool <name> for a non-default pool
```

Update the Secret with the printed key (bash, hidden prompt):

```bash
umask 077
read -rs -p 'new authKey: ' key && printf '%s' "$key" > ./authKey && unset key && echo
kubectl create secret generic hypervolume-auth -n "$NS" --from-file=authKey=./authKey --dry-run=client -o yaml | kubectl apply -f -
rm -f ./authKey
```

No restart: kubelet refreshes the mounted Secret (up to its sync period, about a minute) and the driver re-reads the
file per request. (The `auth` and `pool` commands themselves are recorded in `audit-*.log` in the same folder.) In the
agent log (`C:\ProgramData\HyperVolume\logs\agent-*.log`; `& $agent logs --grep "previous key"` searches every log
file, `& $agent logs tail --grep "previous key"` follows them live) watch for
`VM <name> (<id>) in pool <pool> authenticated with the pool's previous key`: once no VM logs it, every node has the
new key. A second rotation is refused while the previous key is still in its grace period.

**Leaked key** (or a key file whose ACL was unsafe): rotate with no grace, then update the Secret as above at once:

```powershell
& $agent auth rotate-key --confirm --grace-minutes 0       # add --force if a previous key is still in grace
```

Expect one to two minutes of retried operations (`invalidKey` events) until every node reads the new Secret. Volumes
stay mounted; only new stage/unstage/create/delete calls wait.

## 5. Interrupted mkfs
Symptom: NodeStage fails with `FailedPrecondition` and *"the device has data in its first or last MiB but no signature
blkid recognises (unknown data or an interrupted mkfs); see the runbook"*, or `Internal` with *"mkfs.xfs failed: …
(the volume may need the interrupted-mkfs runbook)"*. The driver never formats a disk that isn't blank, so a mkfs that
was killed half-way (node crash, VM reset) leaves a volume nobody can stage. The disk is detached again after the
failure. **Also this case:** an xfs mkfs killed after it wrote the superblock leaves a signature `blkid` still
recognises (`TYPE=xfs`) with the superblock's `inprogress` flag set, so NodeStage tries to mount it and fails with
`Internal` *"mount … failed: … Data consistency error"* (or *"Structure needs cleaning"*) on a volume that never held
data. Treat it the same way (steps below; on the maintenance VM `xfs_db -r -c 'sb 0' -c 'p inprogress' /dev/<dev>`
prints `inprogress = 1`).

1. Make sure the volume **never held data**: it was created for this pod and no pod ever ran with it
   (`kubectl describe pvc <pvc>`, the pod's events; `volume show` on the host: the file size is small).
   **If it might hold data, stop here** and recover the data first (attach the VHDX to a maintenance VM read-only).
2. The simple fix: delete the pod and the PVC and create them again (reclaim `Delete` removes the VHDX).
3. If the PV must be kept: with no pod using it, attach the VHDX to a Linux maintenance VM that is **not** a cluster
   node (`Add-VMHardDiskDrive -VMName <maint-vm> -Path <path from volume show>`), there run `wipefs -a /dev/<dev>`
   (and zero the first and last MiB: `dd if=/dev/zero of=/dev/<dev> bs=1M count=1 oflag=direct`, and the same with
   `seek=$(( $(blockdev --getsize64 /dev/<dev>) / 1048576 - 1 ))`), detach it
   (`Remove-VMHardDiskDrive`), and let kubelet retry: the next NodeStage formats it.

## 6. Storage ID change
A node's storage ID changes only if its host's VHDX root changed (a different CSV, `storage regenerate-id`, a
restored copy). The node's PVs keep the old ID in their topology and volume IDs. Effects (design §12): the driver logs
the change, emits a `StorageIdChanged` Node event, sets `hypervolume_csi_storage_id_changed` to 1 and fails `/readyz`
(§8); old-root volumes report `StorageIdChanged` health; it never restarts or re-registers by itself. Unpublish keeps working, **unstage of old-root volumes stays `Aborted`** (the agent's
`expectedStorageId` check refuses the detach) and those disks stay attached.

```bash
kubectl cordon <node>
kubectl drain <node> --ignore-daemonsets --delete-emptydir-data     # pods using old-root volumes go Pending elsewhere
```

On the node's host, detach the old-root disks the drain couldn't (`volume show` / `Get-VMHardDiskDrive -VMName <vm>`
→ `Remove-VMHardDiskDrive` for each HyperVolume `.vhdx`). Then:

```bash
kubectl label node <node> csi.hypervolume.io/storage=<new storage ID> --overwrite
kubectl -n "$NS" delete pod -l app.kubernetes.io/name=hypervolume-csi --field-selector spec.nodeName=<node>
kubectl uncordon <node>
```

If an old-root disk was already detached by hand (or its root is gone) while kubelet still had it staged, kubelet
keeps retrying its NodeUnstage, which stays `Aborted` (`storageIdMismatch`): the driver can't confirm through the agent
that the disk is gone, so it never reports success on its own. Once you have checked on the host that the disk is
detached from this VM (`Get-VMHardDiskDrive -VMName <vm>`) and in the guest that nothing is mounted from it
(`findmnt | grep <pv>`), clear kubelet's record on the node:

```bash
findmnt -rn -o TARGET,SOURCE | grep '/csi.hypervolume.io/'  # the old volume's globalmount, if still listed
umount /var/lib/kubelet/plugins/kubernetes.io/csi/csi.hypervolume.io/<hash>/globalmount   # only if listed: unstage stops at the storage-ID check before it unmounts, so the mount of the detached disk stays (seen 2026-12-05)
rm -rf /var/lib/kubelet/plugins/kubernetes.io/csi/csi.hypervolume.io/<hash>/   # the old volume's staging dir (vol_data.json names it)
systemctl restart kubelet                                      # k3s: systemctl restart k3s (server) or k3s-agent
```

Don't relabel the last node of a segment while its PVs are being deleted (no node could delete them). Never
live-migrate node VMs between hosts with different VHDX roots.

## 7. Expansion
StorageClasses have `allowVolumeExpansion: true`; volumes grow **online** and never shrink. Raise the PVC's request:

```bash
kubectl patch pvc <pvc> -p '{"spec":{"resources":{"requests":{"storage":"20Gi"}}}}'
kubectl get pvc <pvc> -w                    # capacity shows the new size once the node has grown it
```

What happens: the resizer Deployment (external-resizer in trivial mode) raises the PV's capacity and marks the PVC
`FileSystemResizePending`; kubelet then calls NodeExpandVolume on the node that has the volume staged: the driver asks
its agent to grow the VHDX (`resizeVolume`, with the volume's storage ID), rescans the SCSI disk's capacity until the
guest sees the new size (≤ 30 s), and grows the filesystem (`xfs_growfs <staging mount>` / `resize2fs <device>`).
A volume that isn't staged anywhere grows when a pod next uses it (kubelet calls NodeExpandVolume after NodeStage).

kubelet doesn't turn a refused NodeExpandVolume into an event, so the driver does: a Warning `ExpansionRefused` on the
PVC (`kubectl describe pvc <pvc>`; at most one per volume and cause per 30 min) carries the agent's reason below.

| Pod event / PVC condition | Cause | Fix |
|---|---|---|
| `OutOfRange`: `agent: quotaExceeded: …` or `insufficientSpace` — *"the PVC stays FileSystemResizePending and kubelet retries"* | the pool's quota or per-volume cap (`MaxVolumeGB`; the message says which), or the CSV's free space (beyond the reserve), doesn't allow the increase | raise the limit (`pool set <name> --quota <GB>` / `--max-volume <GB>`, see `pool list`) or free space on the CSV; kubelet retries by itself. The PV already shows the new size (trivial mode) and a PVC can't be lowered, so fix the space |
| `Unavailable`: `agent: poolSuspended` | an administrator suspended the pool (`pool list` shows SUSPENDED) | `pool set <name> --resume` (omit the name for the default pool) when the maintenance is over; kubelet retries |
| `Unavailable`: `agent: inCheckpointChain` | a checkpoint chains the disk | merge or delete the checkpoint (README "Live migration and backups") |
| `Aborted`: *"… still shows N bytes … after a capacity rescan"* | the guest didn't see the grown disk yet | retried automatically; if it persists, `echo 1 > /sys/class/block/sdX/device/rescan` on the node and check `dmesg` |
| `FailedPrecondition`: *"every mount of the volume is read-only"* | the filesystem was remounted read-only after errors | check the node's kernel log; the volume needs repair (its health shows `FilesystemReadOnly`) |
| `Internal`: *"growing the xfs/ext4 filesystem … failed"* | `xfs_growfs`/`resize2fs` failed | the driver log has the tool's output |

## 8. Readiness, metrics and events
**Readiness.** The node pod's driver container is Ready when `/readyz` (port 9811) answers `ok`: the agent answered the
last handshake (inventory ready, a storage ID), the startup self-check passed, kubelet hasn't sent a path outside the
driver's kubelet directory, the node's storage ID hasn't changed since the driver started, and the VM has a free SCSI
slot for registration. Otherwise it answers 503 with one reason per line (`agent: …`, `self-check: …`, `kubelet
directory: …`, `storage ID changed from … to …`, `node registration: NodeGetInfo refuses it: no free
SCSI slots …; add a SCSI controller`). Liveness stays process-only: a not-ready driver is never restarted, and it keeps
serving unpublish/unstage. A DaemonSet rollout waits for each new pod to be Ready.

```bash
kubectl get --raw "/api/v1/namespaces/$NS/pods/<node pod>:9811/proxy/readyz"
```

**Metrics** (`/metrics` on port 9811 of every driver container, node and resizer; Prometheus text format; labels are
bounded sets only, never a volume name):

| Metric | Labels | What |
|---|---|---|
| `hypervolume_csi_rpc_duration_seconds` (histogram) | `method`, `code` | every CSI call: method name, gRPC status |
| `hypervolume_csi_agent_request_duration_seconds` (histogram) | `request`, `result` | every agent request: wire type; `ok`, the agent's error code, or `unauthorized`, `keyUnavailable`, `unreachable`, `connectionLost`, `badReply`, `timeout`, `handshakeRefused` |
| `hypervolume_csi_ready`, `hypervolume_csi_agent_ready`, `hypervolume_csi_self_check_passed`, `hypervolume_csi_storage_id_changed` | | 1/0: `/readyz` and its parts (node mode) |
| `hypervolume_csi_handshake_warnings` | `code` | warnings in the last handshake (`checkpointsEnabled`, `hasCheckpoints`, `configOutOfSync`, `storageIdMismatch`, `hyperVUnavailable`, `vmAutomaticStopSaves`) |
| `hypervolume_csi_orphan_volumes`, `hypervolume_csi_orphan_volumes_reported_total` | | §3 |
| `hypervolume_csi_node_events_total` | `reason` | events emitted (below) |
| `hypervolume_csi_scsi_free_slots`, `hypervolume_csi_volumes_attached`, `hypervolume_csi_volumes_max` | | the VM's SCSI capacity (last handshake) |
| `hypervolume_csi_pool_quota_bytes`, `hypervolume_csi_pool_used_virtual_bytes` | | the pool's quota (absent without one) and usage |
| `hypervolume_csi_agent_connections`, `hypervolume_csi_agent_waiting` | | the agent connection pool |

Useful alerts: `hypervolume_csi_ready == 0` for 10 minutes; `hypervolume_csi_storage_id_changed == 1`;
`hypervolume_csi_orphan_volumes > 0`; `hypervolume_csi_handshake_warnings > 0`; `hypervolume_csi_scsi_free_slots == 0`;
a rising rate of `hypervolume_csi_agent_request_duration_seconds_count{result!="ok"}`. The chart renders these as a
`PrometheusRule` (`metrics.prometheusRule.enabled`) and scrapes `/metrics` with a `PodMonitor`
(`metrics.podMonitor.enabled`), both only where the Prometheus Operator CRDs exist.

**Node events.** The driver emits Warning events on its own Node (namespace `default`, source `csi.hypervolume.io`),
at most one per condition per 30 minutes; the driver log has every finding too:

```bash
kubectl get events -n default --field-selector involvedObject.kind=Node,source=csi.hypervolume.io
```

| Reason | Meaning | Runbook |
|---|---|---|
| `OrphanedVolume` | a volume is attached to the node but nothing uses it (one event per volume) | §3 |
| `StorageIdChanged` | the node's storage ID changed since the driver started | §6 |
| `CheckpointWarning` | the node VM can take, or has, checkpoints | §1 step 4 table |
| `AgentWarning` | the agent reports another host with a different `cluster.json` or storage ID, Hyper-V on this node's host not answering (`hyperVUnavailable`), or this node VM saving at a host shutdown (`vmAutomaticStopSaves`) | the agent log (`& $agent logs --level wrn` on the host); `config validate` / `storage show` on each host; §11; §12 |
| `SelfCheckFailed` | the startup self-check failed (kubelet dir, propagation, host `/dev`) | §1 step 4 table; deploy README |
| `KubeletDirMismatch` | kubelet asked to stage or publish at a path outside the driver's kubelet directory: the chart's `kubeletDir` doesn't match kubelet's root directory (MicroK8s needs `-f values.microk8s.yaml`, k3s `-f values.k3s.yaml`); nothing is attached | `helm upgrade` with the right preset or `kubeletDir`; the DaemonSet rollout fixes it |
| `NoFreeScsiSlots` | the node VM has no free SCSI location: new volumes can't attach | add a SCSI controller to the VM |

One more reason goes on the **PVC**, not the Node (`kubectl describe pvc <pvc>`, in the PVC's namespace): `ExpansionRefused`, a
NodeExpand the agent refused for the pool's quota, per-volume cap or volume count, the CSV's free space, or a suspended
pool (§7). If the PV can't be read, it goes on the PV in `default` instead.

**Capacity tracking** (on by default: `csiDriver.storageCapacity`). Each node's provisioner publishes one
`CSIStorageCapacity` per StorageClass for its node's storage, refreshed every minute and owned by the node pod (a pod
replaced by a rollout takes its objects with it; the new pod publishes again):

```bash
kubectl -n "$NS" get csistoragecapacities -o custom-columns=NAME:.metadata.name,CLASS:.storageClassName,CAPACITY:.capacity,MAXVOLUME:.maximumVolumeSize,TOPOLOGY:.nodeTopology.matchLabels
```

`CAPACITY` is what the pool can still allocate (its quota left, and the CSV's space beyond `Capacity:ReservePercent`);
`MAXVOLUME` is the largest claim that schedules: 64 Ti with no quota (VHDXs are dynamic, so a claim may exceed the free
space while any space beyond the reserve is left), the quota left with one, **0 when nothing is left**. A pod whose new
claim doesn't fit stays Pending with `node(s) did not have enough free storage`: free space on the CSV, raise the
pool's quota (`pool set <name> --quota <GB>` on a host), or delete volumes. Turn it off with
`--set csiDriver.storageCapacity=false` (the CSIDriver field, the provisioner flags and the Role go together).

**More detail from the agent (Debug for an hour).** From any host, elevated: `& $agent logs level debug` turns on
Debug on every host; `--host <name>` limits it to one host, `--source HyperVolume.Agent.Leases` (a namespace or type) to
one component, `--for 4h` makes it last longer. It is stored in the shared `cluster.json` (`LogLevels`), so every agent
applies it within `Agent:ClusterConfigPollSeconds` without a restart, and Debug/Verbose expire after an hour on their
own. Watch with `& $agent logs tail --level dbg`; `& $agent logs level` shows what every host runs (and which hasn't
applied it yet); `& $agent logs level reset` (or `reset --all`) ends it early. Each change alters `cluster.json`, and
each host applies it on its next poll. A host counts as out of sync (the agent's "Cluster settings out of sync"
Warning, `configOutOfSync` in guests' handshakes, a support snapshot's PROBLEMS) only when it has run a different
`cluster.json` for longer than two polls (at least 60 s), so a change on its way raises nothing. A host's base level
stays `configure --log-level`.

**Volume health.** `NodeGetVolumeHealth` (CSI v1.14, alpha) reports per volume: `Inaccessible` `DeviceMissing` or
`FilesystemIoError`, `Degraded` `FilesystemReadOnly`, `StorageIdChanged` or `InCheckpointChain` (from local facts and
the last handshake, never a fresh agent call). Kubernetes may not call it yet; the driver logs each condition it
reports at Warning.

## 9. Uninstall
1. Delete every workload and PVC using `hypervolume-*` StorageClasses and wait until their PVs are gone
   (`kubectl get pv | grep csi.hypervolume.io` empty; deletes need the node plugin running).
2. Helm: `helm uninstall hypervolume-csi -n hypervolume-system`. It keeps the CSIDriver (`helm.sh/resource-policy:
   keep`); delete it with `kubectl delete csidriver csi.hypervolume.io` once no PV of the driver remains.
   Plain YAML: `kubectl delete -k deploy/kubernetes` (the node DaemonSet, the resizer and the CSIDriver; delete the
   CSIDriver last if PVs remain, since kubelet needs it to unmount them), (the StorageClasses too).
3. Volumes that were `Retain`ed or left behind remain as VHDX files on the CSV (`<VHDX root>\<pool folder>\*.vhdx`);
   delete those only through the agent (`deleteVolume`) or after confirming no VM has them attached.
4. `kubectl delete secret hypervolume-auth -n hypervolume-system` (if the namespace wasn't deleted with step 2; Helm never
   deletes it), and on
   the host `auth rotate-key --confirm --grace-minutes 0` if the cluster is gone for good.
5. Uninstalling the MSI removes the Microsoft Defender exclusion HyperVolume added (only that one, never an exclusion an
   administrator added; not during an upgrade). It keeps agent.json, `defender.json` and the logs in
   `%ProgramData%\HyperVolume`.

## 10. Collecting a support snapshot
When something needs the owner's (or a colleague's) eyes, collect every host's picture at once instead of piecemeal:

```powershell
& $agent support snapshot                 # on EVERY Hyper-V host (elevated); add --volume <pv name> [--pool <name>] for a named volume
& $agent support pack                     # then on any ONE host: one zip of every host's newest snapshot
```

`support snapshot` writes `<VhdRoot>\_support\<HOST>_<UTC>\` (or `%ProgramData%\HyperVolume\support\` when the root
can't be used, saying why in yellow; `--out <folder>` writes elsewhere: a folder only SYSTEM and Administrators can write
and own) and changes nothing else on the host. Ctrl+C stops it and leaves nothing behind. Inside:
`summary.txt` (one page, with a **Problems** list), `manifest.json` (each collector's status), the OS, hotfixes, hardware,
storage, network and time; Hyper-V and the VMs HyperVolume uses; the failover cluster; the agent service, install and
settings; the shared `cluster.json`, every host's status file, pools, key **metadata** and ACLs; `view\` (this host's
view of the root: `volumes.txt` to search, `held-by-this-host.txt`, `problems.txt`); recent event logs; and `logs.zip`.
One part failing or timing out never stops the rest (`summary.txt` lists which). It refuses to write to the CSV if that
would eat into `Capacity:ReservePercent`: use `--out`, `--log-days <n>` or `--no-logs`.

`support pack` writes `%ProgramData%\HyperVolume\support\packs\hypervolume-support_<UTC>.zip` (`--out <file>`
elsewhere, never on the CSV; `--host`, `--since` to choose) with `cross-host.txt` (every volume as each host saw it,
disagreements flagged: open it first for "pod can't mount pvc-X") and `held-by-host.txt`, and warns about live hosts
with no fresh snapshot. `support list` shows what's there; `support clean --older-than <days> --confirm` deletes old
snapshots and packs (nothing else).

**Pool keys are never included**: key files are never copied (only whether they exist, when they were created and
their permissions), secret-looking JSON properties are masked, and every file is scanned for every pool's key and any
hit replaced with `***pool-key***` (a WARNING, because a key in a log is a bug: report it). When the keys can't be
loaded (the root unavailable, `_keys` with the wrong permissions) it says so loudly and the files are **not** scanned:
search them yourself before sending. The snapshot does contain
host, VM, pool and cluster names, paths, IP addresses, account names and event text: `README.txt` in each snapshot
lists it all. The folders and the zip are readable by SYSTEM and Administrators only.

## 11. Hyper-V not answering (stuck VMMS)
Symptoms: the agent logs an Error "Hyper-V isn't answering: the VMs on this host can't be listed since …" (then a
Warning every 15 minutes while it lasts); node VMs on that host get a `hyperVUnavailable` handshake warning (an
`AgentWarning` Node event); pods on those nodes stay `ContainerCreating` (NodeStage answers `Unavailable` within
`Agent:HyperVTimeoutSeconds` + 5 s, about 35 s by default, and kubelet retries); `volume show` on any host prints "<host>'s agent
can't list its VMs since …" for that host's leases (from `_hosts\<host>.json`, `hyperVUnavailableSinceUtc`).

What the agent does: every Hyper-V call is bounded (`Agent:HyperVTimeoutSeconds`); while its VMs can't be listed it
**holds** exactly the leases its last good cycle held, plus any a request took since (renewed on their own timer,
whatever Hyper-V call is stuck; pinned ones stay pinned), and changes nothing else: no attach, detach, release or
clean-up. Running VMs keep their volumes, and no other host can take them.
After an agent restart during the outage it holds this host's own live leases from the lease files. There is no time
limit: the leases are freed only when Hyper-V answers again (normal rules resume, logged at Information) or a human acts.

Recover:
1. Restart VMMS on that host: `Restart-Service vmms` (running VMs keep running). The agent recovers on its next cycle.
   If it then logs an Error "N Hyper-V calls are still stuck; restart the agent to free them" (calls that never
   returned; the agent still probes Hyper-V every 5 minutes), restart the agent: `Restart-Service HyperVolumeAgent`.
2. A VM that must be freed while VMMS stays stuck: end that VM's worker process (it powers the VM off hard):
   ```powershell
   Get-CimInstance Win32_Process -Filter "Name='vmwp.exe'" | Where-Object CommandLine -match '<vm id>' | Invoke-CimMethod -MethodName Terminate
   ```
   then, if the agent still can't list the VMs, `& $agent volume release-lease --name <pv name> --confirm --force`
   (`--force` because Hyper-V can't confirm the VM is off; check it first).
   **Hyper-V starts that VM again by itself** as soon as VMMS answers: a VM whose worker quits unexpectedly is
   restarted by Hyper-V within a second (VMMS-Admin event 14070 "has quit unexpectedly"; verified 2026-12-04/05). So once VMMS answers, turn the VM off or remove the disk from it
   (`Stop-VM -TurnOff`, or `Remove-VMHardDiskDrive`) before anything else uses the volume; until then, don't attach it
   anywhere else by hand.

## 12. Saved node VMs
A saved VM's worker process has exited, so nothing locks its VHDX, but its memory (a mounted filesystem, a dirty cache)
still holds the volume's state: if another node wrote the disk, resuming the saved VM would corrupt it. So the agent
**pins** the leases of a saved VM (no expiry: `volume show` prints "held while the VM is saved: expires never"; the
lease file's `expiresUtc` is `9999-01-01T00:00:00Z`) for as long as it stays saved, whatever happens to the agent or
the host. A VM that is saving keeps its normal lease, renewed, until it is saved. Another node's NodeStage of such a
volume gets `volumeInUse` ("… while that VM is saved").

To free the volumes, on the VM's host:
- resume it (`Start-VM -Name <vm>`): its leases go back to the normal TTL; or
- discard its saved state (`Remove-VMSavedState -VMName <vm>`; `Stop-VM -Name <vm> -TurnOff` too): the VM is then off
  and the agent detaches its disks and releases the leases within `Reconciler:IntervalSeconds`.

Nothing frees a pinned lease automatically. When the saved VM was deleted, or its host is gone for good, release it
by hand (elevated, audited), from any host:

```powershell
& $agent volume release-lease --name <pv name> --confirm      # add --pool <name> for a non-default pool
```

It refuses while a VM on this host that isn't off has the disk (never overridable), and without `--force` when this
host's VMs can't be listed, when the lease's host is live (release it there), or when the failover cluster still has a
VM resource for that VM. It also refuses without `--force` when the failover cluster can't be asked or the lease host's status file exists but
can't be read. It deletes the lease only if it is still exactly what it checked.

A Warning "The lease on volume V is pinned for VM … by host X, which has had no live status since T" (from any host's
agent, once that has lasted an hour; `volume show` also gives that host's last heartbeat) means a pinned lease's host is down: if that host won't come back,
release the lease as above.

A saved VM can be quick-migrated (`Move-ClusterVirtualMachineRole … -MigrationType Quick`, or its role moved): the
lease stays pinned and follows it, and the destination's agent logs "is saved and now on this host: took over the lease
… from host X and kept it pinned" at its next cycle (verified on a failover cluster, 2026-12-13). A Warning from the
source host "pinned by this host for VM …, which has not been on this host for N min, and no other host has taken the
lease over" comes only after 2 minutes (`VolumeReconciler.PinnedOwnerGoneGrace`) with no takeover: the VM was deleted,
or its new host's agent isn't running. Check where the VM is before releasing anything.

**Host shutdown.** Hyper-V's default automatic stop action is Save, so a host reboot saves its node VMs. The agent pins
the leases of VMs with that action when Windows announces the shutdown (PRESHUTDOWN, at most 25 s, then the agent stops;
Windows allows a service up to 3 minutes by default), so their volumes stay held while the host is down, and it warns about such VMs (the agent log, the
`vmAutomaticStopSaves` handshake warning, `volume show`, the support snapshot). Prefer
`Set-VM -AutomaticStopAction ShutDown` on node VMs (with the VM off: drain, `Stop-VM`, `Set-VM`, `Start-VM`, uncordon):
they then shut down cleanly and their volumes are freed. Verified 2026-12-04: with Save, PRESHUTDOWN pinned every lease
in ~10 ms and the VMs were restored after boot, their leases back to the normal TTL on the agent's first cycle; with
ShutDown nothing was pinned and the leases (still live after a ~1 minute reboot) were renewed; a node drained before the
reboot had nothing left to pin.

**Timing.** Keep `Leases:TtlSeconds` − `Leases:RenewIntervalSeconds` above `Agent:HyperVTimeoutSeconds` + 5 s +
`Reconciler:IntervalSeconds` (the defaults 120 − 30 > 30 + 5 + 10); the agent warns at start and on a change when it
isn't.

## 13. Antivirus exclusion for the VHDX root
Hyper-V's automatic Defender exclusions skip `.vhdx`/`.avhdx` files in **real-time** scanning only: scheduled (quick,
full, custom) scans still read them, and HyperVolume's own files on the CSV (`.lease`, `_keys`, `_config`, `_hosts`) are
covered by neither. Microsoft also recommends excluding CSV storage on Hyper-V clusters. So the MSI adds a Microsoft
Defender Antivirus `ExclusionPath` for the VHDX root, which covers both kinds of scan. The agent service itself never
changes antivirus settings; only the `defender` command does (the MSI runs it).

```powershell
& $agent defender show      # Defender's mode, real-time protection, automatic exclusions; whether the root is excluded
                            # (exactly, or by a parent folder) and whether HyperVolume added the exclusion
& $agent defender add       # add it by hand (e.g. after installing with DEFENDEREXCLUSION=0, or after changing VHDROOT)
& $agent defender remove    # remove only the exclusions HyperVolume added (recorded in %ProgramData%\HyperVolume\defender.json)
```

All three need an elevated prompt. Exit codes: 0 ok (also when there is nothing to do), 1 failure, 2 usage.
- **Opt out at install:** `msiexec /i HyperVolume.Agent-<version>.msi VHDROOT="…" DEFENDEREXCLUSION=0 /qn`. Upgrades and
  repairs add it again unless they get `DEFENDEREXCLUSION=0` too.
- **Already excluded** (the root, or a parent folder such as the whole CSV): `add` changes and records nothing, so
  uninstall never removes an exclusion an administrator made.
- **Defender managed centrally** (Group Policy, Intune, Configuration Manager, Defender for Endpoint, tamper protection,
  local administrator merge turned off): `add` reports that Defender didn't take the exclusion (exit 1; the install still
  succeeds). Add the VHDX root to the exclusions in whatever manages Defender.
- **Another antivirus product** (Defender not installed, passive, side-by-side passive, EDR block mode, or the WinDefend
  service stopped): `show`/`add`/`remove` say so and change nothing (exit 0). Exclude the VHDX root from on-access and
  scheduled scanning in that product, and from any backup agent that opens files on the CSV.
- **Changed the VHDX root:** run `& $agent defender add` for the new one; `defender remove` removes the old and new
  exclusions HyperVolume added.
