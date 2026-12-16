# Evidence

Facts established on real hosts (or real CI runners) that the design and code rely on. Each entry says what was seen,
where, and what it changed. Test results themselves are in [test-progress.md](test-progress.md).

## Hyper-V and the host

### SCSI controller numbering (2026-12-03)
- Synthetic SCSI controllers have an **empty `Address`** in WMI. `Get-VMScsiController` numbers them in WMI's
  **enumeration order**.
- The first implementation sorted controllers by `InstanceID`, whose GUID part is random: on a VM with two controllers
  it **reversed controllers 0 and 1**, so new disks went to controller 1.
- Fixed (dc1b5ab): controller number = numeric `Address` if present, else enumeration order. Still to confirm on more
  hosts, e.g. after adding/removing controllers.

### Host → guest disk mapping
Verified with VM `K3S` (`9fb76e3e-96b6-475b-b29f-fc92db5d87a1`), `pvc-test-1.vhdx` on SCSI controller 0, location 2:
- Drive RASD InstanceID `Microsoft:9FB76E3E-…\160A801E-3AAD-4A5A-91A2-854B1EDE8044\0\2\D`; its controller is the
  `Microsoft:Hyper-V:Synthetic SCSI Controller` RASD whose InstanceID is the drive's without the last two segments.
- The controller's `VirtualSystemIdentifiers` (`{39163581-238B-4DDC-BFF0-8769639443FE}`) is the guest's **VMBus device
  GUID**: `/sys/bus/vmbus/devices/39163581-…` exists in the guest with class `{ba6163d9-04a1-4d29-b605-72e2ffb1dc7f}`
  (synthetic SCSI), and the disk is `0:0:0:2`. Controller location = SCSI LUN.
- The GUID inside the drive InstanceID is **not** guest-visible. `/dev/disk/by-path` names and SCSI host numbers depend
  on probe order and are never used.

### Disk identity (2026-12-03)
- Real sysfs capture committed as a test fixture
  (`tests/HyperVolume.Csi.Tests/Fixtures/sysfs-captured/hypervolume-sysfs-capture.tar.gz`).
- The VHDX's virtual disk ID appears in the guest as **VPD page 0x83, T10 designator `MSFT` + GUID**, the GUID in
  **mixed-endian** binary form. NAA designator and `wwid` carry only 12 of the 16 bytes. So `--disk-identity` defaults
  to `strict`, matching on the T10 designator.
- Storvsc addresses are `N:0:0:<lun>` (channel and target 0) on each controller.

### Hyper-V rewrites a pool folder's ACL on first attach (2026-12-03)
- After the first VHDX from a pool folder is attached, `icacls` on the folder shows `CREATOR OWNER:(OI)(CI)(IO)(F)`, a
  capability SID `S-1-15-3-1024-2268835264-3721307629-241982045-173645152-1490879176-104643441-2915960892-1612460704`
  with `(F)` and `(OI)(CI)(IO)(F)`, `NT VIRTUAL MACHINE\Virtual Machines:(R,WD,AD)` and `(CI)(IO)(GR,WD,AD)`.
- A key file in the pool folder then inherited full control for that SID; the key ACL check correctly called it unsafe
  and the pool locked itself out ~30 s after its first attach. Fix: keys live in `<VhdRoot>\_keys` (5c4fd92).
- The VHDX root inherits from the CSV root `BUILTIN\Users:(RX)` and `NT AUTHORITY\Authenticated Users:(M)`: any
  authenticated user can write under the root. This shaped the support-snapshot trust rules (planted files, junctions).
- `_keys` created by the service: only `SYSTEM:(OI)(CI)(F)` and `Administrators:(OI)(CI)(F)`, no inherited entries; key
  file after `auth init`: explicit `SYSTEM:(F)`, `Administrators:(F)`; `auth list` "ACL ok; key folder ACL ok".

### File locks on VHDX files (2026-12-04, owner)
- Running VM with a checkpoint: attaching its `.vhdx` to another VM on the same host fails, "used by another process".
- **Saved VM: attaching its `.vhdx` to another VM succeeded.** A Saved VM's worker process has exited, so nothing holds
  the file, while the VM's memory still holds a mounted filesystem. The lease is the only protection → plan 06 pins
  Saved VMs' leases.
- Not yet checked across two hosts on a CSV.
- A disk **can't be removed from a Saved VM**: `Remove-VMHardDiskDrive` fails "… because it is in a saved state"
  (2026-12-04). So the only ways to free a Saved VM's disk are resuming it, discarding its state (`Remove-VMSavedState`)
  or turning it off (`Stop-VM -TurnOff`): each makes the VM Off or Running, which the agent handles. `Save-VM` gives
  `EnabledState` 6.

### Lease behaviour under a partition and a power-off (2026-12-04)
- Leases are renewed by the host's agent whatever the guest's health: during a network partition the lease of the cut
  off VM was renewed (e.g. renewed 14:31:23, expiry +120 s) and the disk stayed attached to it only.
- `Stop-VM -TurnOff`: the reconciler removed the disk "because the VM is off" and released the lease at 14:33:23.6,
  about 3 s after the power-off.
- Agent log lines for the whole sequence (attach, detach on unstage, release, reconciler removal) are in the agent log
  of that day; key lines quoted in the test record.

### Stuck VMMS and the WMI timeout (2026-12-04, rc.2)
- With `vmms.exe` suspended (`NtSuspendProcess`), the first VM listing came back after exactly 30 s with Windows'
  own "Timed out" (`CimOperationOptions.Timeout` honoured), but a later listing hung past 35 s and the agent's guard
  had to abandon it. MI's timeout alone isn't enough: the guard (abandon + breaker) is needed.
- Running VMs, and I/O to their attached HyperVolume disks, are unaffected by a suspended VMMS.

### A killed worker process: the VM comes back by itself (2026-12-04)
- `Stop-Process -Force` on a running VM's `vmwp.exe` (admin) works. With VMMS suspended nothing changes in Hyper-V's
  view. As soon as VMMS was resumed, the VM was Off for a moment (the agent removed its HyperVolume disk "because the
  VM is off") and was then **started again by Hyper-V itself**: the guest booted within a second, with no `Start-VM`.
- So a VM "dead" through a worker crash comes back without anyone starting it. The agent's ordering made it boot
  without the disk this time; had it started first, it would have been Running with the disk and the agent would treat
  it as an ordinary running VM. Anyone using `release-lease --force` for such a VM should turn it off or detach the
  disk first (the command already says "make sure the old VM never resumes with it").
- **Confirmed 2026-12-05 with VMMS running:** this is Hyper-V's own recovery. VMMS-Admin logs event 14070 "Virtual
  machine '…' has quit unexpectedly" and starts the VM again within a second (OS booted a second later). Its disks stay
  attached in the configuration, so HyperVolume volumes are still attached when it comes back (the driver restaged
  with "already attached: True").

### A resumed Saved VM writes to its disks at once (2026-12-04, rc.2)
- A writer pod's VM was saved mid-write (line 49), kept saved ~5½ minutes, then resumed: it wrote lines 50–54 to
  the volume before its (already evicted) pod was removed. A Saved VM's disks must stay exclusively its own until it
  is resumed or turned off — the pinned lease.

- **Failover cluster, two hosts (2026-12-13, Windows Server 2025, CSV):** while a VM on one host has a VHDX attached,
  the other host's `Msvm_ImageManagementService.GetVirtualHardDiskSettingData` for it fails (job state 10, error
  32774, "Failed to open attachment … The process cannot access the file because it is being used by another
  process"), and so does `Add-VMHardDiskDrive` of the same file to a VM there (Hyper-V's cross-host lock). A plain
  shared read of the file (`FileAccess.Read`, `FileShare.ReadWrite`) still works from that host (the first 8 bytes
  read `vhdxfile`). The owning host reads the size fine. While the VM has the dynamic VHDX open, both VHDX headers
  carry a non-empty `LogGuid` (sequence numbers 18 and 19, same GUID, log 1 MiB at offset 1 MiB): Hyper-V keeps the
  metadata log active for as long as the disk is open, so a reader from another host must replay the log's active
  sequence, not refuse the file.
- Live migration of a clustered node VM moves the lease's `hostName` to the destination at the destination agent's
  next renewal (same VM, same generation); the guest's vsock connection to the source host's agent aborts at the
  switch-over (a `ConnectionSession` Warning there); a writer pod saw no pause over 2 s (2026-12-13)
- **Cross-host lock, more cases (2026-12-15, 7a2e862):** with the owning VM Running on a checkpoint (its volume on
  `pvc-…_<GUID>.avhdx`), the base `.vhdx` can't be attached on the other host either (0x80070020, "being used by
  another process"): the parent of a running VM's chain stays locked. With the owner's agent stopped and the lease
  lapsed (VM still Running), the attach on the other host is refused too ("Failed to open attachment … Cannot get
  information for attachment … being used by another process"): the lock follows the open disk, not the lease.
- **Checkpoint timing on slow storage:** `Checkpoint-VM` creates the `.avhdx` in the pool folder several seconds before
  Hyper-V's VM listing shows the drive on it (one 10 s reconcile cycle fell in between).
- **Drain on shutdown (Windows Server 2025, `DrainOnShutdown` 1):** `Restart-Computer` on a cluster node live-migrates
  its VMs and takes the CSV off that node (agent: root unavailable) **before** services get PRESHUTDOWN, so the agent's
  shutdown pinning finds nothing to pin in a cluster with drain on.
- **Host loss (owner VM host powered off):** the surviving node's CSV access paused for over 10 s while the CSV moved;
  the failover cluster restarted the VM on the survivor only after ~4 min (the VM resiliency period,
  `ResiliencyDefaultPeriod`, 240 s by default); it registered the VM there as Off for a moment before starting it, and
  `RemoveResourceSettings` on it then returned 32775 (invalid state). The VM booted with its disks still in its
  configuration; the guest's kubelet tried MountDevice before the HyperVolume node plugin had registered ("driver name
  … not found"), then staged normally. The xfs volume kept every line written up to ~1 s before the power cut, with no
  gap or repeat.
- **No junctions on a CSV:** `mklink /J` inside a folder on `C:\ClusterStorage\Volume1` fails with "Local NTFS
  volumes are required to complete the operation" (2026-12-15).
- **File Explorer and Administrators-only folders:** opening one unelevated and choosing "Continue" adds an explicit
  full-control entry for the signed-in account (seen on `%ProgramData%\HyperVolume\support`: `VDGL\oliver.dickins:(OI)(CI)(F)`,
  owner unchanged), after which HyperVolume (correctly) no longer trusts the folder.
- **Lease contention on a slow CSV:** with a busy iSCSI NAS, two agents touching the same lease file every cycle saw
  sharing violations for longer than 5 retries over ~0.5 s every one to two minutes (the original read path took an
  exclusive handle even to read).

## Kubernetes and the CSI driver

### Kestrel closes idle gRPC connections (2026-12-04)
- Kestrel Trace logs on k3s: each sidecar's long-lived connection got `is closing` → GOAWAY → FIN **exactly 130 s**
  after its last stream (Kestrel's default `Limits.KeepAliveTimeout`). The sidecar noticed on its next call and exited
  ("Lost connection to CSI driver, exiting"), so the first volume operation after a quiet spell restarted it.
- `Timeout.InfiniteTimeSpan` is stored as `TimeSpan.MaxValue`, and Kestrel's HTTP/2 idle check then closed the
  connection on the next heartbeat (~1 s after the last stream).
- Fix: 365 days. Re-test: connection kept across a 160 s gap (trace), 3 rounds with 150 s gaps, 0 restarts.

### kubelet and NodeExpandVolume error codes (2026-12-04)
- `OutOfRange` from NodeExpand: kubelet retries with back-off (PVC `NodeResizePending`).
- `FailedPrecondition` from NodeExpand: kubelet logs "Waiting for volume to be expandable on the node" and **stops
  retrying until the volume is mounted again** (pod restart). Conditions that clear by themselves (suspended pool,
  checkpoints, volume in use) therefore answer `Unavailable` at NodeExpand.
- kubelet records a refused NodeExpand only in its journal, not as an event → the driver posts `ExpansionRefused` on
  the PVC. Kubernetes' `describe` matches events on `involvedObject.namespace` too: an event without it never shows.

### No VolumeAttachments
- The driver has no ControllerPublish ("CSI driver does not support PUBLISH_UNPUBLISH_VOLUME, not watching
  VolumeAttachments"); attach happens in NodeStage through the agent. `kubectl get volumeattachments` shows nothing;
  `node.kubernetes.io/out-of-service` taints have no effect.

### Timings on the test cluster (k3s, one host)
- Create + attach + mkfs.xfs + mount (1 GiB): 6 s
- Online expansion 1 → 2 GiB: 58 s (mostly resizer and kubelet sync)
- Pod move between nodes: 32 s; PVC delete → PV gone: 33 s
- Partition: NotReady after ~40 s; eviction after the 30 s toleration used in the test (default 300 s)
- Power-off → replacement Running: 86 s, storage free after ~3 s

### Other guest facts (2026-12-03)
- `O_EXCL` open of a staged disk → `EBUSY` (`OSError: [Errno 16]`), also for a disk mounted only in the host namespace
- `blockdev --getsize64` = the VHDX virtual size exactly
- Targeted rescan `0 0 <lun>` brings a deleted device back (NodeUnstage recovery)
- multipathd and LVM active on the node: no holders on HyperVolume disks
- No `permission denied` in any sidecar log under the chart's RBAC
- k3s kubelet root is `/var/lib/kubelet` (no `--root-dir` change needed)
- kubeadm (v1.37.3) kubelet root is `/var/lib/kubelet` too; the chart's defaults work unchanged, and the node DaemonSet
  runs on the control-plane node as well (2026-12-05)
- kubeadm node lifecycle on this cluster: a powered-off node goes NotReady ~55 s after power-off; a kubelet restart
  between NodeUnpublish and NodeUnstage leaves the staging mount behind for good (the new kubelet doesn't reconstruct a
  volume whose pod directory is gone), while after a **reboot** kubelet does reconstruct and unstage an evicted pod's
  volume (2026-12-05)
- Windows Installer does not order two custom actions scheduled `After="CostFinalize"` the way they are written: a
  `SetProperty` copying a directory property ran before the `SetDirectory` that sets it, so it copied MSI's own
  resolution (`TARGETDIR\<Name>` = `C:\HyperVolume\`) (2026-12-05)
- With the agent pointed at a different root (new empty `cluster.json`, new `_default` key), the CSI drivers fail with
  `InvalidKey` and `/readyz` 503, create nothing, and recover by themselves within a minute once the agent is pointed
  back (they re-read the key file and retry) (2026-12-05)
- mkfs.ext4 of a 60 TiB dynamic VHDX with the pinned options takes ~35 s in a guest (4 TiB: < 1 s) (2026-12-05)
- A pod with `spec.nodeName` set bypasses the scheduler, so a WaitForFirstConsumer PVC is never given a selected node
  and stays Pending; pin test pods with a `kubernetes.io/hostname` nodeSelector instead (2026-12-05)

### MicroK8s (2026-12-16, MicroK8s 1.37.4 `1.37/stable` classic snap, Ubuntu 26.04, rc.8)
- Installing the snap creates a **symlink `/var/lib/kubelet` → `/var/snap/microk8s/common/var/lib/kubelet`**
  (`run-kubelite-with-args` checks for it), while kubelet runs with `--root-dir=${SNAP_COMMON}/var/lib/kubelet`. A
  hostPath of `/var/lib/kubelet` therefore reaches kubelet's real directory: the chart defaults passed the startup
  self-check (`pods/` and `plugins/` present, shared), but kubelet sent staging paths under `/var/snap/…`, which don't
  exist inside the container. NodeStage attached the disk, `mount` exited 32, the disk was detached, and kubelet retried
  in a loop. The driver now refuses any staging or target path outside `--kubelet-dir` before attaching.
- **`status.volumesInUse` stays empty** on every node, even with volumes staged and published: kubelet reports only
  attachable volumes there, and the CSIDriver has `attachRequired: false`. The orphan check no longer reads it.
- **The orphan check raised a false `OrphanedVolume`** 29 s after a pod delete: the readiness loop's handshake at
  08:44:43.2 still listed the volume, NodeUnstage unmounted and detached it at 08:44:43.98, and the check at 08:45:13
  used the cached handshake (not mounted, not locked, still "attached"). rc.9 confirmed candidates with a fresh
  handshake and **still** reported a volume detached 7 s earlier: the agent's handshake `attachedDisks` come from its
  inventory, refreshed every `Reconciler:IntervalSeconds` (10 s), not from a live listing. `getVolume` answers
  `attachedToCaller` from a live listing: with it the same race (unstage 5 s before the check, twice) reported nothing.
- A disk attached on the host by hand (`Add-VMHardDiskDrive`) was reported 1 min after the driver started
  (`OrphanedVolume`, `hypervolume_csi_orphan_volumes 1`).
- A VHDX with no PV (made by deleting a `Retain` PV) is removed through Kubernetes: a PV with reclaim `Delete`, the
  `pv.kubernetes.io/provisioned-by: csi.hypervolume.io` annotation and a `claimRef` to a claim that doesn't exist (any
  UID) is Released at once, and every node's provisioner calls DeleteVolume: one agent deletes it ("deleted"), the
  others answer "already gone" (rc.10). Runbook §3 "A VHDX with no PV".
- `sudo snap restart microk8s` restarts kubelet (kubelite) with volumes mounted: the pods keep running, and the new
  kubelet calls NodeStage again for each staged volume ("already staged").
- Timings (2 vCPU / 3 GB node VMs): a pod moved to another node was Ready 4 s after its delete; online expansion (both
  file systems) took ~75 s from the PVC patch to `FileSystemResizeSuccessful`; a node VM reboot took ~1 min 45 s until
  the pod ran again with its data (a short `FailedMount` "driver name … not found" until the registrar re-registered).

## Windows CI runner facts
- NTFS updates a file's **directory-listing size lazily** while another process holds it open for writing: the size
  from `EnumerateFiles` was **0** for a log file being written (Windows CI, 2026-12-04). The `logs` command sizes files
  from the open handle.
- Golden tests written on Linux failed on Windows when they pinned a hash of text with platform line endings or the
  Linux default settings path.
- A non-elevated `build.ps1` fails the key-file tests: key files are SYSTEM + Administrators only.
- The support snapshot's host collectors (OS, hardware, storage, network, time, .NET) return `ok` on `windows-2025`
  (smoke test); `MSFT_NetAdapter`'s `LinkSpeed`/`DriverVersion` are PowerShell-only properties, not CIM properties.
