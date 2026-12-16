# Test progress

Real-host and release testing for HyperVolume: what has been run, what passed, and what is still to do. Ticked items
were run and passed on the environment below unless a note says otherwise. Evidence collected along the way (exact
outputs, identifiers, timings) is in [evidence.md](evidence.md).

**Status: v0.1.0 released (2026-12-16)** from the rc.11 commit, after every required real-host test passed, and the
rc.11 → v0.1.0 upgrade passed on MicroK8s. Optional: the Kubernetes external storage e2e suite on k3s (it passed on
kubeadm). Deferred until requested (owner decisions, not release blockers): snapshots,
ReadWriteMany (OCFS2), the VHDX-without-PV report; MSI signing (owner, 2026-12-15).

**Test environment** (unless noted): one Hyper-V host `VDGL-CZC40479MP` (Windows Server, VHDX root
`C:\ClusterStorage\Volume1\HyperVolume` on a CSV), k3s v1.37.2+k3s1 on Ubuntu 26.04 (kernel 7.0) in two node VMs:
`setup` (control plane, VM "New Virtual Machine", ID `94daa7f0-…`) and `setup2` (agent, VM "Test VM 2", ID
`08b131d8-…`). Driver: release `0.1.0-rc.1` image or a `:dev` build of `csi-implementation` as noted.

**kubeadm environment** (from 2026-12-05, items marked *kubeadm*): the same host, agent `0.1.0-rc.4`; kubeadm v1.37.3,
containerd 2.2.2 (systemd cgroups), Calico v3.33.1 (pod CIDR 10.244.0.0/16) on Ubuntu 26.04.1 (kernel 7.0) in three
node VMs `kadm-cp` (control plane), `kadm-w1` and `kadm-w2`, one SCSI controller each; HyperVolume pool `kubeadm`
(pattern `kadm-*`, its own key); chart `0.1.0-rc.4` installed with Helm v4.3.2 and the chart defaults.

## 1. Install, registration and basic lifecycle (M1)
- [x] Agent installed by MSI; storage ID assigned; `_keys` created SYSTEM + Administrators only; `auth list` "ACL ok;
      key folder ACL ok" (2026-12-03)
- [x] Driver install (plain YAML, then Helm on k3s): startup self-check passed; vsock from the pod network namespace (no
      hostNetwork); node ID = VM ID; node label = storage ID; `max_volumes_per_node` 125 (2 SCSI controllers) / 61
      (1 controller); `/readyz` ok; no key fragments in any log
- [x] WaitForFirstConsumer PVC binds; PV node affinity = storage ID; disk at `0:0:0:2`; xfs made; disk identity confirmed
      (`vpd_pg83 t10`); staging and pod mounts both visible to `findmnt --task 1`
- [x] Pod moves to another node (same host), data intact
- [x] Deleting the PVC removes the VHDX (`_default` empty on the host)
- [x] A node removed from the cluster, then its volume deleted: the other node's provisioner deletes it
- [x] Helm on k3s: install; `helm upgrade` with a changed value rolls the DaemonSet with a staged volume kept mounted;
      uninstall keeps CSIDriver, namespace and Secret; reinstall adopts the CSIDriver
- [x] Alpine (musl) image, then Native AOT image (15.3 MB) on both nodes: self-check, agent ready, `/readyz`; existing
      volumes restaged by the new driver
- [x] In-house Kubernetes client: Node events (e.g. `OrphanedVolume`) posted with the correct Node UID
- [x] Helm on **kubeadm** (2026-12-05, rc.4): `helm install` with the chart defaults; startup self-check passed on
      `/var/lib/kubelet`; all three node pods 4/4, `/readyz` ok; CSINode node ID = VM ID, allocatable 61 (one
      controller); storage label on every node; VMs assigned to pool `kubeadm` by pattern and its key accepted. Smoke
      test: xfs and ext4 PVCs bound and mounted (w1, w2), grown online 1 → 2 GiB (filesystems grew), the xfs pod moved
      w1 → w2 with its data, namespace deleted and both PVs removed
- [x] M1 fault tests on kubeadm (2026-12-05, rc.4; the items below marked *kubeadm*; the checkpoint gate, hung guest and
      force-deleted pod/node are agent-side and stay covered by the k3s runs in §2)
- [x] *kubeadm* kubelet restarted mid-stage (`systemctl restart kubelet` on kadm-w1 0.5 s after "attached at … LUN 3"):
      pod Running, one staging and one pod mount, writer continuing
- [x] *kubeadm* kubelet restarted mid-unstage (the same restart landed between NodeUnpublish and NodeUnstage of another
      pod's volume): the new kubelet never unstaged it (kubelet loses a staged volume whose pod directory is gone; known,
      runbook §3). The orphan check reported it 1 min after the driver's start ("attached to this VM (SCSI 0:2) but
      nothing uses it"). Recovery without the host: a pod using the same claim on that node restaged it (data intact,
      "already attached") and kubelet unstaged it normally when that pod was deleted; the PVC then deleted cleanly
- [x] *kubeadm* **DaemonSet rollout during mkfs**: the w2 node pod deleted 0.2 s after "device /dev/sdc is blank; making
      ext4" (60 TiB ext4, ~35 s of mkfs): the old pod kept NodeStage open through mkfs (still running 1 s and 20 s after
      SIGTERM), returned success at 18:23:39 and exited; the new pod published; one staging and one pod mount, clean ext4.
      (A `rollout restart` 0.25 s after "making ext4" of a 4 TiB volume missed: mkfs finished before w2's pod was replaced)
- [x] *kubeadm* Guest reboot with the pod evicted (`systemctl reboot` in kadm-w1; the test pod tolerated NotReady for
      30 s only, so it was deleted): after boot kubelet reconstructed the volume, NodeUnpublish + NodeUnstage succeeded
      and the disk was detached; the PVC deleted cleanly
- [x] *kubeadm* **Agent stopped for 2½ minutes** (longer than the 120 s lease TTL; `Stop-Service` 18:36:01, `Start-Service`
      18:38:31) with writers on w1 (xfs) and w2 (ext4): writers never paused (counter files gapless); `/readyz` 503 on all
      three nodes 7–40 s after the stop (connect `ETIMEDOUT`, or "Lost the connection to the agent twice"); every driver
      "Connected to the agent … again" and ready 15–26 s after the start; both leases live again, same owner,
      generation 1, renewed at the agent's first cycles. Follow-up done on `rc4-followups`: the agent logged nothing
      when it renewed a lease that had expired (here lapsed ~60 s). Re-run on that build (stop 19:40:20, start
      19:42:51): "Renewed the lease on volume kubeadm/pvc-77bbbb08-… for VM kadm-w1 (…), which had lapsed for 46 s
      (expired at 19:42:05, last renewed at 19:40:05 by host VDGL-CZC40479MP): no agent renewed it in time …" at the
      first cycle; writer gapless
- [x] *kubeadm* **Powered off, three nodes** (`Stop-VM -TurnOff kadm-w2` 18:40:35, `Start-VM` 18:43:35): the agent removed both disks "because the VM is
      off" and released both leases at 18:40:42 (7 s, the next reconciler cycle; a check at +5 s still saw them); failover writer
      (Deployment, preferred w2) replaced on w1, Running 18:41:57 and continued from line 21 (old pod's last synced line
      20; no gaps or repeats), 82 s off → Running (node NotReady ~55 s + 30 s toleration); the w2-pinned writer stayed
      Pending, then restaged on w2 after `Start-VM` with a gapless counter; the old pods' Terminating copies went once
      w2 was back
- [x] *kubeadm* **Partitioned but still writing** (`Disconnect-VMNetworkAdapter kadm-w2` 19:16:08, reconnected 19:20:09;
      failover Deployment writer): NotReady 19:16:55, evicted 30 s later; the replacement on kadm-w1 refused
      `FailedPrecondition … volumeInUse … kadm-w2` on every retry for the whole partition; `volume show` at +2.5 min: lease
      live, renewed seconds before, attached only to kadm-w2 (Running); the old writer kept writing until reconnect
      (line 282 at 19:20:09); after reconnect kubelet on w2 stopped it (~19:20:44), and the replacement was Running on w1
      19:21:34 (kubelet back-off) continuing from line 315; counter file: two writers only (1, 315), no gaps, repeats or
      interleaving
- [x] **Live migration of a node VM between two hosts on the same CSV** — PASS on rc.6 (2026-12-13, failover cluster,
      k3s v1.37.3+k3s1): `writer` (xfs, 2 GiB, appends a numbered line + `sync` every second) on k3s-w2;
      `Move-ClusterVirtualMachineRole -Name k3s-w2 -Node TEST-NODE1 -MigrationType Live` → VM Running on TEST-NODE1, the
      pod kept running (no restart), no gap in the numbering and no pause over 2 s; the lease moved with the VM:
      "VM k3s-w2 … on host TEST-NODE1, live … renewed 18:17:42Z, generation 1" (same VM, same generation). TEST-NODE2
      logged the guest's vsock connection aborting at the switch-over (`ConnectionSession` Warning, 18:17:35). Found:
      §8e size unreadable from the other host

## 1b. MicroK8s (Ubuntu snap; kubelet root `/var/snap/microk8s/common/var/lib/kubelet`)
MicroK8s keeps kubelet's `pods/`, `plugins/` and `plugins_registry/` under the snap's directory, so every kubelet host
path moves (chart preset `values.microk8s.yaml`; `test/chart/check-chart.sh` checks the render has none left at
`/var/lib/kubelet`). Environment to record when run: snap channel (≥ 1.35), node VMs, pool (own key).

**Run 2026-12-16 on rc.8:** MicroK8s 1.37.4 (`1.37/stable`, classic), Ubuntu 26.04.1 (kernel 7.0.0-48), four node VMs
kadm-cp (control plane, also runs pods), kadm-w1, kadm-w2 (2 vCPU, 3 GB) and kadm-w3-g1 (12 vCPU) on one Hyper-V host,
storage a1417ca3-…, pool `kubeadm` (own key, pattern `kadm-*`); chart `oci://ghcr.io/odickins/charts/hypervolume-csi`
0.1.0-rc.8 with `-f values.microk8s.yaml`. The two failures led to fixes in rc.9 and rc.10, re-run below (all nine pass).
**Later runs (2026-12-16):** each rc installed over the previous (host MSI uninstalled first, same ProductVersion;
`microk8s helm upgrade` for the driver): rc.9 (capacity tracking, kubelet path check), rc.10 (orphan check confirmed
with `getVolume`), **rc.11** (protocol version check): all four node pods 4/4 on `0.1.0-rc.11`, `/readyz` ok and "The
agent is ready" on every node (the protocol check accepted the rc.11 agent), 8 `CSIStorageCapacity` objects (64Ti),
an xfs and an ext4 claim provisioned, mounted (`/dev/sdb`, `/dev/sdc` on kadm-w3-g1), written and deleted (0 PVs
left), no Warning or Error in any driver log.
- [x] Driver install with `microk8s helm … -f values.microk8s.yaml`: startup self-check passes (kubelet dir is a shared
      mount with `pods/` and `plugins/`); the registrar registers (`microk8s kubectl get csinode` shows the driver, node
      ID = VM ID, topology key); `/readyz` ok. PASS: "Startup self-check passed:
      /var/snap/microk8s/common/var/lib/kubelet is shared and kubelet's"; every node's CSINode with node ID = its VM ID,
      `csi.hypervolume.io/storage`, 61 slots (63 on the 12-vCPU VM); `/readyz` ok on all four
- [x] Negative: the chart defaults (`kubeletDir: /var/lib/kubelet`) on MicroK8s: the self-check refuses (not ready +
      Node event), so a wrong preset is visible at once, not a stuck NodeStage. **FAILED on rc.8** (MicroK8s' symlink
      `/var/lib/kubelet` → the snap's kubelet dir let the self-check pass; NodeStage looped attach → `mount` exit 32 →
      detach). **PASS on rc.9 code (2026-12-16)** with the kubelet path check: NodeStage `FailedPrecondition` "kubelet's
      staging_target_path /var/snap/… isn't under the driver's kubelet directory", no attach (no attach log line, no disk
      on kadm-w2), node pod 3/4 (`/readyz` 503), one Error, one `KubeletDirMismatch` Node event; preset restored → 4/4
- [x] WaitForFirstConsumer PVC (xfs, then ext4) binds; staging and pod mounts appear under the snap's kubelet dir in
      `findmnt --task 1`; the pod writes and reads. PASS: both bound (2Gi); `…/plugins/kubernetes.io/csi/csi.hypervolume.io/<hash>/globalmount`
      and `…/pods/<uid>/volumes/kubernetes.io~csi/<pv>/mount` under `/var/snap/microk8s/common/var/lib/kubelet`, shared
- [x] Pod moves to another node, data intact; PVC delete removes the VHDX. PASS: xfs pod kadm-w1 → kadm-w3-g1, Ready
      4 s after the delete, the first 14 lines' md5 unchanged, nothing left mounted or attached on kadm-w1; both PVCs
      deleted → "DeleteVolume …: deleted" (other nodes' provisioners "already gone"); `volume list` on the host shows
      neither `.vhdx`
- [x] Online expand (xfs and ext4) grows the filesystem in the running pod. PASS: 2Gi → 4Gi, ~75 s, `df` 3.9 GiB in both
      pods, writers never stopped
- [x] DaemonSet rollout (`helm upgrade` with a changed value) with a staged volume: stays mounted, pod keeps I/O
      (Bidirectional propagation under `/var/snap`). PASS: `node.podAnnotations` change, all four node pods replaced,
      no gap in either writer's 1 s ticks, new drivers "1 managed disk(s) attached"
- [x] `sudo snap restart microk8s` (kubelet restart) with a mounted volume: the pod keeps running; after it, unstage and
      re-stage work (kubelet reconstruction under the snap's kubelet dir). PASS on kadm-w2: no tick gap, kubelet's new
      NodeStage "already staged"; pod deleted and recreated on kadm-w2: unpublished, unstaged, attached, staged, published
- [x] Node VM reboot with a mounted volume: the pod comes back with its data. PASS: kadm-w2 rebooted, pod running again
      after ~1 min 45 s ("already attached: True", identity confirmed), all files present
- [x] Orphan check names the volume by kubelet's `volumesInUse` (`kubernetes.io/csi/csi.hypervolume.io^…`) as on kubeadm.
      **Premise wrong:** `volumesInUse` is always empty (`attachRequired: false`; kubelet lists only attachable volumes),
      so it never named anything, on kubeadm either; the check dropped it (rc.9). **False orphans:** rc.8 (cached
      handshake) reported the xfs volume 29 s after its pod was deleted; rc.9 (confirmed by a fresh handshake) still
      reported `pvc-6b137ccc-…` 7 s after its unstage (a handshake's `attachedDisks` come from the agent's inventory).
      **PASS with the `getVolume` confirmation** (test image `orphanfix` from branch `fix/orphan-live-confirm`, for
      rc.10): the same race twice (pod deleted 52 s after the driver start, unstage 5 s before the first check) → Debug
      "no longer attached to this VM; not an orphan", gauge 0, no event; a disk attached by hand to kadm-w1
      (`Add-VMHardDiskDrive`) → Warning + `OrphanedVolume` (SCSI 0:2) at the first check, gauge 1

## 1c. Two-host failover cluster, k3s (rc.6, 2026-12-13)
Hyper-V hosts TEST-NODE1/TEST-NODE2 (Windows Server 2025, cluster `test-cluster1`, CSV `C:\ClusterStorage\Volume1`, agent
0.1.0-rc.6 MSI on both); k3s v1.37.3+k3s1 on Ubuntu 26.04.1 (kernel 7.0.0-48, `hv_sock` in the base modules): k3s-cp1
(server, tainted `CriticalAddonsOnly=true:NoExecute`), k3s-w1 (TEST-NODE1), k3s-w2 (TEST-NODE2), clustered VM roles,
stop action ShutDown, checkpoints disabled; pool `k3s` (pattern `k3s-*`), chart 0.1.0-rc.6 with defaults.
- [x] **Install and lifecycle** — PASS: every node pod 4/4 Ready within 60 s (k3s-cp1 too: the node DaemonSet tolerates
      every taint), resizer 2/2; xfs PVC bound and the writer Running on k3s-w1 6 s after apply (created 18:11:53,
      attached SCSI 0:2 18:11:54); online grow 1 → 2 GiB (resized 18:13:26, `df` 1.9G, writer uninterrupted)
- [x] **Move between nodes on different hosts** — PASS: nodeSelector k3s-w1 → k3s-w2 (TEST-NODE1 → TEST-NODE2):
      detached + lease released on TEST-NODE1 18:14:54.7, attached on TEST-NODE2 18:14:55.7; log lines 1…175 with no gap,
      the only pause 6 s (old pod's last line 18:14:53, new pod's first 18:14:59)

## 2. Faults (M1 §5, M2 §5)
- [x] kubelet restarted mid-stage: pod Running, data intact, one staging and one pod mount
- [x] Driver stopped between `device/delete` and `detachVolume` (manual variant): retry rescanned the LUN, removed the
      device, detached; lease released
- [x] Agent service stopped: guest connect gets `ETIMEDOUT`; NodeStage `Unavailable` before any attach; `/readyz` 503;
      recovers when the agent is back
- [x] Checkpoint between NodeStage attempts: NodeStage `Aborted` `vmHasCheckpoints`, nothing attached; `CheckpointWarning`
      Node events
- [x] VM Off (single node): reconciler detached the disk "because the VM is off" and released the lease (~25 s); after
      `Start-VM`, kubelet re-staged it
- [x] Interrupted mkfs (VM powered off from inside during `making xfs`): detached and released; runbook recovery for the
      half-made xfs (`inprogress`) works
- [x] Storage-ID change (root recreated): relabel + stale staging-dir clean-up procedure, run twice (2026-12-03, 2026-12-04)
- [x] **Partitioned but still writing** (2026-12-04, dev agent at the plan 04 build, `:dev` driver): `Disconnect-VMNetworkAdapter`
      on Test VM 2 → NotReady 40 s later, evicted 30 s after that; the replacement on `setup` was refused `volumeInUse`
      the whole time, including after the old pod was force-deleted; the lease stayed live and renewed from the host;
      Hyper-V showed the disk only on Test VM 2; the old writer kept writing every second until 2 s after reconnect;
      handover 32 s; counter file 1..N with no gaps, duplicates, backwards time or interleaving
- [x] **Force-deleted pod during the partition**: replacement still refused (8 retries)
- [x] **Powered off, two nodes** (2026-12-04): `Stop-VM -TurnOff` → disk removed and lease released ~3 s later; replacement
      attached once, at its first NodeStage, and resumed from the last fsync'd value; power-off → Running 86 s (almost
      all Kubernetes node detection + toleration); on `setup2`'s return its NodeUnpublish/NodeUnstage succeeded without
      touching the disk now on `setup`
- [x] **Force-deleted node (`kubectl delete node`) during a partition** — PASS on rc.3 (2026-12-05): `part-writer` on `setup2`;
      `Disconnect-VMNetworkAdapter` 07:02:34, `kubectl delete node setup2` 07:02:46 → its pod was garbage-collected and the
      replacement on `setup` refused on every retry: "volumeInUse: … is attached to VM Test VM 2 on this host" (the
      partitioned VM kept running and its agent kept the lease); `Stop-VM -TurnOff` 07:04:15 → disk removed and lease
      released 07:04:20, replacement Running and continued from line 114 (old pod's last synced line 113); network
      reconnected + `Start-VM` → `setup2` re-registered by itself (Ready), CSINode with the driver, its VM ID and
      allocatable 62, topology label `csi.hypervolume.io/storage` restored
- [x] **Hung guest** — PASS on 0.1.1-upgradetest (2026-12-04): a Deployment writer (30 s not-ready/unreachable
      tolerations) on `setup2`; `kernel.panic=0` and `sysrq c` at 21:51:02: Hyper-V kept the VM Running (heartbeat
      `LostCommunication`); NotReady 21:51:43; evicted 21:52:08; the replacement on `setup` was refused on every retry
      with `FailedPrecondition` "volumeInUse: … is attached to VM Test VM 2 on this host" for 1 minute, lease renewed
      throughout (generation 1); `volume show`: "in use here by Test VM 2 (Running)", advice power off / detach.
      `Stop-VM -TurnOff` 21:53:07 → disk removed and lease released 21:53:10.1, attached to `setup` 21:53:10.7,
      replacement Running 21:53:15 and continued from line 21 (the old writer's last line) with 22. Nothing forced
      the disk off the hung VM: freeing it took the human decision
- [x] **Guest reboot** — PASS on 0.1.1-upgradetest (2026-12-04): a marker written and synced to `rc1-test`'s volume,
      then `systemctl reboot` in `setup2` at 21:54:29; the VM never went Off, so the disk stayed attached at the host
      and its lease held; after boot one `FailedMount` while the driver wasn't registered yet, then the driver
      (21:56:09) staged with "already attached: True" at the same LUN 2, published, and the pod (restart 3, 21:56:11)
      read the marker. Also: after the hung-guest power-off, `Start-VM` brought `setup2` Ready in < 1 min and
      `rc1-test` was restaged (re-attached) by itself
- [x] **VM Off with a StatefulSet pod** — PASS on rc.3 (2026-12-05): `sts-writer-0` (StatefulSet, volumeClaimTemplate) on
      `setup2`; `Stop-VM -TurnOff` 06:54:04 → the agent removed the disk and released the lease 06:54:10; the node went
      NotReady and the pod stayed `Terminating` with no replacement (a StatefulSet never replaces a pod on an unreachable
      node by itself); `kubectl taint node setup2 node.kubernetes.io/out-of-service=nodeshutdown:NoExecute` 06:56:03 →
      the pod was force-deleted, recreated on `setup`, attached and Running ~20 s later, continued from line 27 (the old
      pod's last synced line). The taint matters only for deleting the pod (no VolumeAttachments to clean up)
- [x] Host failure (failover cluster): done 2026-12-15 (see §8b Host loss). **Transient CSV error** — PASS on 7c295fc
      (2026-12-15): `Move-ClusterSharedVolume` of "Cluster Disk 1" TEST-NODE1 → TEST-NODE2 at 19:38:54 and back at 19:39:56
      with the writer on k3s-w1 (TEST-NODE2): the 2 s watch loop never missed a line, no Warning in either agent's log,
      lease and attachment unchanged, volume gapless (162980 lines). (DaemonSet rollout during mkfs, agent stopped for 2
      minutes and Gen1 / no SCSI controller: done on kubeadm)
- [x] *kubeadm* **Gen1 VM, with and without a SCSI controller** (2026-12-05, `kadm-w3-g1`, OS disk on IDE): with Hyper-V
      Manager's default SCSI controller it registered with allocatable **63** (all 64 locations free, headroom 1; Gen2
      nodes show 61). Controller removed (VM off, `Remove-VMScsiController`): the driver refused NodeGetInfo ("no free
      SCSI slots on this VM (0 usable, headroom 1); add a SCSI controller", `Unavailable`), kubelet's plugin registration
      failed so the registrar container restarted in a loop (pod 2/4) and CSINode listed no driver; `NoFreeScsiSlots`
      Node event ("0 SCSI controller(s) … Add a SCSI controller to the VM"); a pod pinned there with a new PVC stayed
      Pending and nothing was provisioned (no PV, no VHDX). Controller added back (VM off): the driver registered (63)
      and the waiting pod provisioned, attached at **LUN 0**, formatted and started by itself. The agent never added a
      controller. That node pod's `/readyz` said `ok` throughout (agent reachable; only registration failed): fixed on
      `rc4-followups`, `/readyz` now fails with `node registration: NodeGetInfo refuses it: …`. **Verified** with a local
      `:readyz-dev` image (7bff829, imported into each node's containerd): controller removed → `/readyz` 503 "node
      registration: NodeGetInfo refuses it: no free SCSI slots on this VM (0 usable, headroom 1); add a SCSI
      controller" and the driver container not Ready; controller added back → 4/4 Ready, `/readyz` ok, allocatable 63
- [x] **Device removed under a staged volume** — PASS on rc.3 (2026-12-05): `Remove-VMHardDiskDrive` of `pin-writer`'s disk
      from New Virtual Machine at 06:21:27; the guest logged the device gone ("Synchronize Cache failed: DID_NO_CONNECT")
      and the writer got `Input/output error`; the agent released the lease at 06:21:30 ("owner VM … is on this host but
      doesn't have the disk attached"). Kubernetes saw nothing: the pod stayed `Running` with no event (kubelet asks for
      volume health only with the alpha CSIVolumeHealth gate, off on k3s). Pod deleted 06:22:13 → NodeUnpublish and
      NodeUnstage succeeded 06:22:18 with the device gone, replacement Running on `setup2` 06:22:21 and continued from
      line 308: every line synced before the removal (307) was on the volume. (driver-side event: not wanted, owner
      decision 2026-12-05; see `NodeGetVolumeHealth` below)
- [x] **SCSI slots full (`noFreeSlot`)** — PASS on rc.3 (2026-12-05): 62 dummy 8 MB disks (outside the root) filled Test VM 2's
      64 locations; a new pod on `setup2` got `ResourceExhausted … noFreeSlot: VM Test VM 2 has no free SCSI location: 1
      controller(s), 64 device(s) attached. The agent never adds controllers; detach a disk or add a SCSI controller…`,
      kubelet kept retrying; `NoFreeScsiSlots` Node event; nothing left behind (no lease, no empty drive, still 64
      drives). One slot freed 06:25:47 → the next retry attached at SCSI 0:63 (LUN 63) and the pod started. Follow-up:
      the agent logs nothing for a `noFreeSlot` refusal (only the Created line); add a throttled Warning per VM

## 3. Hyper-V file-lock safety net
- [x] Same host, Running VM with a checkpoint: its `.vhdx` can't be attached to another VM ("used by another process")
- [x] Same host, **Saved** VM: its `.vhdx` **was** attached to another VM without error (no lock) — the hole plan 06's
      pinned leases close
- [x] **Across two hosts on the CSV, Running VM** — PASS on rc.6 (2026-12-13): the `writer` volume attached to k3s-w2
      (Running, TEST-NODE2); `Add-VMHardDiskDrive -VMName k3s-w1 -ControllerType SCSI -Path <its .vhdx>` on TEST-NODE1
      → "Failed to open attachment … The process cannot access the file because it is being used by another process."
- [x] **Across two hosts on the CSV, Saved VM** — 2026-12-13: with k3s-w2 Saved on TEST-NODE2, `Add-VMHardDiskDrive
      -VMName k3s-w1 -ControllerType SCSI -Path <writer .vhdx>` on TEST-NODE1 **succeeded** (attached at SCSI 0:2, removed
      again at once): Hyper-V holds no lock on a saved VM's disk across hosts either, so the pinned lease is the only
      guard (it refused the CSI path, see §8)
- [x] **Across two hosts on the CSV: with a checkpoint on host A's VM** — PASS on 7a2e862 (2026-12-15): k3s-w1
      (Running, TEST-NODE1) given a Standard checkpoint (`Set-VM -CheckpointType Standard`, `Checkpoint-VM` 18:02;
      the writer's volume then ran on `pvc-…_2ED9EB3C-….avhdx`, `volume list` "k3s-w1 (Running) via checkpoints");
      `Add-VMHardDiskDrive -VMName k3s-w2 … -Path <base .vhdx>` on TEST-NODE2 → "failed to open because of error: 'The
      process cannot access the file because it is being used by another process.' (0x80070020)": the parent of a running
      VM's chain is locked across hosts too. Merged (`Remove-VMCheckpoint`), back on the `.vhdx`, checkpoints disabled
      again. Log noise found (fixed on `rc7-followups`, see §8e): a false "stale parent" Error on TEST-NODE1 in the window
      before the VM switched to the `.avhdx`, and chain Warnings on TEST-NODE2, which can never read the other host's chain

## 4. Release v0.1.0-rc.1 (2026-12-03/04)
- [x] Release workflow green; image, chart (OCI) and `SHA256SUMS` signatures verified with cosign against the
      `release.yml@refs/tags/v0.1.0-rc.1` identity; SBOM and SLSA provenance attestations verified; all assets match
      `SHA256SUMS`; GHCR packages public
- [x] Clean install of the published chart on k3s; pods run the signed digest
- [x] rc.1 lifecycle: create/attach/xfs in 6 s, write, online expand 1 → 2 GiB, move `setup` → `setup2` with checksum
      intact, delete
- [x] rc.1 MSI installed on the host (then replaced by dev builds for later tests)
- [x] **v0.1.0-rc.2** (2026-12-04): release run green (one MSI-job re-run after a runner-side timeout in the support
      smoke test); `SHA256SUMS`, image (`sha256:1ae68c99…`), chart signatures and SBOM/provenance attestations verified;
      all assets match; packages public
- [x] rc.2 from scratch (root recreated, new storage ID `a1417ca3-…`, chart from GHCR, Secret from a file): pods run the
      signed digest; both nodes ready; `vmAutomaticStopSaves` `AgentWarning` Node events for both Save-action VMs
- [x] rc.2 lifecycle: create/attach/xfs 3 s, write, online expand 1 → 2 GiB (93 s), move `setup` → `setup2` in 4 s
      with checksum intact, delete (PV gone in 4 s); 0 container restarts (rc.1: move 32 s, delete 33 s, provisioner
      restarts)
- [x] rc.2 MSI: icon in Add/Remove Programs

## 5. Bugs found on the real host and fixed (each re-tested)
- [x] Pool keys locked out by Hyper-V's pool-folder ACL → keys moved to `_keys` (5c4fd92)
- [x] SCSI controllers numbered by a random GUID → WMI enumeration order (dc1b5ab)
- [x] csi-provisioner restarting ("Lost connection to CSI driver"): Kestrel 130 s idle timeout; `InfiniteTimeSpan` made it
      worse (closed after ~1 s); fixed with 365 days (6a34130). Re-test: 3 rounds with 150 s idle gaps, 0 restarts
- [x] Expansion stuck after a refusal: NodeExpand `FailedPrecondition` makes kubelet stop retrying until the pod restarts
      → `Unavailable` for conditions that clear by themselves (acb9a0f). Re-test: suspend, expand (retried), resume →
      grown with no pod restart
- [x] No reason shown for a refused expansion → `ExpansionRefused` event on the PVC (f0cdac6); first version missed
      `involvedObject.namespace` so `kubectl describe pvc` hid it; re-tested after the fix
- [x] `build.ps1` failing 164 tests when not elevated → refuses to run unelevated (ae45b3b)

## 6. Pool command line and limits (dev agent, 2026-12-04)
- [x] `pool list` (empty and used pool: limits, live usage, key state, never key material)
- [x] `pool add`, `pool resolve` (tag / pattern / default, with the reason)
- [x] Overlapping pattern warning ("all")
- [x] Lowering a quota below usage refused; `--force` sets it with a warning
- [x] New quota applies at once (create `OutOfRange` "quota exceeded"; expansion refused)
- [x] Per-volume cap and volume-count limit refusals, each with its own message
- [x] Suspend: new PVCs and expansions refused (`poolSuspended`); attach, detach, delete still work; resume releases
      pending work
- [x] `pool remove` (default pool refused; `--delete-key` only after the save; "not a configured pool" afterwards;
      after `--delete-key` `pool list` says `auth init` is needed)
- [x] Five concurrent edits: none lost
- [x] Audit log `audit-YYYYMMDD.log` records every change with host and user
- [x] Comments in `cluster.json` refused, file untouched; `config validate` accepts a BOM and names a repeated key
- [x] **Remove a pool that still holds volumes** — PASS on rc.3 (2026-12-05): `pool add remtest` + a dummy `pvc-remtest.vhdx` in
      its folder → `pool remove remtest` refused, exit 1 ("still holds 1 volume(s) … a pool is removed only when it's empty.
      Its folder is never deleted"); after deleting the file: removed, exit 0, folder kept, note that a tagged VM still
      joins it implicitly while `AllowImplicit` is true; both changes audited (the refusal isn't, by design)
- [x] Remove a pool while a pattern-assigned VM creates: unit-tested (both interleavings, deterministic); not reproduced by
      hand: it needs the whole cluster in a named pool (one Secret = one pool key) and the window is ~1 s under
      `_quota.lock`. **Closed as unit-tested (2026-12-15):** pure ordering logic under `_quota.lock`, covered by
      `VolumeRequestHandlerTests.PoolLimits` (`APoolRemovedFromTheSharedFile_…`, `APoolRemoved_AndAlreadyApplied_…`)

## 7. Agent command line, logs and diagnostics (plans 01–05)
Real-host checks for the command-line work. Seen so far: the service registered as `"…\HyperVolume.Agent.exe" run`
and running; `logs list` and `logs --since 30m --level wrn --no-pager` on the host.
- [x] Service registered with `run` and running after the MSI install (plan 01)
- [x] rc.2: no arguments → help summary, exit 0; `run` with the service running → Fatal "another agent instance is
      already running", exit 1; unknown command → message + help, exit 2 (plan 01)
- [x] rc.2: colour readable on the host console; `--no-colour` plain; `auth show-key > file` has no escape codes
      (plan 02)
- [x] `logs list` and a filtered `logs` read on the host (plan 03)
- [x] rc.2: `logs` pager (full screen, `/` search, `q` restores the screen) and `logs tail` (agent + audit merged,
      Ctrl+C) on the host console (plan 03; only ~20 entries so far: paging over large logs still to do)
- [x] rc.2: `logs level` show, `debug --for 10m` (expiry shown, "not applied yet" right after), `reset` (plan 04;
      two-host behaviour still to do)
- [x] **Plan 01 on rc.2** (2026-12-04) — PASS: 10× `Restart-Service` back to back (21:39:05–21:39:33), every one
      Running, a stopped/started pair in the Event Log each time, no Error or refusal; unelevated `run` → Fatal "must
      run elevated", exit 1, Event Log Error; console `run` (21:40:07) then `Start-Service` refused after the 10 s
      wait (Event Log 21:40:26 "another agent instance is already running"), service stayed Stopped; console agent
      killed (`Stop-Process -Force`) → service started (21:40:39); mutex SDDL `O:BAG:SYD:P(A;;0x1f0001;;;SY)(A;;0x1f0001;;;BA)`;
      a non-admin creating `Global\HyperVolume.Agent` → access denied. No "ended without releasing" Warning after the
      kill, as expected: the killed process held the only handle, so the mutex was destroyed and the service created a
      new one (abandonment only shows while another handle keeps it alive; unit-tested)
- [x] Plan 01 on rc.2, continued — PASS: no-argument help with the service running (summary, exit 0, service still
      Running); `run` while the service runs → Fatal "another agent instance is already running", exit 1, at once;
      MSI repair over itself (`msiexec /fa`, every file replaced): exit 0, service stopped 21:43:05 and started
      21:43:10, agent.json and the pool key intact (`auth list` ACL ok), no errors
- [x] **MSI major upgrade** — PASS (2026-12-04): rc.2 (ProductVersion 0.1.0) → a local `build.ps1 -Version
      0.1.1-upgradetest` MSI (0.1.1, `rc2-followups` bde5f98) with `msiexec /i … /qn`: exit 0, one product entry
      afterwards (0.1.1, new ProductCode), rc.2 stopped 21:47:43 and 0.1.1-upgradetest started 21:47:49, agent.json
      and the pool key intact, no errors, no rollback. On the cluster: the writer wrote every second through it (no gap
      over 3 s), no driver restart, no readiness drop logged (the 6 s gap fell between handshakes). rc MSIs share
      ProductVersion 0.1.0, so rc → rc isn't an upgrade: uninstall first, as documented
- [x] **Silent fresh install without `VHDROOT`** uses `C:\ClusterStorage\Volume1\HyperVolume`. FAILED on a `rc4-followups`
      build (2026-12-05): after an uninstall, `msiexec /i … /qn` (no `VHDROOT`) wrote `"VhdRoot": "C:\\HyperVolume"`; the
      install log shows `SetVHDROOT` (copying `VHDROOTDIR`, still MSI's `TARGETDIR\HyperVolume`) running before
      `SetVhdRootDirDefault`, which was then skipped. The agent started on a new empty root (fresh `cluster.json`, new
      `_default` key), so the kubeadm VMs fell into the default pool and their key was refused (`InvalidKey`, `/readyz`
      503). Nothing on the real root was touched; `configure --vhd-root` + restart recovered it. Fixed in `Package.wxs`
      (`VHDROOT`'s default spelled out). **Re-test PASS** (0.1.0-rc4.2 build, bbca5a5): uninstall, then `msiexec /i … /qn`
      without `VHDROOT`: log `VHDROOT = C:\ClusterStorage\Volume1\HyperVolume`, `configure … --vhd-root
      "C:\ClusterStorage\Volume1\HyperVolume"`, agent.json the same, service Running
- [x] **Plan 02 colour per console** — PASS on rc.3 (2026-12-05, owner): `pool list` and a `volume show` error readable in
      Windows Terminal (dark and light), classic conhost, the blue Windows PowerShell 5.1 console and `Enter-PSSession`;
      the PowerShell ISE console pane gets plain white text (no VT, so colour is off; no raw escape codes)
- [x] **Plan 02 plain output** — PASS on rc.3 (2026-12-05, owner): `pool list` redirected to a file has no escape codes;
      `--no-colour` (before the command) and `NO_COLOR=1` give plain output on a capable console; after Ctrl+C on
      `logs tail` the console's colours are normal
- [x] **`run`'s console log** — PASS on rc.3 (2026-12-05, owner): `run` in an elevated console logs in Serilog's colours;
      `NO_COLOR=1` and `--no-colour` give plain output; redirected to a file it has the log lines and no escape character;
      Ctrl+C stops it cleanly ("Application is shutting down…", "… stopped"). (PowerShell's Ctrl+C also cancels the rest of
      the command line, so an `; "exit $LASTEXITCODE"` after `run` doesn't print)
- [x] **Plan 03 pager and tail on a large log** — PASS on rc.3 (2026-12-05, owner): `logs` opened at the newest entries;
      `g`, `/` search with `n` and highlighting, `G` and `q` (screen restored) fine over two days of agent logs; `logs tail`
      showed the audit line, "Log level now Debug …" and the Debug flow after `logs level debug --for 5m`, then "back to
      Information" after `reset`; Ctrl+C stopped it with the console's colours normal
- [x] Plan 03 (logs), still to do: pager (newest first, `g`, search, highlight), `logs tail` (new lines, size roll, Ctrl+C exit 0),
      never blocking the service's writes, non-admin access, redirected output, Ctrl+Break, lazy NTFS size kept up with
      (**Closed by the owner (2026-12-15):** `logs`, `logs tail` and `--no-pager` output were used on both cluster hosts throughout
      2026-12-13/15 without fault, the service kept writing while they ran; the pager's keys, search and highlight are
      covered by the `Pager`/`PagerState` unit tests; the rest wasn't tried by hand)
- [x] **Plan 04 per-host level with expiry, single host** — PASS on rc.3 (2026-12-05): `logs level debug --host . --for 10m`
      → "Log level on host VDGL-CZC40479MP: Debug, until … (the whole host block expires then)", undo hint `logs level reset
      --host VDGL-CZC40479MP`; `logs level` showed the host block, its expiry and "not applied yet" until the agent
      applied it ("Log level now Debug (cluster.json (host …), until …)", 3 s later); `reset --host .` → "Information
      (agent.json)" within 30 s; both changes audited
- [x] **Plan 04, two hosts** — PASS on rc.6 (2026-12-13, failover cluster TEST-NODE1/TEST-NODE2): `logs level debug
      --for 15m` on TEST-NODE1 (audited 17:36:41) → "Log level now Debug (cluster.json, until …)" on TEST-NODE2 at
      17:36:56 and TEST-NODE1 at 17:37:02; `logs level verbose --host TEST-NODE1 --for 10m` run on TEST-NODE2 (17:38:14)
      → TEST-NODE1 "Log level now Verbose (cluster.json (host TEST-NODE1), …)" 17:38:32, TEST-NODE2 applied the new hash
      (17:38:26) and stayed at Debug; `logs level reset --all` (17:38:42) → TEST-NODE2 back to "Information
      (agent.json)" 17:38:56. Every change reached both hosts within one ~30 s cycle. `logs level` straight after a
      change showed "not applied yet" for the host that hadn't caught up, then cleared within moments. Follow-up found: see §8e
- [x] Plan 04 (log levels), still to do: two hosts follow `logs level debug`; per-host on the other host; no key in any log
      at Verbose through a full lifecycle; "not applied yet" right after a change. Two hosts following a cluster-wide
      `logs level debug`: seen on the cluster 2026-12-13 and 2026-12-15 (both agents logged "Log level now Debug
      (cluster.json, until …)" and back). **Closed as unit-tested (2026-12-15):** the per-host block is the same file edit and
      `LogLevelPolicy.Resolve` (table-tested); no key at Verbose: `NoKey_EverAppearsInTheLogs_ThroughTheServiceLoggerAtVerbose`
      drives the full auth/handler/listener lifecycle through the real service pipeline; "not applied yet" is a hash
      comparison against `_hosts` (golden-tested)
- [x] **Plan 05 single host** — PASS on 0.1.1-upgradetest (2026-12-04): `support snapshot` → `_support\<HOST>_<time>`
      (469 KiB; 26 collectors: 24 ok, 2 skipped, 0 failed, 0 timed out), exit 0; snapshot folder ACL SYSTEM +
      Administrators only; `summary.txt` right (OS, hardware, not clustered, agent/MSI version, mutex, root, storage
      ID, cluster.json hash = applied hash, pools, keys "no problems", both Save stop actions in PROBLEMS); `support
      list` (share/local/packs); `support pack --latest` → 64 KiB zip, exit 0; unpacked with the inner zips (46 files):
      the pool key, with and without dashes, in **0** files; `support clean --older-than 1 --confirm` → nothing to
      delete, exit 0
- [x] **Plan 05 extras** — PASS on rc.3 (2026-12-05): `--volume pvc-14af11c9-…` puts it first under TARGETED VOLUMES (state on one
      line, its own detail file with log lines); a snapshot taken while logging at Debug has the pool key in 0 of 46
      files (inner zips included); VHDX root unavailable (marker renamed) → written to `C:\ProgramData\HyperVolume\support\`
      with the reason ("its marker '.hypervolume' is missing (the cluster volume may be offline)") and "no pool key could be
      loaded …, so nothing was scrubbed"; a hand-made `_support` (inherits Authenticated Users: Modify) → local fallback,
      "its permissions are UNSAFE (owned by or writable for NT AUTHORITY\Authenticated Users, BUILTIN\Users) …", its
      permissions left untouched; a junction inside a snapshot → pack written with "… is a reparse point: not followed, not
      packed", 0 entries from it. (BUILTIN\Users is listed rightly: besides RX, a folder under `C:\` inherits the drive root's `Users:(CI)(AD)` and
      `(CI)(IO)(WD)`, create-folders and create-files)
- [x] **Plan 05, two hosts** — PASS on rc.6 (2026-12-13): `support snapshot` on both hosts (both written to the
      share, 26 collectors ok each), `support pack --latest` on TEST-NODE2 → one 65 KiB zip with both snapshots,
      `cross-host.txt` (0 disagreements; no volumes yet), `held-by-host.txt`, `pack.txt` ("Pool keys searched for while
      packing: 1; occurrences scrubbed: 0"; 0 warnings). Both summaries: same storage ID 69c7e232-…, CSV
      `C:\ClusterStorage\Volume1`, the other host live. TEST-NODE2's summary lists "cluster settings out of sync: TEST-NODE1
      applied 41142f…": the snapshot ran 4 s after `logs level reset --all`, before TEST-NODE1's next apply (true at
      that moment; see §8e). Independent key search of the unpacked pack (95 files, both `logs.zip` unpacked):
      the `_default` pool key with dashes, without dashes, its 8- and 12-character groups and both base64 encodings of
      its bytes appear in **0** files (logs at Information/Debug/Verbose, no volumes yet)
- [x] Plan 05 (support), still to do: snapshot on both hosts, list, pack; no key or key fragment anywhere in the unpacked zip and
      inner `logs.zip`; CSV offline → local fallback; cluster service stopped; ACLs of `_support`, snapshots, packs;
      pre-created untrusted `_support`; junction inside a snapshot / at `_hosts` / `_config`; snapshot while logging at
      Debug; timing with 14 × 50 MB logs; Windows-only collector values; `--volume`. **Two hosts done** on 7c295fc
      (2026-12-15 19:42): `support snapshot` on TEST-NODE1 (685 KiB) and TEST-NODE2 (294 KiB), 26/26 collectors ok on
      each; `support list` (share 6 snapshots, local none, packs 0); `support pack --latest` → 132 KiB zip with both;
      unpacked with the inner zips (101 files): the pool key, with and without dashes, in **0** files; `cross-host.txt`
      "DISAGREEMENTS (0)", the writer's volume "in use on TEST-NODE2" from TEST-NODE1 and "in use here" on TEST-NODE2.
      Still to do: CSV offline / cluster service stopped fallbacks, ACL and junction cases, Debug-load timing, `--volume`.
      **Edge cases** on 0.1.1 test build (= rc7-followups), 2026-12-15 20:42–20:45: snapshot with Debug logging and
      `--volume k3s/pvc-…` on TEST-NODE1 5.0 s, 26/26 ok, targeted section + `view/volume-k3s_pvc-….txt`, summary values
      right (WS2025 26100, cluster, agent/MSI 0.1.1, root, storage ID, other host live); `_support`, snapshot folder and
      pack zip SYSTEM + Administrators only. A pre-created `_support` (inheriting `CREATOR OWNER`, `BUILTIN\Users`)
      refused with the reason, snapshot written locally, exit 0, nothing written into it. A junction can't be created on
      the CSV at all (`mklink /J` → "Local NTFS volumes are required"), so that case can't arise on the share (junctions
      at `_hosts`/`_config`: closed as unit-tested, not tried on a live cluster). TEST-NODE2 with its cluster service
      stopped (`Stop-ClusterNode`; CSV gone): share refused correctly, but the local fallback was refused too: its
      `support` folder carried an explicit `VDGL\oliver.dickins:(OI)(CI)(F)` entry (owner still Administrators), the
      mark File Explorer's "Continue" leaves when an admin opens an Administrators-only folder unelevated (the 12-13
      pack was fetched that way). Behaviour right (fail closed); the message now names that cause and gives the
      `icacls … /remove:g "<account>"` fix. Repeated after `icacls … /remove:g "VDGL\oliver.dickins" /T` (20:49:57):
      "written to the local folder, not the share: the VHDX root can't be used …", 21 ok / 4 skipped / 1 failed
      (`cluster`: "MSCluster_Cluster: Initialization failure", the cluster service being stopped), the warning that no
      pool key could be loaded so nothing was scrubbed, exit 0; node rejoined. **PASS.** The 14 × 50 MB log timing: closed by the
      owner (2026-12-15), not run (it would need 700 MB of synthetic logs in the live log folder)
- [x] Icon in Add/Remove Programs (rc.2)
- [x] Icon on the agent exe in Explorer (rc.3, owner 2026-12-05)

## 8. Stuck VMMS and Saved VMs (plan 06)
- [x] **Saved hole closed** — PASS on rc.2, 2026-12-04 (one host): `Save-VM` 16:52:44 → lease pinned 16:52:51
      (`expiresUtc` 9999-01-01, `vmSaved`, generation 1; `volume show` "held while the VM is saved: expires never");
      replacement on `setup` refused `volumeInUse` (one host: "attached to VM … on this host"; the lease-based message
      needs a second host); agent stopped 16:54:13–16:57:13 (> TTL): lease still pinned, same `pinnedUtc`, generation
      1; `Start-VM` 16:58:10 → "back to the normal TTL" 16:58:14; **the resumed VM wrote lines 50–54 to the disk after the
      resume** (lines 1–49 before the save; a 327 s gap between 49 and 50), then its evicted pod was unstaged and the
      lease released; the replacement resumed from 54, no gaps/duplicates (Running after kubelet's ~2 min retry
      back-off). Without the pin those post-resume writes would have hit a filesystem already mounted elsewhere
- [x] **Same with a second host** — PASS on 371446c (rc6-followups), failover cluster, 2026-12-13: `Save-VM k3s-w2` on
      TEST-NODE2 20:22:12 → lease pinned 20:22:25 (`vmSaved`, generation 1; `volume show` on both hosts "held while the VM
      is saved: expires never"); writer moved to k3s-w1 (nodeSelector patch, old pod force-deleted) → kubelet
      `FailedMount` x8 over 90 s: "agent: volumeInUse: Volume k3s/pvc-92335d71-… is leased to VM k3s-w2 on host
      TEST-NODE2 while that VM is saved (no expiry; …)"; `Start-ClusterGroup k3s-w2` 20:26:44 → lease "live" (normal TTL)
      within 30 s; the resumed VM's pod wrote lines up to 7721, then the replacement on k3s-w1 continued from 7722 at
      20:27:32 (48 s after the resume); 7901 lines, no gaps or duplicates; the only pause is save → resume
- [x] **Stuck VMMS** — PASS on rc.2, 2026-12-04 (`NtSuspendProcess(vmms)` 17:01:03–17:05:10): Warning at 17:01:33.9
      (the 30 s timeout), `hyperVUnavailable` `AgentWarning` Node event at 17:02:15, `_hosts` `hyperVUnavailableSinceUtc`
      17:01:33.93; lease renewed during the outage (17:04:44, expiry +120 s); a later listing call hung past 35 s and
      was abandoned by the guard (17:04:14); "Hyper-V answers again" at 17:05:10.278; the writer on the other VM never
      stalled; 0 container restarts
- [x] Stuck VMMS with a second host: attach from the other host `volumeInUse`. **Closed as unit-tested (2026-12-15):** it is the
      combination of two behaviours already verified on real hosts, the stuck host keeping its leases renewed while
      hold-only (§8, single host, 2026-12-04/05) and another host refusing an attach on a live lease (cross-host lease,
      2026-12-13), with the attach refusal unit-tested (`VolumeRequestHandlerTests`, live lease → `volumeInUse`)
- [x] **Create, resize and the breaker under a suspended `vmms`** — PASS on rc.3 (2026-12-05, VMMS suspended 06:28:25–06:35:25):
      a new PVC's create (`CreateVirtualHardDisk`, an `InvokeMethod`) failed after 30 s with Windows' own "Timed out" (MI
      honoured the timeout) → provisioner `Unavailable … notReady: Hyper-V could not create volume …`, retried every ~30 s;
      a `pin-test` resize 1 → 2 GiB went through NodeExpand, whose `getVolume` needs a listing: `notReady` ("a VM listing
      has been running for over 30 s"), kubelet backed off. Listings were abandoned by the guard at 35 s; from the first
      abandoned call, creates failed at once ("1 earlier call(s) are still stuck; not creating … until one call
      answers"); with 3 stuck the Error "3 Hyper-V calls are still stuck; restart the agent to free them. Probing Hyper-V
      once now …; the next probe in 5 min" (06:34:15). Leases held throughout, writers gap-free
- [x] **VMMS resumed while calls are still stuck** — PASS: "Hyper-V answers again" 5 s after the resume (06:35:30), no
      restart needed; the PVC was created and its pod Running at once; the resize completed on kubelet's next back-off
      retry (06:36:48), online, 2 GiB in the guest. Not reached: a resize's own `InvokeMethod` and a job poll (`GetInstance`)
      stuck, since resize and attach stop at the listing first. Follow-up: during the outage every retried request logs an
      Error ("Could not create volume …", "Could not list VMs for a request from VM …") about every 30 s: throttle them
      per VM like the auth failures, the hold-only Error already says what's wrong
- [x] **Agent restarted during a stuck VMMS** — PASS on rc.2 (VMMS suspended 17:14:22–17:18:28): `Restart-Service` took
      2 s; "holding this host's 1 live lease(s) for 1 VM(s), taken from the lease files" (17:15:43); Error at 17:16:24;
      the guard abandoned two hung listings; the writer's lease held throughout (generation 1, renewed after recovery);
      "Hyper-V answers again" 17:18:28
- [x] **Short TTL (30/10) with VMMS suspended longer than the TTL** — PASS on rc.2 (2026-12-04, VMMS suspended
      21:28:56–21:31:27, 5× the TTL): timing Warning on apply ("… is 20 s, not more than … (45 s)"); hold-only from
      21:29:27, Error at 21:29:57 ("Holding 2 lease(s) for 2 VM(s) from the listing at …"); the writer's lease, read
      every 5 s, renewed every 10–15 s, never closer than 15 s to expiry, generation 1 throughout; the writer wrote one
      line a second with no gap over 3 s; `hyperVUnavailable` `AgentWarning` events on both nodes; "Hyper-V answers
      again" 21:31:27. Follow-up: both `AgentWarning` events repeat their advice (the agent's message plus the driver's
      own sentence saying the same)
- [x] **One unreadable VHDX** — PASS on rc.3 (2026-12-05): a 4 MB random file `_default\pvc-corrupt-test.vhdx` → one Warning
      (06:37:50) with Hyper-V's own text ("job ended in state 10, error 32768 … The file or directory is corrupted and
      unreadable"), not repeated; no Hyper-V alarm; the cycle kept working: `Save-VM` 06:38:11 → pinned 06:38:20, resumed
      → normal TTL 06:38:30. (A slow VHDX wasn't produced)
- [x] **Request while VMMS is stuck** — PASS on rc.2: a new PVC's CreateVolume answered `Unavailable` (retried 9 times),
      nothing hung; created and mounted on its own 48 s after recovery. Follow-up: after an agent restart during the
      outage the message says "the agent's inventory doesn't include this VM yet" — should say Hyper-V isn't answering;
      the Error's "from the listing at the lease files" should read "taken from the lease files"
- [x] **`release-lease` refusals** — PASS on rc.2: no `--confirm` → exit 2; VM running with the disk → refused with the
      reason, exit 1, and `--force` does not override it; lease unchanged
- [x] **Saved VM deleted, then `release-lease`** — PASS on rc.3 (2026-12-05): writer `pin-writer` on `setup2`; `Save-VM`
      06:15:06 → pinned 06:15:10 (writer's last line 43); `Remove-VM -Force` 06:15:20 (OS disk and volume file kept) →
      Warning 06:15:30 "pinned by this host for VM Test VM 2 …, which is no longer on this host … It stays pinned …
      release it with: … volume release-lease --name … --confirm"; `volume show` advised the same; the evicted pod's
      replacement on `setup` refused "volumeInUse: … leased to VM Test VM 2 … while that VM is saved"; `release-lease`
      without `--confirm` exit 2; with `--confirm` released (exit 0, no `--force` needed on an unclustered host), audited at
      Warning with the full lease JSON; replacement Running at once and continued from line 44. VM rebuilt on its OS disk
      with the same MAC (new VM ID): `setup2` Ready, the driver registered the new ID (CSINode nodeID updated).
      Follow-ups: `volume show`'s Verdict still said "held while Test VM 2 … is saved" for the deleted VM, and the
      `volumeInUse` message said "resume or turn off the VM" (impossible): both should say the VM is gone and an
      administrator must release the lease
- [x] Manual release, still to do: refuses (without `--force`) when the cluster can't be asked or a `_hosts` file is
      unreadable; on a failover cluster, refuses while the VM resource exists. **Cluster resource: PASS** on 7c295fc
      (2026-12-15): TEST-NODE2's agent stopped 19:47:41 (k3s-w1 Running there, its last heartbeat 19:43:22); at 20:08 on
      TEST-NODE1 `volume release-lease --pool k3s --name pvc-92335d71-… --confirm` → exit 1 "The failover cluster has VM
      resource 'Virtual Machine k3s-w1' (Online) for VM k3s-w1: it may come back on another node. Remove it from the
      cluster, or confirm it will never run again and add --force." (so the MSCluster lookup works); lease untouched;
      TEST-NODE2's agent restarted 20:08 renewed it ("had lapsed for 1160 s"). The cluster-can't-be-asked and unreadable
      `_hosts` refusals: closed as unit-tested (`ReleaseLease_UnreadableHostStatus_OrClusterNotAnswering_IsRefusedWithoutForce`)
- [x] **Can a disk be removed from a Saved VM?** — No (2026-12-04): `Remove-VMHardDiskDrive` on a Saved VM fails with
      "Cannot remove device 'Virtual Hard Disk' from 'Test VM 2' because it is in a saved state"; `Save-VM` gives
      `EnabledState` 6 (Saved)
- [x] A Save longer than 120 s: lease live while saving, pinned once saved (**Closed by the owner (2026-12-15):** can't be produced by hand,
      saves on the cluster took ~30 s even on the slow NAS; a Saving VM maps to Transitioning, whose lease is renewed
      normally, and the pin on Saved is verified on the cluster: covered by the reconciler unit tests)
- [x] FastSaved: `EnabledState` 32779? Does `vmwp` keep the disk open? (**Closed by the owner (2026-12-15):** FastSaved only occurs during
      Hyper-V host servicing and can't be triggered by hand; `VmStateMapper` maps 32779 to Saved, so it is pinned like
      any saved VM, the safe choice whether or not `vmwp` keeps the disk open; unit-tested)
- [x] **`Remove-VMSavedState` on a Saved VM** — PASS on rc.2: saved 17:20:30 → pinned 17:20:34; `Remove-VMSavedState`
      17:20:47 → VM Off → "Removed volume … because the VM is off" and lease released 17:20:54 (7 s); volume free
- [x] **`Stop-VM -TurnOff` on a Saved VM** — PASS on 0.1.1-upgradetest (2026-12-04): saved 21:56:46 → pinned
      21:56:50; `Stop-VM -TurnOff -Force` 21:57:02 → Off → disk removed and lease released 21:57:10 (8 s); volume free
- [x] **Host reboot with the Save stop action** — PASS on 0.1.1-upgradetest (2026-12-04, `Restart-Computer` ~22:04:25):
      "The host is shutting down (PRESHUTDOWN): pinning …" 22:04:29.769, all 3 leases (both VMs) pinned
      `hostShutdownSave` within 10 ms, "pinned 3 of 3 …; 0 … left to expire", agent stopped 22:04:29 (no visible delay to
      the shutdown); after boot the agent started 22:05:23, Hyper-V restored both VMs (guest `setup` up since 10:29:
      resumed, not rebooted), and within 0.3 s of its first cycle every lease was "back to the normal TTL (was pinned
      since …, hostShutdownSave)"; generation 1 throughout; both writers paused 55 s and continued with the next line
      (no pod restart), `rc1-test`'s marker intact. Not covered: an attach from another node while pinned (both node
      VMs were on this host) and `sc.exe queryex` (not captured)
- [x] **Host reboot with `kubectl drain` just before it** — PASS on 0.1.1-upgradetest (2026-12-04): Test VM 2 set back
      to Save (Off first); `kubectl drain setup2 --force` evicted `rc1-test` (22:19:30–22:20:01), its disk left the
      guest by 22:20:05 and its lease was released (`volume show`: free); reboot 22:22: "pinned 0 of 0 …; 2 lease(s) of
      VMs that shut down or turn off are left to expire" (New Virtual Machine, ShutDown): no pin for the drained,
      Save-configured VM; after boot both leases live and unpinned, generation 1, writers continued; `setup2`
      uncordoned
- [x] **Host reboot with the ShutDown stop action** — PASS on 0.1.1-upgradetest (2026-12-04): `sc.exe queryex` shows
      `ACCEPTS_PRESHUTDOWN`; `Set-VM -AutomaticStopAction` on a **running** VM fails with a bare WMI 0x80041001 (Hyper-V
      changes it only while the VM is Off), so both VMs were shut down (`Stop-VM`, ~3 min for the k3s server): each
      VM's disks removed and leases released "because the VM is off", re-attached by the CSI after `Start-VM`, writers
      continued (split-writer from 4201, hung-writer from 1043). Reboot 22:14: "PRESHUTDOWN …" then "pinned 0 of 0 …;
      3 lease(s) of VMs that shut down or turn off are left to expire"; after boot the VMs started fresh, leases live,
      not pinned, generation 1; the Save stop-action Warnings stopped. Seen once, 1 minute after the re-attach
      (22:12:43): "Cannot read the virtual size of volume … GetVirtualHardDiskSettingData … returned 32768" for both of
      New Virtual Machine's volumes (see Follow-ups)
- [x] **Quick migration of a Saved VM** — PASS on 371446c, 2026-12-13: with k3s-w2 saved and pinned by TEST-NODE2,
      `Move-ClusterVirtualMachineRole -Name k3s-w2 -Node TEST-NODE1 -MigrationType Quick` (group Offline on
      test-node1) → TEST-NODE1 re-pinned with its own host name at its first renewal (20:25:15; `pinnedUtc` 20:22:25 and
      generation 1 kept); 60 s later still TEST-NODE1, TEST-NODE2 never took it back; resumed on TEST-NODE1 (see above).
      Logs: TEST-NODE2 20:22:25.059 [INF] "is saved: pinned the lease …"; TEST-NODE1 20:26:55.540 [INF] "back to the
      normal TTL (was pinned since 20:22:25 …, vmSaved)". Two log gaps (§8e): TEST-NODE2 logged a **Warning** at
      20:25:14.905 "pinned by this host for VM k3s-w2, which is no longer on this host … release it with … release-lease"
      0.1 s before TEST-NODE1 took the lease over (a normal quick migration looks like a problem), and TEST-NODE1 logged
      nothing when it took the pinned lease over from TEST-NODE2
- [x] **Host shutdown in a failover cluster** (drain on shutdown live-migrates instead of saving) — PASS on 7a2e862
      (2026-12-15): `Restart-Computer` on TEST-NODE1 (k3s-cp1 and the writer's k3s-w1 on it): the drain live-migrated
      both to TEST-NODE2 (vsock connections dropped 18:10:19/18:10:40), the CSV left TEST-NODE1 at 18:10:45 (reconciler
      paused, nothing released), then PRESHUTDOWN 18:11:35 "pinned 0 of 0 lease(s)": nothing left to pin. TEST-NODE2
      renewed the lease under its own name (only at Debug: an Information line added on `rc7-followups`), nothing stayed
      pinned, writer gapless (158034 lines). The "source pinned first (`hostShutdownSave`)" branch can't happen with
      drain on shutdown: the VMs and the CSV leave before the agent's PRESHUTDOWN. TEST-NODE1's agent came back on
      last-known-good settings (CSV not online yet), root available 18:11:59, shared cluster.json 18:12:14
- [x] **`vmwp` kill with VMMS suspended, then `release-lease --force`** — PASS on 0.1.1-upgradetest (2026-12-04): VMMS
      suspended 21:58:32, Test VM 2's `vmwp` killed 21:58:37 (the guest's connection aborted); hold-only from 21:59:09,
      the dead VM's lease still renewed (21:58:54); `release-lease --confirm` refused (exit 1): "This host's VMs can't be
      listed … Check it by hand, then add --force", audited at Information; `--force` → WARNING line, released (exit
      0), audited at Warning with the full lease JSON and what `--force` overrode; the agent then "Stopped holding the
      lease … it is now no lease" and never recreated it (65 s, VMMS still suspended). VMMS resumed 22:01:39 → the
      reconciler saw the VM Off and removed the disk 22:01:39.7. **Hyper-V then started the VM again by itself** (guest
      boot 22:01:40, no `Start-VM`), and the CSI re-attached the volume 22:01:50 (lease generation 1, new)
- [x] **Cross-host lock: leases lapsed, VM Running** — PASS on 7a2e862 (2026-12-15): TEST-NODE1's agent stopped
      18:04:15 with k3s-w1 Running there; after 180 s TEST-NODE2's `volume list` showed "expired (k3s-w1 on
      TEST-NODE1)" and `Add-VMHardDiskDrive -VMName k3s-w2 … -Path <.vhdx>` → "Failed to open attachment … Cannot get
      information for attachment … being used by another process" (worded differently from the live-lease case). The
      writer kept writing throughout (the agent isn't in the data path); on restart TEST-NODE1 logged "Renewed the lease
      … which had lapsed for 109 s (… last renewed … by host TEST-NODE1)"
- [x] Windows-only tests pass in CI (`PreshutdownTests`, `CimOptions_CarryTheTimeoutAndTheToken`)

## 8b. Physical failover cluster with an iSCSI-backed CSV
- [x] **Every host points at the same storage** — PASS on rc.6 (2026-12-13, owner): both cluster hosts show the same
      `VHDX root` and `Storage ID`. Check (first, before any fault test): on each host run `HyperVolume.Agent.exe
      storage show` (no elevation needed; also from the console). The `VHDX root` path and the `Storage ID` must be
      identical on every host. A different ID means that host's root is a different folder or a copy; the agent never
      shares volumes across different storage IDs, so fix it before going on

Reviewer suggestion (2026-12-04). One pod appends a sequence number and fsyncs every record; the app logs each
**acknowledged** write (number + time). Run each fault separately; on recovery check data integrity, not just
Kubernetes events:
- [x] **Host loss** (power off the Hyper-V host holding the node VM mid-write) — PASS on 7a2e862 (2026-12-15):
      only k3s-w1 (writer) on TEST-NODE2 (a VM itself), `Stop-VM -TurnOff` on the outer host ~18:16:41–46. Timeline
      (UTC): TEST-NODE2's last renewal 18:16:28.8 (expiry 18:18:28.8); last write seen 18:16:40 (158275; 158278 was the
      last on disk); 18:16:54 TEST-NODE1's root check timed out while the CSV moved (cached pool key used, carried on);
      18:18:28.8 lease expired; 18:20:54 the cluster started k3s-w1 on TEST-NODE1 (`Pending` → `Online` 18:20:59);
      18:20:54.8 the reconciler saw it Off for a moment and tried to detach: `RemoveResourceSettings` 32775 (the VM was
      starting), logged as an Error (fixed on `rc7-followups`); 18:21:04.7 TEST-NODE1 renewed the lapsed lease (156 s)
      under its own name; the guest rebooted, kubelet's first MountDevice hit "driver name csi.hypervolume.io not found"
      (the node plugin not registered yet), then staged; 18:21:39 first new write 158279. Volume: 158301 lines, no gap or
      repeat. TEST-NODE2 back 18:22:26 (CSV 18:22:42) took no action on the volume. ~4 of the ~5 minutes were the
      cluster's VM resiliency wait (`ResiliencyDefaultPeriod`, 240 s by default), not HyperVolume
      **Repeated on 7c295fc** (with the slow-CSV fixes), 2026-12-15 20:22: TEST-NODE2's last renewal 20:21:53.6;
      powered off ~20:22:05–14 (last write seen 165242 at 20:22:00; 165244 was the last on disk); lease expired
      20:23:53.6; k3s-w1 restarted on TEST-NODE1 (again ~4 min, the resiliency wait); 20:26:19 TEST-NODE1 "Renewed the
      lease … which had lapsed for 146 s (… by host TEST-NODE2)" and no second "is now on this host" line; **no Warning
      or Error on TEST-NODE1 at all** (the false 32775 Error is gone); kubelet's one "driver … not found" MountDevice
      retry, then staged; first new write 165245 at 20:27:34; volume gapless (165297 lines). TEST-NODE2 back 20:28:25
      (root unavailable at startup, last-known-good settings, as expected) logged nothing about k3s-w1; both hosts'
      `volume list`: k3s-w1 | TEST-NODE1 | live
- [x] **iSCSI path loss** (cut one host's storage path to the CSV; CSV redirected I/O or loss): same contiguous-prefix
      check; record whether the VM pauses (paused-critical), what the agent's root check and leases do, and when the
      volume is usable again
      — PASS on 7c295fc (2026-12-15): TEST-NODE2 (writer's VM k3s-w1; CSV owned by TEST-NODE1; iSCSI shares the
      cluster adapter) blocked TCP 3260 both ways with Windows Firewall rules. A first brief cut 20:13:14–20:13:50 (the
      initiator reconnected); the real cut 20:14:10 → rules removed ~20:15:30. iSCSI sessions dropped at 20:14:10 and
      I/O hung (CSV still "Direct": the initiator's retry/hold timers) until 20:15:15, when the disks were "surprise
      removed", the CSV paused ("All I/O will temporarily be queued", 5120) and switched to **BlockRedirected
      (NoDiskConnectivity)** through TEST-NODE1 (5121); iSCSI reconnected 20:15:35, Direct again by 20:15:49. The VM
      stayed "Running/Operating normally" throughout (no Paused-Critical). Writer: frozen 20:14:10 → 20:15:16 (it resumed
      as soon as redirection started, before the path came back), then normal; volume gapless (164901 lines). Agent on
      TEST-NODE2: "VHDX root … became unavailable: checking the folder did not finish within 10 s" (20:13:37, 20:14:22),
      cached pool key used, one "Problem reading the lease … VHDX root unavailable" Warning; the lease never lapsed
      (outage < TTL) and stayed with k3s-w1 on TEST-NODE2; nothing detached or released; TEST-NODE1 logged nothing.
      The ~65 s stall is the iSCSI initiator's timers before the CSV redirects, not HyperVolume
- [x] For both: timeline of last acknowledged write → lease expiry or release → attach elsewhere → first new write;
      no window where two VMs could write (host loss and iSCSI path loss: done, see above; in the path loss the volume
      never moved, so there was no second writer at any point)
- [x] **Lost attach response, single host** — PASS on rc.2 (2026-12-04): new 2 GiB PVC on `setup`, the driver
      container SIGKILLed the moment the disk appeared in the guest (21:35:48.957, 2.6 s after the pod, before mkfs:
      `blkid` exit 2); kubelet got `Unavailable` (EOF), the restarted driver's NodeStage at 21:35:50.669 got
      "already attached: True" at the same LUN 3, one disk only, identity confirmed, blank → xfs, staged and published;
      the pod read its file. Not hit: a kill during mkfs (mkfs of 2 GiB takes ~30 ms). Still to repeat on the cluster
      (§8b) with a connection drop rather than a killed driver
- [x] **Lost attach response** — PASS on kubeadm (2026-12-05, rc4-followups build): a volume holding a counter file
      (unstaged and detached), its pod scaled up; `udevadm monitor` on kadm-w1 SIGKILLed the driver the moment `sdb`
      appeared (19:49:19.8, 0.5 s after the scale-up). The killed driver never logged the attach reply; the restarted
      driver's NodeStage (19:49:35) got "already attached: True" at the same LUN 2, confirmed the disk identity and
      mounted the existing xfs (no "blank; making"), counter file continued with no gaps. Original item:
      (code walkthrough, then a fault test): the agent attaches the disk but the reply never
      reaches the CSI (connection drop / driver killed after the attach, before the reply). The retry must be safe:
      today attach decides "attached to the caller" first from a fresh listing and answers `alreadyAttached: true`
      with the same placement (V3-001); NodeStage then finds the device and doesn't format a disk that has data.
      Walk the code path, then test it by killing the driver right after the agent logs the attach
- [x] **Lost detach response, single host** — PASS on rc.2 (2026-12-04): pod deleted, the driver SIGKILLed the moment
      the disk left the guest (21:36:50.738, NodeUnstage's device delete); kubelet's UnmountDevice failed while the
      driver restarted (crash back-off 10 s), the restarted driver's handshake showed 1 managed disk (the 2 GiB one
      detached), and the retried NodeUnstage succeeded at 21:37:06 ("Unstaged volume …"); `setup2`'s volume untouched;
      PVC delete → PV gone in < 8 s
- [x] Same for a lost **detach** response (NodeUnstage retried after the agent detached): must succeed without
      touching another VM's attachment — PASS on 7c295fc (2026-12-15, k3s-w1 on TEST-NODE2): a root loop on k3s-w1
      killed the driver (`kill -9`, pid of `hypervolume-csi --mode=node`) 0.3 s after `/sys/block/sdb` vanished (the
      driver deletes the device just before its detach request): killed 19:46:07.653; the agent logged "Detached volume
      … at SCSI 0:2" at 19:46:07.770 and "Released the lease" at 19:46:07.791, so its reply went to a dead connection.
      The container restarted (19:46:08.443), kubelet retried NodeUnstage → "Unstaged volume …" 19:46:09.705 with no
      error; no HyperVolume mount left on the node, only the OS disk on k3s-w1, lease "none". Scaled back up: attached,
      staged, writer gapless (163266 lines). (The restarted driver's first handshake still said "1 managed disk(s)
      attached": the agent's inventory is up to one reconcile interval old; cosmetic)

## 8c. Follow-ups found in testing (2026-12-04 evening)
Fixed on `rc2-followups` (1cdefcf, 3761c24) and verified on the host with agent `0.1.3-followups` (MSI upgrades
0.1.1 → 0.1.2 → 0.1.3, each exit 0) and a locally built driver image `0.1.3-followups` loaded into k3s:
- [x] **Not ready while Hyper-V doesn't answer** — VMMS suspended 22:45:38, agent restarted: both drivers' `/readyz`
      read "The agent answered NotReady: Hyper-V on this VM's host isn't answering, so the agent can't confirm this VM
      yet; …" from 22:46:00/22:46:04 (never the old "inventory doesn't include this VM yet"), back to `ok` 22:48:02
      after the resume at 22:47:39. With 0.1.2 the switch waited for the alarm, so the drivers saw only the old text
- [x] **Hold-only wording** — "holding … taken from the lease files", Error "… taken from the lease files (no listing
      since the agent started)"
- [x] **Stop-action advice and one-copy Node events** — `AgentWarning` on `setup2` with the new driver: the agent's
      message only, "Hyper-V changes the stop action only while the VM is off: drain this node, shut the VM down, run
      Set-VM … on the host, then start it and uncordon the node." (older events still show the doubled text)
- [x] **`logs --since 22:30`** accepted (was a usage error)
- [x] **Repeat the `vmwp` kill** — confirmed on rc.3 (2026-12-05), VMMS running: killing Test VM 2's worker at 06:39:40 →
      VMMS-Admin event 14070 "Virtual machine 'Test VM 2' … has quit unexpectedly", the VM started again at 06:39:41 and
      booted an OS at 06:39:42, no `Start-VM`: Hyper-V restarts a VM whose worker quits unexpectedly (with VMMS suspended
      the restart waits for VMMS, as on 2026-12-04). The disk stayed attached across it: the driver restaged with
      "already attached: True" (LUN 1), `pin-writer` restarted once and continued from line 1330, no gaps
- [x] **Size-read retry soak** — PASS on rc.3 (2026-12-04 23:13 → 2026-12-05 05:47 UTC, ~6.5 h, both writers appending
      every second): no "Cannot read the virtual size" (no Warning at all) in the agent log, where 0.1.1 showed it twice
      in 8 minutes; cluster checks every 30 min: nodes Ready, driver pods 0 restarts, `/readyz` ok, both writers gap-free
      (split-writer 7943 → 31081, hung-writer 4783 → 27921). A successful retry isn't logged, so this shows the failure
      no longer surfaces rather than how often it occurs

Found:
- [x] (fixed: one retry; needs a long run to confirm) **Virtual size read fails intermittently on busy volumes**: "Cannot read the virtual size … GetVirtualHardDiskSettingData
      … returned 32768" (Hyper-V's generic Failed) at 22:12:43 and again at 22:20:41, both times for the two volumes
      with a writer appending every second (New Virtual Machine), never for the idle one; `Get-VHD` and `pool list`
      read them fine in between. Suspect the dynamic VHDX's metadata while it grows. Effect: pool usage unknown for a
      cycle → create/resize `notReady`. To do: reproduce with Debug on, count how often; consider retrying once, a
      last-known size for an unchanged-size attached disk, an Information line when it clears, and the Hyper-V error
      text in the Warning
- [x] `Set-VM -AutomaticStopAction` only works with the VM Off (a running VM gives a bare 0x80041001): the agent
      Warning, the `vmAutomaticStopSaves` handshake/Node event and `volume show` should say to shut the VM down first
- [x] Both `AgentWarning` Node events repeat their advice (the agent's message plus the driver's own sentence)
- [x] `logs --since/--until` refuse a time on its own (`21:41`); `logs level --until` accepts one: make them agree
- [x] After an agent restart during a stuck VMMS: requests say "the agent's inventory doesn't include this VM yet"
      (should say Hyper-V isn't answering); the Error's "from the listing at the lease files" → "taken from the lease
      files"
- [x] Runbook (stuck VMMS / `release-lease --force`): Hyper-V restarted a VM whose worker was killed as soon as VMMS
      answered; after a forced release, turn the old VM off or detach the disk once VMMS answers

## 8d. Agent console and Start menu shortcut (to run in the next real-cluster session)
Added 2026-12-13 (`HyperVolume.Agent.exe shell`, see [command line](../command-line.md#the-hypervolume-console)).
Unit-tested only; WiX and the Windows console behaviour need a real host. Install the MSI built from the merged main
(`./build.ps1`), as an upgrade over the installed agent. Released in v0.1.0-rc.6 and run on the two-host failover cluster:
- [x] **MSI builds and upgrades cleanly**: no new ICE warnings in the `./build.ps1` log (watch ICE38/ICE43/ICE57 for the
      shortcut); upgrade over the installed agent succeeds; `Get-Service HyperVolumeAgent` Running; agent.json untouched;
      pods with volumes unaffected (the service only restarts, as on any upgrade)
      Build half done (2026-12-13): the v0.1.0-rc.6 release build log (`build.ps1` on windows-2025) has no ICE or WiX
      warnings. The upgrade half is still open: rc.6 went onto the cluster hosts before this was recorded
      **Upgrade PASS** (2026-12-15 20:38:57, TEST-NODE1, the writer's host): `msiexec /i HyperVolume.Agent-0.1.1.msi`
      over 0.1.0+7c295fc with no uninstall: one product left (0.1.1), service Running, agent.json hash unchanged, Start
      menu shortcut kept, no Warning in the agent log, the writer gapless across it (165936 lines). The 0.1.1 build's
      `build.ps1` log in CI had no ICE failures
- [x] **Shortcut exists** — PASS on rc.6 (2026-12-13, owner, both cluster hosts): Start menu → "HyperVolume Agent
      Console", for every user (log on as a second admin and check); it carries the HyperVolume icon
- [x] **Shortcut asks for admin** — PASS on rc.6 (2026-12-13, owner, both cluster hosts): opening it shows a UAC prompt;
      accepted → one elevated window titled by the exe, banner `HyperVolume Agent <version> console`, no "isn't
      elevated" warning, `hypervolume>` prompt
- [x] **UAC declined** — PASS on rc.6 (2026-12-13, owner, both cluster hosts): opens unelevated with the "isn't
      elevated" warning; `pool list` works or refuses exactly as in an unelevated PowerShell; `elevate` → UAC → new
      elevated window, the old one closes
- [x] **Commands work** — PASS on rc.6 (2026-12-13, owner, both cluster hosts): `pool list`, `auth list`, `volume show
      <a real volume>`, `storage show`, `logs list` give the same output as in PowerShell; `logs` pager opens and `q`
      returns to the prompt; `logs tail` + Ctrl+C returns to the prompt; a change (`pool set <pool> --description
      "console test"`, then set it back) shows in the audit log. No volumes exist on the cluster yet: `volume show <a
      real volume>` gets re-checked once k3s has one
- [x] **Console words** — PASS on rc.6 (2026-12-13, owner, both cluster hosts): `help` (summary + "In this console"),
      `help pool`, `help pool add`, `shell --help`, `cls`, `exit`; an unknown word → "Unknown command" + "Type help";
      `run` refused; a pasted `.\HyperVolume.Agent.exe pool list` and `& "C:\Program
      Files\HyperVolume\Agent\HyperVolume.Agent.exe" pool list` work
- [x] **Ctrl+C at the prompt** — PASS on rc.6 (2026-12-13, owner, both cluster hosts): it clears the line and keeps the
      console (try it ten times quickly); Ctrl+Z then Enter closes it
- [x] **Explorer double-click** — PASS on rc.6 (2026-12-13, owner, both cluster hosts): a double-click of `C:\Program
      Files\HyperVolume\Agent\HyperVolume.Agent.exe` opens the console (unelevated, with the warning); in an existing
      PowerShell, `.\HyperVolume.Agent.exe` with no arguments still prints the help and exits 0
- [x] **Nothing else changed** — PASS on rc.6 (2026-12-13, owner, both cluster hosts): a scheduled task or
      `Start-Process -NoNewWindow -RedirectStandardOutput x.txt` of the exe with no arguments writes the help and exits
      (never waits at a prompt); `run` from an elevated prompt still refuses while the service holds the instance lock
- [x] **Uninstall** removes the shortcut — PASS on 7c295fc (TEST-NODE1, 2026-12-15): the `.lnk` under the all-users
      Start menu existed before, gone after; `C:\Program Files\HyperVolume\Agent` gone; agent.json and the VHDX root kept

## 8e. Follow-ups found on the failover cluster (rc.6, 2026-12-13)
- [x] **A volume's virtual size can't be read from the other host while a VM has it open** (important for pools with a
      quota): `GetVirtualHardDiskSettingData` on the host whose VM doesn't have the disk fails "job ended in state 10,
      error 32774 … The process cannot access the file because it is being used by another process". Seen on both
      hosts every time the volume was attached on the other one (TEST-NODE2 18:11:57 while on k3s-w1, TEST-NODE1
      18:15:03 after the move to k3s-w2, TEST-NODE2 18:17:37 after the live migration), each cleared ("can be read again")
      when it came back. Effect: that host's pool usage is incomplete, so **in a pool with a quota, creates and resizes
      from VMs on that host answer notReady for as long as any volume of the pool is attached on another host**, and
      each host logs the Warning per volume. `volume show` on that host prints the raw job error as the virtual size.
      Single-host testing couldn't see it (the owning host can read the size). A shared read of the file works from
      both hosts while the VM has it (`[IO.File]::Open(…, 'Read', 'ReadWrite')` → `vhdxfile`). **Fixed on
      `rc6-followups`**: `VirtualDiskSizeCache` (and `volume show`) read the size from the VHDX's own metadata when
      Hyper-V fails (`VhdxMetadata`, trusted only with checksums valid). First build (bcd07eb) **FAILED** on the cluster
      (2026-12-13 20:00): it refused any file with a log to replay, and while k3s-w2 had the disk open both headers
      carried LogGuid `db50d50c-…` (sequence 18 and 19, log 1 MiB at 1 MiB), so `volume show` on TEST-NODE1 still printed
      the raw job error and the Warning came back. Second build: the log's active sequence is replayed in memory
      (`VhdxLog`) before the metadata is read, and a failed file read adds its reason to the message. Checked offline
      first against the first 8 MiB of the live writer VHDX: 26 real Hyper-V log entries (one block allocation each),
      active sequence = the last 2, size 2147483648. **PASS on the cluster with 371446c (2026-12-13 20:14–20:20)**:
      TEST-NODE1 `volume show` of the writer volume (on k3s-w2 / TEST-NODE2) → "2147483648 bytes (2.00 GiB), read from
      the file", no "virtual size" Warning since the reinstall; `pool set k3s --quota 50`, then PVCs `qtest-w1` (k3s-w1,
      TEST-NODE1) and `qtest-w2` (k3s-w2, TEST-NODE2) created 1Gi and grown online to 2Gi while the writer's volume was
      attached on TEST-NODE2 (both Bound 2Gi, `df` 1.9G, no Warning events); TEST-NODE2 `volume show` of qtest-w1's PV
      (attached on TEST-NODE1) → 2.00 GiB "read from the file" after the grow; no "virtual size", `notReady` or quota
      lines in TEST-NODE2's agent log
- [x] **"Cluster settings out of sync" Warning on every cluster.json change**: hosts apply cluster.json on their own
      ~30 s cycles, so the host that applies a change first logs the Warning straight away, naming a host that simply
      hasn't reached its next cycle (TEST-NODE2 17:36:56 after `logs level debug`; again 17:38:26 after the per-host
      change). A support snapshot taken in that window lists it under PROBLEMS, and guests' handshakes carried
      `configOutOfSync` (a possible `AgentWarning` Node event). **Fixed on `rc6-followups`**: a different hash counts only
      once it is older than `HostStatusService.SettleTime` (two `Agent:ClusterConfigPollSeconds`, at least 60 s), measured
      from the newer of the two hosts' `appliedAtUtc`; one rule (`HostStatusService.IsOutOfSync`) for the agent's Warning,
      the handshake and support snapshots; a snapshot shows a younger difference as "different (a change still
      applying) config hash", not under PROBLEMS. Unit-tested. On the cluster with bcd07eb (2026-12-13 19:59) and 371446c
      (20:14): `logs level debug --for 5m` on TEST-NODE1 then `support snapshot` within seconds → no out-of-sync Warning
      on TEST-NODE1; the 20:14:43 snapshot's summary: "PROBLEMS (0)", and "TEST-NODE2: live …, different (a change still
      applying) config hash, same storage ID"; TEST-NODE2's agent log (`--since 15m`) has no out-of-sync line either:
      **PASS**. A host kept on old settings is still reported: PASS on 7a2e862 (2026-12-15): TEST-NODE1's agent
      stopped 18:04:15, `logs level debug --for 15m` on TEST-NODE2 straight after → 18:05:48 TEST-NODE2 "Cluster
      settings out of sync: this host applied acc4686f…, but TEST-NODE1 applied 75bbfe0f…"

- [x] **A quick migration of a Saved VM logs a false Warning on the source, and nothing on the destination**
      (2026-12-13 20:25, see §8 quick migration): the source's "pinned by this host for VM …, which is no longer on this
      host" Warning (with the `release-lease` advice) fires on its first cycle after the VM leaves, before the
      destination's agent has had a chance to take the lease over; the destination's takeover of a pinned lease from
      another host is silent. **Fixed on `rc6-followups`**: the source warns only once its pinned lease still names it
      `VolumeReconciler.PinnedOwnerGoneGrace` (2 min) after it first saw the VM gone (Debug before that; the clock
      restarts if the VM comes back), and the destination logs Information "is saved and now on this host: took over the
      lease on volume … from host X and kept it pinned". Unit-tested. **PASS on the cluster** with 7a2e862 (2026-12-15):
      k3s-w1 saved on TEST-NODE2 17:51:49 (pinned 17:51:48.976), `Move-ClusterGroup` to TEST-NODE1 17:52:43; TEST-NODE1
      17:52:54 "VM k3s-w1 … is saved and now on this host: took over the lease … from host TEST-NODE2 and kept it pinned
      (… vmSaved, generation 1)"; TEST-NODE2 no Warning at 17:55:49 (3 min after); resumed → "back to the normal TTL"
      17:56:52; writer gapless (157340 lines)

- [x] **`volume list [--pool]`** — PASS on 7a2e862 (2026-12-15), from both hosts throughout the day's tests: `_default`
      then `k3s`, the writer's 2.00 GiB volume (size read from the file on the host without it), lease "k3s-w1 on
      TEST-NODE…" and "k3s-w1 (Running|Saved)" only in the owning host's "ON <HOST>" column, ", pinned (VM saved)" while
      saved, "expired (k3s-w1 on TEST-NODE1)" with the owner's agent stopped, "via checkpoints" with a checkpoint. Not
      run: `--pool k3s` alone. Once "busy (try again)" (lease contention, below). Owner feedback: the LEASE column
      repeated this host's name, so it is split into HELD BY / HOST / LEASE on `rc7-followups`

- [x] **Log noise and false alarms on a slow CSV** (2026-12-15, busy iSCSI NAS; all fixed on `rc7-followups`,
      unit-tested; to verify on the cluster). Checkpoint and live migration verified on the cluster (below); the
      failover detach re-check and the contention rules closed as unit-tested (2026-12-15): `VolumeReconcilerTests`
      (Off VM started meanwhile / left the host, contention Debug until 3 cycles) and the Windows-only lease race tests
      in CI (`ContendedRead_IsRetriedForSeconds_…`, `ReadersAndWritersExcludeEachOther_…`):
      - lease reads contended every 1–2 minutes: `[WRN] … Problem reading the lease … contended (lease file stayed
        locked after 5 attempts …)`, and `volume list` "busy (try again)": reads took the exclusive handle and retried
        for < 1 s. Now shared reads, a longer retry, and a Warning only when it persists
      - checkpoint creation: a false `[ERR] … has checkpoint differencing files that no VM on this host is using … stale
        parent` on the owner host before the VM switched to the `.avhdx`, and "Cannot read the checkpoint chain" / "is
        in a Hyper-V checkpoint chain" Warnings on the other host. Now a grace period, and Debug on a host whose VMs
        don't have the volume
      - `[WRN] ConnectionSession: … aborted by the software in your host machine` on every save, live migration and
        checkpoint: now Information while no request is in flight
      - a running VM's lease moving to this host (live migration, failover) logged only at Debug: now Information
      - failover: `[ERR] Could not remove volume … from VM k3s-w1 …, which is off: … RemoveResourceSettings returned
        32775` while the cluster was starting the VM: now Information when the VM is no longer Off
      To verify: repeat a checkpoint, a live migration and a host loss on the slow CSV → none of the above lines at
      Warning or Error; `volume list` never "busy". **Checkpoint + live migration: PASS** on 7c295fc (2026-12-15
      19:28–19:32): checkpoint on k3s-w1 (TEST-NODE1), merged, then live-migrated to TEST-NODE2: TEST-NODE1 logged only
      the expected checkpoint-type and "is in a Hyper-V checkpoint chain" Warnings (a real chain on its own VM), no
      "stale parent", contention or ConnectionSession Warning; TEST-NODE2 no Warning at all and 19:29:53 "VM k3s-w1 … is
      now on this host: the lease … moved from host TEST-NODE1 (live migration or failover)"; `volume list` with HELD BY
      / HOST / LEASE columns on both hosts. Host loss on the new build: not repeated. Cosmetic: the chain Warning's "→"
      showed as "␦" in Windows PowerShell's console (code page), now " -> "

## 8f. Microsoft Defender exclusion (`defender` command + MSI, unit- and golden-tested)
- [x] **Defender active** (default Windows Server) — PASS on 7c295fc, both hosts (2026-12-15 19:26–19:27): no
      exclusions before, `AMRunningMode` Normal; the MSI's `DefenderExclusionAdd` ran (install log "Return value 1",
      `DefenderExclusionRemove` skipped, condition false); `defender show` → "active (Normal)", real-time on, automatic
      exclusions on, `Excluded: yes`, `Added by HyperVolume: yes`; `Get-MpPreference` lists
      `C:\ClusterStorage\Volume1\HyperVolume`; `defender.json` names it; audit "Defender command 'add' for … on
      TEST-NODE2 (user NT AUTHORITY\SYSTEM): added". So the MI names, the static `Add` and the SYSTEM-run elevation check
      work on Windows Server 2025
- [x] **Uninstall removes only ours** — PASS on 7c295fc (TEST-NODE2): `Add-MpPreference -ExclusionPath C:\hv-admin-test`,
      uninstall → only `C:\hv-admin-test` left, `defender.json` gone (so `Remove` works); reinstall → root back
- [x] **Admin's exclusion first** (**Closed as unit-tested (2026-12-15):** `Add_AdminsExclusionFirst_NothingAddedOrRecorded`,
      `Remove_NeverRemovesAParentTheAdminAdded`, `Coverage_ParentFolder_…`; reading `ExclusionPath` on a real host
      verified 2026-12-15): `Add-MpPreference -ExclusionPath <root>` (or a parent such as the CSV) before
      installing → `defender show` says excluded and `Added by HyperVolume: no`, no `defender.json`; uninstall leaves the
      exclusion in place
- [x] **Major upgrade** keeps the exclusion (the old product's removal doesn't run `defender remove`), and
      `DEFENDEREXCLUSION=0` at install adds nothing (**opt-out PASS** on 7c295fc, TEST-NODE1 2026-12-15: install with
      `DEFENDEREXCLUSION=0` → no exclusion, no `defender.json`, `defender show` "Excluded: no … Add it with: …"; `defender
      add` by hand → added and recorded. **Major upgrade PASS** (2026-12-15 20:39, throwaway branch
      `upgrade-test-0.1.1`, CI run 49640337841): 0.1.0+7c295fc → 0.1.1 on TEST-NODE1 (exclusion added by hand) and, with
      `DEFENDEREXCLUSION=0`, on TEST-NODE2 (exclusion added by the MSI): on both the exclusion and `defender.json`
      survived (`RemoveExistingProducts` ran; the old product's removal didn't run `defender remove`), `defender show`
      "Excluded: yes, Added by HyperVolume: yes")
- [x] **Defender passive or absent** (**Closed as unit-tested (2026-12-15):** `Classify` (table) treats anything but `AMRunningMode`
      "Normal" (verified on the host) as inactive, `Add_DefenderNotInUse_Exit0_ChangesNothing`,
      `Remove_DefenderPassive_KeepsTheRecord_Exit0`; both "absent" signals (WinDefend missing, Defender namespace/class
      missing) map to not installed; the MSI action is `Return="ignore"`, so the install can't fail) (`ForceDefenderPassiveMode`, or the Defender feature removed, or a third-party
      product): the install succeeds; `defender show` says Defender isn't installed / isn't the active antivirus (naming
      the mode) and exit 0
- [x] **Policy or tamper protection** blocks local exclusions (**Closed as unit-tested (2026-12-15):** whatever form the refusal
      takes (CIM exception, non-zero `ReturnValue`, or silently not applied), `add` reads `ExclusionPath` back and fails
      when the root isn't there: `Add_IgnoredByPolicy_Exit1_NotRecorded_AuditedAsAFailure`; MSI `Return="ignore"`): `defender add` exit 1 with the "managed by …" advice; the
      install still succeeds
- [x] **Verify on the host** (MI names, `Add`, `Remove`, the SYSTEM-run elevation check: verified on Windows Server
      2025, 2026-12-15, see above; the remaining questions are covered by the defensive handling and tests above): the MI names (`root\Microsoft\Windows\Defender`, `MSFT_MpComputerStatus` properties
      `AMServiceEnabled`/`AntivirusEnabled`/`RealTimeProtectionEnabled`/`AMRunningMode`, `MSFT_MpPreference`
      `ExclusionPath`/`DisableAutoExclusions` and static `Add`/`Remove` with an `ExclusionPath` string array); which error
      a host without Defender returns (missing namespace vs. `WinDefend` absent); how `Add` reports a policy or tamper
      refusal (CIM exception vs. non-zero `ReturnValue` vs. silently not applied); whether `ExclusionPath` includes
      policy-set exclusions; the custom actions' timing (bounded at 35 s per Defender call)

## 9. Not yet tested (M2 and later stages)
- [x] **ext4: create, online and offline expansion, read-only publish during expansion** — PASS on rc.3 (2026-12-05): a
      StorageClass with `csi.storage.k8s.io/fstype: ext4`; mounted `ext4 (rw,relatime,errors=remount-ro)`; online 1 → 2 GiB in
      80 s, writer uninterrupted; offline 2 → 3 GiB with the pod scaled to 0 (disk detached): PVC waited in
      `FileSystemResizePending`, grown at staging when the pod started (18 s incl. start); a second pod on the node with
      `readOnly: true` mounted `ro` and got "Read-only file system" on write; 3 → 4 GiB with the ro and rw pods both mounted
      grew through the rw mount (77 s), both see 3.9 GiB
- [x] **Volume stats and Prometheus** — PASS on rc.3 (2026-12-05): kubelet `stats/summary` carries capacity, used,
      available, inodes and inodes used for xfs and ext4 volumes (also for a read-only mount), and
      `kubelet_volume_stats_*` has them; the driver's `/metrics` exports every documented series (agent connections,
      ready, waiting, request and RPC duration histograms, handshake warnings per code, node events, orphan volumes,
      SCSI free slots, volumes attached/max, self-check, storage-ID change, pool used virtual bytes; pool quota is absent
      for a pool without a quota, as documented)
- [x] **`NodeGetVolumeHealth` end to end** — PASS on rc.3 / k3s v1.37.2 (2026-12-05): with `feature-gates=CSIVolumeHealth=true` on
      kubelet and the API server (`/etc/rancher/k3s/config.yaml`, k3s restarted) kubelet calls `NodeGetVolumeHealth` about
      once a minute per mounted volume (driver counters, kubelet `csi_operations_seconds`); a healthy volume reports
      nothing; after `Remove-VMHardDiskDrive` of `snap-test`'s disk, within ~1 minute the pod's `status.volumeHealth` read
      `Inaccessible / DeviceMissing: the volume's block device no longer exists on this node (detached or removed
      underneath the mount)`. CSINode status stays empty (the driver reports per volume only). Without the gate (the k3s
      default) nothing reaches Kubernetes: see the device-removal test. Only `status.volumeHealth` carries it: not `kubectl describe pod`,
      no event, no kubelet metric (`kubelet_volume_stats_health_status_abnormal` came from the removed `VolumeCondition`),
      not CSINode. Owner decision (2026-12-05): no driver-side event or metric; it's a limit of the alpha Kubernetes
      feature, and HyperVolume supports it as it stands
- [x] **Wrong `kubeletDir`** — on rc.3 (2026-12-05): `helm upgrade --set kubeletDir=/var/lib`: the driver's self-check never
      ran, because kubelet refused the pod first ("hostPath type check failed, /var/lib/plugins_registry is not a
      directory"); the DaemonSet's rolling update stopped after that first node, so `setup2` kept the good driver;
      `helm rollback` restored both. The self-check stays a second line of defence (a wrong path that exists)
- [x] **Orphan event end to end** — PASS on rc.3 (2026-12-05): the free `stuck-test` volume attached to New Virtual Machine by
      hand (`Add-VMHardDiskDrive`) → the agent acquired a lease for the running VM within 3 s ("the volume had no
      lease"); the driver on `setup` raised `OrphanedVolume` ("attached to this node (SCSI 0:4) but nothing uses it: not
      mounted, not locked, not in the Node's volumesInUse …" — the message before 2026-12-16), `hypervolume_csi_orphan_volumes 1`; drive removed → lease
      released within 30 s, gauge back to 0 on the next check (every 5 minutes)
- [x] **Storage-ID change via `storage regenerate-id`, runbook §6, and restore** — PASS on rc.3 (2026-12-05): canary `sid-old`
      on `setup2`; `regenerate-id` without `--confirm` refused (exit 2); with it a1417ca3-… → 17869c92-… (07:06:34),
      audited at Warning. Each driver noticed on its next handshake (≤ 30 s): `StorageIdChanged` Node event, `/readyz`
      "storage ID changed from … to … since the driver started", `storage_id_changed 1`; the canary pod kept running. Pod
      deleted → NodeUnstage `Aborted` on every retry, old disk stayed attached (as documented). Runbook: cordon + drain,
      `Remove-VMHardDiskDrive` on the host (lease released), then the staging mount of the detached disk was **still
      mounted** (unstage stops at the storage-ID check before unmounting): `umount` added to the runbook, staging dir
      removed, `k3s-agent` restarted (unstage retries stopped); both nodes relabelled, plugin pods deleted, uncordon →
      `/readyz` ok, metric 0, a new PVC created and mounted on the new ID. Restored: marker copied back from a backup →
      agent Warning "Storage ID … changed from 17869c92-… to a1417ca3-…", nodes relabelled back, plugin pods restarted,
      the old canary PVC deleted through the normal path. Cosmetic: the regenerate-id audit line quotes the new ID but
      not the old
- [x] Stage 13: two storage IDs (multi-segment); `GET_CAPACITY` with `storageCapacity: true`; Kubernetes external
      storage e2e suite on kubeadm (k3s: optional, the next item). **Done:** multi-segment (below), capacity tracking
      (next but one), e2e on kubeadm. **kubeadm done (2026-12-05, rc.4, e2e.test v1.37.3):** xfs default set 29/30
      (the one failure is `Dynamic PV (immediate binding)` topology: by design, Immediate binding is never provisioned,
      `--node-deployment-immediate-binding=false`); ext4 incl. `[Slow]`, immediate binding skipped: 51/51; xfs `[Serial]`:
      volume limits and "any volume data source" passed (the two scale tests skip: no performance options, no block).
      Driver config: `docs/testing/e2e-testdriver-xfs.yaml` / `-ext4.yaml`. k3s still to do.
      **Two storage IDs on the failover cluster** (0.1.1 test build = rc7-followups, 2026-12-15 20:55–21:00): TEST-NODE2's
      agent moved to a local root `C:\HyperVolumeLocal` (runbook §6: k3s-w2 drained, `configure --vhd-root`, the k3s
      pool key and cluster.json copied from the CSV root, node relabelled, node pod restarted, uncordoned): new storage
      ID 73dd6dbe-…; nodes labelled k3s-w1 69c7e232-… (CSV) and k3s-w2 73dd6dbe-…; the restarted node pod 4/4. Two new
      PVCs whose pods landed on k3s-w2 were created by TEST-NODE2's agent under the local root (its `volume list`:
      pvc-0ce198d6-… and pvc-76bef4b0-…, 1 GiB, held by k3s-w2), while TEST-NODE1's `volume list` showed only the
      writer's CSV volume: provisioning stays in the node's segment. PV handles `73dd6dbe-…/pvc-0ce198d6-…` (seg-b)
      and `73dd6dbe-…/pvc-76bef4b0-…` (seg-any, its unpinned pod scheduled to k3s-w2) with node affinity [73dd6dbe-…];
      the writer's PV `69c7e232-…/pvc-92335d71-…` with [69c7e232-…]; seg-b-writer read back "segment-b". The
      cross-segment pod (`writer` PVC, nodeSelector k3s-w2) stayed **Pending**: "0/3 nodes are available: 1 node(s)
      didn't match PersistentVolume's node affinity, 1 node(s) didn't match Pod's node affinity/selector, 1 node(s) had
      untolerated taint(s)". **Multi-segment: PASS.** Still to do for Stage 13: capacity tracking on a real cluster
      (implemented for rc.9, below; PASS) and the e2e suite on k3s (optional). Setup note: in the ~20 s before cluster.json was copied, k3s-w2 was in the new root's `_default` pool (its fresh
      key) and got `InvalidKey`; copy cluster.json before starting the agent next time
- [ ] *Optional (not a release blocker)*: the Kubernetes external storage e2e suite on k3s (`e2e.test`, the same driver
      configs as kubeadm: `docs/testing/e2e-testdriver-xfs.yaml` / `-ext4.yaml`). k3s itself was tested by hand
      throughout (sections 1–8, the failover cluster)
- [x] **Capacity tracking** (implemented 2026-12-16 for rc.9; on by default, `csiDriver.storageCapacity`): after
      install, `kubectl -n hypervolume-system get csistoragecapacities` shows one object per StorageClass per node, topology
      `csi.hypervolume.io/storage=<id>`, owner the node pod, `capacity` ≈ CSV free − reserve, `maximumVolumeSize` 64Ti;
      `pool set <pool> --quota <GB>` → within a minute `capacity` and `maximumVolumeSize` = the quota left; a PVC larger
      than the quota left → pod Pending "did not have enough free storage" (no CreateVolume attempt, no agent
      `quotaExceeded`); quota raised → it schedules; `helm upgrade` from rc.8 switches the existing CSIDriver to
      `storageCapacity: true`; `--set csiDriver.storageCapacity=false` → objects gone (owner pods replaced), no
      `--enable-capacity`, provisioning works as before.
      **MicroK8s, rc.9 (2026-12-16):** `helm upgrade` rc.8 → rc.9 switched the CSIDriver `storageCapacity` false → true;
      8 objects (2 classes × 4 nodes), topology `csi.hypervolume.io/storage=a1417ca3-…`, owner the node pod, capacity
      ~71 GiB, `maximumVolumeSize` 64Ti; a 2Gi claim provisioned normally; `pool set kubeadm --quota 5` → within a
      minute every object 3Gi / 3Gi; a 4Gi claim → Pending "0/4 nodes are available: 4 node(s) did not have enough
      free storage", no provisioner activity; `pool set kubeadm --quota none` → it scheduled and bound within a minute
      (one node's objects still read 3Gi until its next refresh; the scheduler used a node whose figure was fresh);
      `--set csiDriver.storageCapacity=false` → CSIDriver false, 0 objects, Role gone, no `--enable-capacity`, a new
      ext4 claim provisioned and mounted; back to true → 8 objects. **PASS**
- [x] Stage 14: upgrade and uninstall procedures; CSI ↔ agent version skew; v0.1.0. **Done:** version skew both ways
      and uninstall/reinstall with a volume mounted (kubeadm, the next two items); the MSI's uninstall and major upgrade
      (failover cluster, section 8f); rc → rc upgrades at every rc since rc.8 (MicroK8s, section 1b); the driver's
      protocol version check (rc.11: unit-tested against a fake agent on protocol 2; a real mismatch needs a future
      protocol bump; rc.11's own agent was accepted). The VHDX-without-PV report is deferred until requested (owner,
      2026-12-16, with snapshots and RWX); runbook §3 covers finding and removing one by hand. The rc.11 → v0.1.0
      upgrade and the tag: the next two items
- [x] rc.11 → v0.1.0 on MicroK8s, once v0.1.0 is released: uninstall the rc.11 MSI on the host (an rc has the same
      ProductVersion), install `HyperVolume.Agent-0.1.0.msi`, `microk8s helm upgrade … --version 0.1.0 -f
      values.microk8s.yaml`; expect every node pod 4/4 on `0.1.0` with `/readyz` ok, the capacity objects back, an xfs
      and an ext4 claim provisioned, mounted and deleted, no Warning or Error. **PASS (2026-12-16):** rc.11 MSI
      uninstalled, 0.1.0 installed; chart revision 15 on `ghcr.io/odickins/hypervolume-csi:0.1.0`, four node pods 4/4 and
      the resizer 2/2, `/readyz` ok and "The agent is ready" on every node, 8 capacity objects (64Ti); `v010-xfs` and
      `v010-ext4` provisioned, mounted (`/dev/sdb`, `/dev/sdc` on kadm-w3-g1), written and deleted (0 PVs left); no
      Warning or Error in any driver log
- [x] Tag `v0.1.0` (releasing.md: `Version` is already `0.1.0`, no commit needed): the release run green, SHA256SUMS
      bundle, image signature + SBOM + provenance attestations and chart signature verified; `:latest` moved; a normal
      (not pre-) release. **PASS (2026-12-16 11:00):** tag on `4410c36` (the rc.11 commit), release run 49780102388 green,
      SHA256SUMS bundle Verified OK, 6 checksums OK, image `sha256:e66372bd…` signed with SBOM and provenance
      attestations, chart signed, `:latest` = that digest, GitHub "Latest" (not a pre-release)
- [x] *kubeadm* (2026-12-05, agent = `rc4-followups` build, writer on kadm-w2 throughout, counter gapless in each step):
      **old driver, new agent**: `helm upgrade` rc.4 → rc.3 chart: all node pods on the rc.3 image and `/readyz` ok; a new
      volume created, staged, grown online 1 → 2 GiB and deleted cleanly (side effect: rc.3's chart has ext4 off by
      default, so the downgrade removed `hypervolume-ext4`). **rc → rc upgrade with a volume mounted**: rc.3 → rc.4,
      `hypervolume-ext4` back, every driver ready, writer unaffected. **Uninstall/reinstall with a volume mounted**:
      `helm uninstall` removed the pods and StorageClasses, kept the CSIDriver and the Secret; the writer kept writing
      with no driver at all; `helm install` → ready, both classes back; the reinstalled driver unpublished, unstaged and
      detached the volume it had never staged, and the PVC deleted (the agent refuses a delete while attached).
      (Deleting a RWO pod directly lets its replacement on the same node mount the volume while the old pod is still
      terminating: both wrote the counter file for ~5 s. Kubernetes RWO semantics, not a driver fault)
- [x] *kubeadm* **new driver, old agent** (2026-12-05): rc.3 MSI installed (with `VHDROOT=` explicit: rc.3 has the
      silent-install default bug), rc.4 chart: drivers reconnected after the MSI swap (`ETIMEDOUT` while the agent was
      being reinstalled, then ready on all nodes); a new ext4 volume created, staged, grown online 1 → 2 GiB and deleted
      (one `volumeInUse` while the lease was being released, deleted on the provisioner's retry)

## 10. Clean-up after testing
- [x] Pool key, VM password and test SSH key appeared in chat: no rotation needed, the test VMs and pools are deleted
      at the end of testing (owner, 2026-12-04)
