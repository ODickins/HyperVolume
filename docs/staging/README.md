# HyperVolume

**A Kubernetes CSI driver for Hyper-V. Your PersistentVolumes are just VHDX files on the storage you already trust.**

> [!WARNING]
> HyperVolume is in early development and is **not production-ready**. Interfaces, settings and on-disk layout may change between releases. Test it on non-critical workloads, and always keep backups of your data. See the [licence](#licence) for the full disclaimer.

---

## Why this exists

I run Kubernetes on VMs in a Hyper-V failover cluster, backed by a fault-tolerant SAN. When it came to persistent storage, the options all felt wrong:

- **Replicated storage (Longhorn, Rook-Ceph and friends)** works, but it copies every volume two, three or more times across nodes, even though the SAN underneath is already redundant. You pay for the same data several times over.
- **Node-local volumes** avoid the duplication, but pin pods to a single node, so they can't move when you drain or lose a node.
- **The existing Hyper-V CSI drivers** I found work by remoting into the hosts over SSH or WinRM, which means distributing credentials and opening management access from the cluster to the hypervisors. Not what I'd call clean or easy.

Which led to a simple question: *why can't a PersistentVolume just be a VHDX file on the SAN?*

The SAN already gives you redundancy. Hyper-V already knows how to hot-attach a disk to a running VM. Cluster Shared Volumes already make those disks reachable from every host. All that was missing was the glue. So, with a lot of help from AI (Claude), I decided to build it.

## Goals

Installing HyperVolume should be close to one-click:

1. **Install the agent on each Hyper-V host.** A single MSI. Choose the folder where volumes will live, and that's it.
2. **Deploy the Helm chart to your cluster.**
3. **Create PVCs like you would with any other CSI provider.** Volumes are provisioned, attached, and follow your pods between nodes automatically.

The aim is for storage on your own Hyper-V cluster to feel as effortless as it does on GKE, AKS or EKS.

## How it works

```
 ┌─────────────────────────── Hyper-V host ───────────────────────────┐
 │                                                                     │
 │   ┌──────────────────────── k8s node VM (Linux) ─────────────┐      │
 │   │                                                           │      │
 │   │   Pod ──▶ PVC ──▶ HyperVolume CSI node plugin            │      │
 │   │                          │                                │      │
 │   └──────────────────────────┼────────────────────────────────┘      │
 │                              │  Hyper-V socket (vsock)              │
 │                              │  no network involved                 │
 │                              ▼                                       │
 │                   HyperVolume Agent (Windows service)                │
 │                              │                                       │
 │                              ▼                                       │
 │             Hyper-V: create VHDX, hot-attach to the VM               │
 │                              │                                       │
 └──────────────────────────────┼───────────────────────────────────────┘
                                ▼
            Cluster Shared Volume  ──  your SAN (already redundant)
```

- Each **PersistentVolume is a VHDX file** in a folder you choose on a Cluster Shared Volume.
- When a pod is scheduled, the **CSI node plugin** inside the VM asks the **agent on its own host** for the disk. The agent hot-attaches the VHDX to that VM's SCSI controller, and the node formats and mounts it.
- When the pod moves, the disk is detached from the old VM and attached to the new one. Because the VHDX lives on a CSV, any host in the cluster can attach it.
- Live migration just works: the disks travel with the VM, and the VM always talks to whichever host it's currently running on.

### Security model

The guest and host communicate over **Hyper-V sockets** (AF_VSOCK in the guest, AF_HYPERV on the host), not the network. That gives HyperVolume some useful properties:

- **No credentials in the cluster.** There is no WinRM, no SSH, and no service account password stored in a Kubernetes secret.
- **No network exposure.** The agent doesn't listen on any IP address.
- **Identity enforced by the hypervisor.** The agent learns which VM is calling from the socket itself, so a VM can only ever request disks for itself.
- **Scoped by design.** The agent only manages VHDX files inside its configured folder, and only acts on permitted VMs.
- **Pools keep clusters apart.** Each VM belongs to exactly one pool, and everything the agent does for it stays inside that pool's folder (see below).
- **Every pool has its own key.** Hypervisor identity proves *which VM* is calling, not *which process* inside it. See [Security](#security).

### Pools and volume files

A **pool** is the trust boundary: one pool per Kubernetes cluster. Every volume lives in its pool's subfolder of the VHDX root, and each file is named after its PersistentVolume:

```
C:\ClusterStorage\Volume1\hypervolume\
├── .hypervolume                      marker: proves the folder is the real, online volume; holds the storage ID
├── _config\cluster.json              shared settings for every host (see Configuration)
├── _hosts\<host>.json                each agent's status: applied settings, heartbeat
├── _default\                         the default pool
│   ├── pvc-0f3c2a9e-….vhdx           = kubectl get pv pvc-0f3c2a9e-…
│   └── pvc-0f3c2a9e-….lease          which VM currently holds the disk
└── prod-k3s\                         a named pool
    └── pvc-7d1b….vhdx
```

- **No configuration needed for one cluster.** VMs without a pool assignment land in the default pool, folder `_default`.
- **Folders and files starting with `_` are reserved** for HyperVolume. Leading underscores are stripped from pool names, so a pool can never collide with `_default`.
- **Pool names** are normalised: lowercase, `a-z`, `0-9` and `-`, up to 63 characters (`Prod-K3s` becomes `prod-k3s`).
- **Volume names** are the CSI volume names (`pvc-<uid>` with the default provisioner), validated and never altered, so what's on disk always matches `kubectl get pv`.

To put a cluster's nodes in their own pool, tag each node VM's **Notes** on the Hyper-V host:

```powershell
Set-VM -Name prod-k3s-node-1 -Notes "hypervolume:pool=prod-k3s"
# Keep existing notes:
$vm = Get-VM prod-k3s-node-2; Set-VM -VM $vm -Notes ($vm.Notes + "`nhypervolume:pool=prod-k3s")
```

Alternatively, map VM names to pools (and give pools quotas) in the shared `cluster.json` (see [Configuration](#configuration)):

```json
"Pools": {
  "Default": { "Enabled": true, "QuotaGB": null },
  "AllowImplicit": true,
  "Overrides": [ { "Name": "prod-k3s", "QuotaGB": 2000, "VmNamePatterns": [ "prod-k3s-*" ] } ]
}
```

A tag wins over a name pattern, which wins over the default pool. A VM with an invalid tag, or with two different tags, gets no pool and is refused. It never falls back to another pool, so a typo can't put a node in the wrong cluster.

> [!NOTE]
> Pools separate clusters from each other. Inside one pool, a compromised node could reach other volumes of the same pool, which matches Kubernetes' own model: a compromised node can already reach any volume the scheduler could place on it.

## Configuration

The agent reads two files:

| File | Where | What | When changes apply |
| --- | --- | --- | --- |
| `agent.json` | `C:\ProgramData\HyperVolume\` on **each host** | This host only: the VHDX root folder, the socket port, poll intervals, logging | After restarting the agent |
| `cluster.json` | `<VHDX root>\_config\` on the **shared CSV** | Everything the hosts must agree on: pools and quotas, leases, the reconciler, the capacity reserve; optionally the agents' log levels | Within about 30 seconds, on every host |

**Edit `cluster.json` once, on the CSV**, and every agent picks it up. You don't need to touch each host. The agent creates it with defaults on first start (or from the cluster settings an older `agent.json` still holds), so a default install needs no editing at all.

```json
{
  "schemaVersion": 1,
  "Pools": {
    "Default": { "Enabled": true, "QuotaGB": null },
    "AllowImplicit": true,
    "Overrides": [ { "Name": "prod-k3s", "QuotaGB": 2000, "VmNamePatterns": [ "prod-k3s-*" ] } ]
  },
  "Leases": { "TtlSeconds": 120, "RenewIntervalSeconds": 30 },
  "Reconciler": { "IntervalSeconds": 10, "AllowedVmNamePatterns": [ "*" ] },
  "Capacity": { "ReservePercent": 10 }
}
```

An optional `LogLevels` section raises or lowers the agents' log level for the whole cluster or one host, applied live and normally with an expiry; set it with `HyperVolume.Agent.exe logs level debug` (see the runbook, §8) rather than by hand.

Each pool (`Pools:Default` and every override) can also have `MaxVolumeGB` (the largest one volume may be), `MaxVolumes` (how many volumes it may hold), `Suspended` (`true` refuses new volumes and expansions, while attach, detach and delete still work) and a `Description`. Sizes are GiB of virtual (maximum) disk size; leave a key out, or set it to `null`, for no limit.

The easiest way to change pools is the agent's `pool` commands, run elevated on any host. They lock and validate the file, refuse a limit lower than what a pool already holds (unless `--force`), and warn when a pattern overlaps an earlier pool's:

```powershell
$agent = "C:\Program Files\HyperVolume\Agent\HyperVolume.Agent.exe"
& $agent pool list                                   # pools, limits, usage, patterns, key state
& $agent pool add uat-k3s --quota 500 --pattern "uat-k3s-*" --max-volume 100
& $agent pool set uat-k3s --max-volumes 50           # omit the name for the default pool
& $agent pool resolve --vm uat-k3s-node-1            # which pool a VM gets, and why
& $agent pool --help                                 # every verb (remove, add-pattern, remove-pattern, suspend/resume, ...)
```

They refuse a `cluster.json` that contains comments, because rewriting it would drop them. To edit the file by hand instead:

1. **Validate first.** Edit a copy and check it with the same rules the agent uses:
   ```powershell
   & "C:\Program Files\HyperVolume\Agent\HyperVolume.Agent.exe" config validate .\cluster.json
   ```
   It prints every problem and exits 0 only if the file is valid.
2. **Save atomically.** Copy the validated file over the original in one step (for example `Copy-Item .\cluster.json C:\ClusterStorage\Volume1\hypervolume\_config\cluster.json`) rather than editing it in place with an editor that writes in chunks.

An invalid file is never applied: each agent keeps its current settings, logs one Error listing every problem, and applies the file as soon as it's fixed. Each host also keeps a last-known-good copy (`C:\ProgramData\HyperVolume\cluster.lastgood.json`), so it can start with the right settings while the CSV is unreachable. With no valid settings at all, an agent answers only `ping` (everything else gets a retryable `notReady`) until a valid `cluster.json` appears.

Every agent records the settings it applied in `_hosts\<host>.json`. If a live host has applied a different version, the others log a warning and report `configOutOfSync` in the handshake.

## Security

### Per-pool keys

vsock isn't network-namespaced: any process in a node VM that can open an `AF_VSOCK` socket, an ordinary pod included, reaches the agent with that VM's identity. So every request needs two things:

1. **VM identity** (from the socket, enforced by Hyper-V) decides which pool the caller is in.
2. **That pool's key**, sent in the request's `authKey` field, proves the caller is one of that Kubernetes cluster's CSI pods.

Each pool's key lives in `<VhdRoot>\_keys\<pool folder>.json` (`<VhdRoot>\_keys\_default.json` for the default pool), created with the pool folder; `_keys` and every key file are readable only by SYSTEM and Administrators (their own ACLs, inheritance disabled). Keys aren't kept in the pool folders, because Hyper-V re-permissions a pool folder when it attaches a disk from it. A `_pool.json` left in a pool folder by an earlier build is ignored (the agent logs a warning once): run `auth init` for that pool, update the cluster's Secret, then delete the old file. If a pool's key file goes missing while the pool has volumes (or has had a key before), the agent does **not** make a new key on its own (that would lock the cluster out): it refuses the pool's requests and logs an error; restore the file, or run `auth init` and update the cluster's Secret. A key from one pool never works for a VM in another. Wrong or missing keys get an `unauthorized` reply saying which (`missingKey` or `invalidKey`), and a connection is closed after 3 failed requests. There is no per-VM lockout, so a pod without the key can't lock its node's CSI pods out: requests with the right key always work. Keys are compared in constant time and are never logged.

Each VM can hold at most 16 connections to its host's agent at once (`Agent:MaxConnectionsPerVm` in `agent.json`, 1–128; the host-wide limit is 128), and at most 4 of them without a request with a valid key in the last minute, so one node can't use up every connection on the host. When a limit is full, an idle connection without a recent valid key is closed to make room (but not one that has just opened and hasn't been read yet: then the new connection is refused), so pods without the key can't lock out the CSI pods on their node (or the host); a connection with a request in progress is never closed for this (a request without a valid key, `ping` included, stops counting as in progress once it has been answered, before its reply is sent). A connection is closed 30 seconds after it opened if it never sent a request with a valid key, a minute after its last one otherwise, after 30 seconds without any request, after 3 failed requests, and when a reply isn't taken within 30 seconds (or what is left of that lifetime).

### Onboarding a cluster

On any Hyper-V host that mounts the VHDX root, from an elevated prompt (`--pool` is optional; leave it out for the default pool: `--pool _default` and `--pool default` are refused):

```powershell
HyperVolume.Agent.exe auth init --pool prod-k3s       # creates the pool folder and its key if missing (never replaces a key)
HyperVolume.Agent.exe auth show-key --pool prod-k3s   # prints the key and how to create the Secret (logged: pool, host, user; never the key)
```

`show-key` refuses to print a key the agent wouldn't trust (its key file can be changed or is owned by someone other than SYSTEM/Administrators, or its ACL can't be read): it says why and how to fix it (fix the ACL, then rotate with `--grace-minutes 0`). `--force` prints it anyway, with a warning; don't put such a key into the Secret.

Then, in that Kubernetes cluster, create the Secret **without putting the key on a command line** (it would end up in shell history and the process list): save it to a file only you can read, create the Secret from the file, delete the file.

```bash
(umask 077; read -rs -p 'authKey: ' k; printf %s "$k" > authKey; unset k)   # paste the key; nothing is echoed
kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey
rm authKey
```

PowerShell: `$k = Read-Host 'authKey' -MaskInput; New-Item authKey -ItemType File -Force | Out-Null; icacls authKey /inheritance:r /grant:r "${env:USERNAME}:F" | Out-Null; Set-Content authKey $k -NoNewline; Remove-Variable k`, then the same `kubectl` command, then `Remove-Item authKey`.

The CSI controller and node pods of that cluster read the key from the `hypervolume-auth` Secret (key `authKey`).

### Rotating a key

```powershell
HyperVolume.Agent.exe auth rotate-key --pool prod-k3s --confirm --grace-minutes 60
```

Update the Secret the same way (file, not command line), replacing it in place: `kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey --dry-run=client -o yaml | kubectl apply -f -`.

The old key keeps working for the grace period (default 60 minutes) so you can update the Secret; after that only the new key is accepted. Every agent picks up the new key within a few seconds (30 at most), without a restart. The agent log names each VM that still uses the old key during the grace period, so you can see which nodes haven't picked up the new Secret. Rotating one pool doesn't affect any other. While a previous key is still in its grace period, `rotate-key` refuses to rotate again (it would drop that key at once) and tells you when the grace period ends; add `--force` if you really mean to.

### Listing pools

```powershell
HyperVolume.Agent.exe auth list   # every pool folder, when its key was created, whether a previous key is still in its grace period, and whether the key file's or the _keys folder's ACL is too open
```

It never prints keys. Every `auth` command needs an elevated prompt and an available VHDX root.

The agent checks the ACLs of every key file and of the `_keys` folder (at least every 30 seconds). If anyone other than SYSTEM and Administrators can change, delete or re-permission a key file, or owns it, or its ACL can't be read, the agent **doesn't trust that key**: the pool's requests are refused (`poolKeyUnavailable`) and the agent log says why. The same goes for **every** pool's key if anyone else owns `_keys`, can create, delete or re-permission files in it, or its ACL can't be read (the VHDX root usually lets every authenticated user create folders, so a `_keys` someone else made is never trusted). Restrict `_keys` and the file to SYSTEM and Administrators (owner included), then rotate the key **with no grace period** and update the Secret: `HyperVolume.Agent.exe auth rotate-key [--pool <name>] --confirm --grace-minutes 0` (add `--force` if a previous key is still in its grace period). Someone else may know the old key, and a grace period would keep it working; `rotate-key` refuses a grace period while the key file's ACL isn't restricted. Do the same for a key file others could read. A key file others can only read, or a `_keys` folder others can only list, is logged as an error and shown by `auth list`, but requests keep working. Pool folders aren't checked (Hyper-V adds its own entries to them).

### Testing connectivity

`ping` needs no key and returns only the protocol and agent versions (and `authRequired: true`), so you can still check the socket from a node:

```bash
echo '{"type":"ping"}' | socat -t 60 - VSOCK-CONNECT:2:54810
```

### Defence in depth

Run your workloads with the `RuntimeDefault` seccomp profile (the Pod Security Standards *baseline*/*restricted* levels). The key is the real control, but restricting which syscalls pods can make reduces what a compromised pod can try.

## Storage ID

Each VHDX root has a **storage ID**: a UUID stored in its `.hypervolume` marker, beside the data. The agent assigns it the first time it sees the root, and every host that mounts the same CSV reads the same ID. The CSI driver will use it as the topology key (`csi.hypervolume.io/storage`), so Kubernetes only schedules pods on nodes whose hosts can actually reach the volume.

```powershell
HyperVolume.Agent.exe storage show                     # ID, when it was created and by which host
HyperVolume.Agent.exe storage regenerate-id --confirm  # only for a copy of a root (see below)
```

> [!WARNING]
> If you copy a VHDX root (restore it from backup, replicate it, clone the CSV) and mount the copy alongside the original, both have the same storage ID. Run `storage regenerate-id --confirm` on the copy before using it. Never run two live roots with the same ID. Regenerating changes the topology of every volume on that root: PersistentVolumes created under the old ID won't schedule any more.

## Inspecting a volume

Why is a volume stuck, and who holds it? On any host (elevated):

```powershell
HyperVolume.Agent.exe volume show --name pvc-0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a            # default pool
HyperVolume.Agent.exe volume show --pool prod-k3s --name pvc-0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a
```

It prints the volume's size, its lease (which VM on which host, and when it expires), which VMs on this host have it attached, whether a checkpoint has chained it, and what to do: power off or detach on the right host, wait for the lease to expire, or merge a checkpoint. It never changes anything.

## Backups and checkpoints

Hyper-V checkpoints and HyperVolume don't mix. A checkpoint (including the temporary *recovery* checkpoint that host-level backup software such as Hornetsecurity VM Backup or Veeam takes) puts a differencing disk, `<name>_<GUID>.avhdx`, in front of every disk of the VM. From then on the VM writes to the `.avhdx`, and the volume's `.vhdx` is a read-only, out-of-date parent. Moving that `.vhdx` to another node, resizing it or deleting it would lose or corrupt data.

**Recommended setup for Kubernetes node VMs:**

1. **Turn checkpoints off** on every node VM:
   ```powershell
   Set-VM -Name k8s-node-1 -CheckpointType Disabled
   ```
2. **Exclude the node VMs from host-level backups** (or at least exclude the HyperVolume disks, if your backup product can exclude individual disks). Node VMs are cattle; rebuild them rather than restore them.
3. **Back up the data from inside Kubernetes**, for example with [Velero](https://velero.io/) file-system backup, so backups are application-aware and independent of where a volume happens to be attached.

**If a checkpoint happens anyway**, the agent detects it and plays safe:

- It recognises a volume attached through an `.avhdx` (walking the chain back to the volume's `.vhdx`) and `.avhdx` files beside a volume, even when no VM has them attached.
- Attach, detach, resize and delete of that volume are refused with `inCheckpointChain`, and attaching to a VM that has any checkpoint is refused with `vmHasCheckpoints`. Both are retryable: the CSI driver keeps retrying until the chain is gone.
- The VM keeps the volume's lease while it has the volume through a chain, so no other node can attach the stale `.vhdx`. A VM that is off keeps the disk attached (removing an `.avhdx` would lose its data), and the agent logs an Error every 10 minutes asking for a human.
- The agent **never removes, merges, deletes or modifies an `.avhdx`**. Nothing is lost.

Backup software normally merges its recovery checkpoint within minutes, and everything resumes on its own. If a chain gets stuck (a backup job crashed, someone took a manual checkpoint):

```powershell
Get-VMSnapshot -VMName k8s-node-1                      # what's there (recovery checkpoints included)
Remove-VMSnapshot -VMName k8s-node-1 -Name <name>      # deleting a checkpoint merges it into the parent
Get-VMHardDiskDrive -VMName k8s-node-1                 # the HyperVolume disks should point at <name>.vhdx again
```

If an `.avhdx` is left behind with no VM or checkpoint (the agent logs it as an orphan), merge it by hand with `Merge-VHD -Path <file>.avhdx -DestinationPath <name>.vhdx` while nothing has either file open, after checking that it really belongs to that volume. The agent logs an Information line when a volume is out of the chain, and normal handling resumes.

## Status

| Component | Status |
| --- | --- |
| Host agent (Windows service) | 🚧 In progress |
| MSI installer | 🚧 In progress |
| Hyper-V socket transport + handshake | 🚧 In progress |
| Disk create / attach / detach / resize / delete (agent) | 🚧 In progress |
| CSI driver (controller + node plugin) | ⏳ Planned |
| Helm chart | ⏳ Planned |
| Online volume expansion | ⏳ Planned |
| Snapshots | 💭 Under consideration |

### Trying the agent from a VM

Before the CSI driver exists, you can drive the agent by hand from a Linux node VM with `socat`:

```bash
read -rs -p 'authKey: ' K; echo                    # paste the key from 'auth show-key' (not echoed, not in shell history)
q() { echo "$1" | socat -t 60 - VSOCK-CONNECT:2:54810; }   # -t 60: wait for slow replies (create)
q '{"type":"ping"}'                                 # no key needed
q '{"type":"handshake","authKey":"'$K'"}'
q '{"type":"createVolume","authKey":"'$K'","name":"pvc-test","sizeBytes":2147483648}'
q '{"type":"attachVolume","authKey":"'$K'","name":"pvc-test"}'      # LUN in lsblk -S = controllerLocation
q '{"type":"getVolume","authKey":"'$K'","name":"pvc-test"}'         # lease, chain state and this VM's placement (read-only)
q '{"type":"resizeVolume","authKey":"'$K'","name":"pvc-test","sizeBytes":4294967296}'
q '{"type":"detachVolume","authKey":"'$K'","name":"pvc-test"}'
q '{"type":"deleteVolume","authKey":"'$K'","name":"pvc-test"}'      # only once detached
```

Add `"expectedStorageId":"<storage ID>"` (from the handshake's `storageId`) to any volume request to have the agent refuse it with `storageIdMismatch` if the host's VHDX root has a different storage ID.

Every request is idempotent and acts only on the calling VM and its own pool. Every request except `ping` needs the pool's key (see [Security](#security)).

## Requirements

These are the expected requirements and may be refined as development progresses.

**Hyper-V hosts**
- Windows Server 2016 or later with the Hyper-V role
- A failover cluster with Cluster Shared Volumes (for volumes that can move between hosts)

**Kubernetes nodes**
- Generation 2 Linux VMs running on those hosts
- The `hv_sock` kernel module available (included in most modern distributions)

## Installation (planned)

> Not available yet. This is how installation is intended to work.

**1. On each Hyper-V host**, run the MSI and choose the folder for volumes, or install silently:

```powershell
msiexec /i HyperVolume.Agent.msi VHDROOT="C:\ClusterStorage\Volume1\hypervolume" /qn
```

Use the same path on every host, so volumes resolve wherever a VM is running.

**2. On your cluster:**

```bash
helm install hypervolume <chart-repo>/hypervolume -n hypervolume --create-namespace
```

**3. Use it:**

```yaml
apiVersion: v1
kind: PersistentVolumeClaim
metadata:
  name: data
spec:
  accessModes: [ReadWriteOnce]
  storageClassName: hypervolume
  resources:
    requests:
      storage: 20Gi
```

## Building from source

Requires the .NET 11 SDK on Windows.

```powershell
./build.ps1
```

This runs the tests, publishes the agent and produces the MSI in `artifacts/msi/`.

## Contributing

Contributions are very welcome, whether that's code, testing on different Hyper-V and Kubernetes setups, documentation, or ideas. Open an issue to discuss a change, or send a pull request.

If you run Kubernetes on Hyper-V and have opinions about how storage should work, I'd love to hear them.

## Licence

HyperVolume is licensed under the [Apache License 2.0](LICENSE).

The software is provided **"as is", without warranty of any kind**. The authors and contributors accept no liability for data loss or any other damages arising from its use. Keep backups.
