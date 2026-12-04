# Test progress

Real-host and release testing for HyperVolume: what has been run, what passed, and what is still to do. Ticked items
were run and passed on the environment below unless a note says otherwise. Evidence collected along the way (exact
outputs, identifiers, timings) is in [evidence.md](evidence.md).

**Test environment** (unless noted): one Hyper-V host `VDGL-CZC40479MP` (Windows Server, VHDX root
`C:\ClusterStorage\Volume1\HyperVolume` on a CSV), k3s v1.37.2+k3s1 on Ubuntu 26.04 (kernel 7.0) in two node VMs:
`setup` (control plane, VM "New Virtual Machine", ID `94daa7f0-…`) and `setup2` (agent, VM "Test VM 2", ID
`08b131d8-…`). Driver: release `0.1.0-rc.1` image or a `:dev` build of `csi-implementation` as noted.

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
- [ ] Helm on **kubeadm** (and the M1 fault tests once on kubeadm)
- [ ] Live migration of a node VM between two hosts on the same CSV (needs a second host)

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
- [ ] Force-deleted **node** (`kubectl delete node`) during a partition
- [ ] Hung guest (kernel panic; VM stays Running): lease renewed, `volumeInUse` elsewhere, freed by `Stop-VM -TurnOff`
- [ ] Guest reboot; VM Off with a StatefulSet pod; host failure (failover cluster); transient CSV error; Gen1 / no SCSI
      controller; DaemonSet rollout during mkfs; agent stopped for 2 minutes (M2 §5)
- [ ] Device removed under a staged volume; SCSI slots full (`noFreeSlot`)

## 3. Hyper-V file-lock safety net
- [x] Same host, Running VM with a checkpoint: its `.vhdx` can't be attached to another VM ("used by another process")
- [x] Same host, **Saved** VM: its `.vhdx` **was** attached to another VM without error (no lock) — the hole plan 06's
      pinned leases close
- [ ] Across two hosts on the CSV: Running VM on host A, attach on host B (with and without a checkpoint)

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
- [ ] Remove a pool that still holds volumes (unit-tested only)
- [ ] Remove a pool while a pattern-assigned VM creates (unit-tested only)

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
- [ ] Plan 01: no-argument help with the service running; `run` refused while the service runs; unelevated `run`
      refused; console agent then service start refused; 10× `Restart-Service` with no failure; MSI over itself and a
      major upgrade (no rollback); killed console agent then service start; mutex owner and DACL; non-admin squatting
- [ ] Plan 02 (colour): conhost and Windows Terminal (dark and light); redirected output has no escape codes;
      `Enter-PSSession` plain; `NO_COLOR` / `--no-colour`; magenta and dim readable on the blue PowerShell 5.1 console;
      Ctrl+C restores the console; `run`'s console log
- [ ] Plan 03 (logs): pager (newest first, `g`, search, highlight), `logs tail` (new lines, size roll, Ctrl+C exit 0),
      never blocking the service's writes, non-admin access, redirected output, Ctrl+Break, lazy NTFS size kept up with
- [ ] Plan 04 (log levels): two hosts follow `logs level debug`; per-host level with expiry; reset; no key in any log
      at Verbose through a full lifecycle; "not applied yet" right after a change
- [ ] Plan 05 (support): snapshot on both hosts, list, pack; no key or key fragment anywhere in the unpacked zip and
      inner `logs.zip`; CSV offline → local fallback; cluster service stopped; ACLs of `_support`, snapshots, packs;
      pre-created untrusted `_support`; junction inside a snapshot / at `_hosts` / `_config`; snapshot while logging at
      Debug; timing with 14 × 50 MB logs; Windows-only collector values; `--volume`
- [x] Icon in Add/Remove Programs (rc.2)
- [ ] Icon on the agent exe in Explorer

## 8. Stuck VMMS and Saved VMs (plan 06)
- [x] **Saved hole closed** — PASS on rc.2, 2026-12-04 (one host): `Save-VM` 16:52:44 → lease pinned 16:52:51
      (`expiresUtc` 9999-01-01, `vmSaved`, generation 1; `volume show` "held while the VM is saved: expires never");
      replacement on `setup` refused `volumeInUse` (one host: "attached to VM … on this host"; the lease-based message
      needs a second host); agent stopped 16:54:13–16:57:13 (> TTL): lease still pinned, same `pinnedUtc`, generation
      1; `Start-VM` 16:58:10 → "back to the normal TTL" 16:58:14; **the resumed VM wrote lines 50–54 to the disk after the
      resume** (lines 1–49 before the save; a 327 s gap between 49 and 50), then its evicted pod was unstaged and the
      lease released; the replacement resumed from 54, no gaps/duplicates (Running after kubelet's ~2 min retry
      back-off). Without the pin those post-resume writes would have hit a filesystem already mounted elsewhere
- [ ] Same with a second host: the other host's attach refused by the pinned lease ("while that VM is saved")
- [x] **Stuck VMMS** — PASS on rc.2, 2026-12-04 (`NtSuspendProcess(vmms)` 17:01:03–17:05:10): Warning at 17:01:33.9
      (the 30 s timeout), `hyperVUnavailable` `AgentWarning` Node event at 17:02:15, `_hosts` `hyperVUnavailableSinceUtc`
      17:01:33.93; lease renewed during the outage (17:04:44, expiry +120 s); a later listing call hung past 35 s and
      was abandoned by the guard (17:04:14); "Hyper-V answers again" at 17:05:10.278; the writer on the other VM never
      stalled; 0 container restarts
- [ ] Stuck VMMS with a second host: attach from the other host `volumeInUse`
- [ ] Each CIM operation kind under a suspended `vmms` (query, `GetInstance` job poll, `InvokeMethod`) times out within
      `HyperVTimeoutSeconds` + 5 s (note whether MI or the guard ended it); at most 3 stuck calls, then one probe per
      5 minutes with the "restart the agent" Error
- [ ] VMMS resumed while calls are still stuck: the agent recovers within 5 minutes, or the Error says to restart it
- [x] **Agent restarted during a stuck VMMS** — PASS on rc.2 (VMMS suspended 17:14:22–17:18:28): `Restart-Service` took
      2 s; "holding this host's 1 live lease(s) for 1 VM(s), taken from the lease files" (17:15:43); Error at 17:16:24;
      the guard abandoned two hung listings; the writer's lease held throughout (generation 1, renewed after recovery);
      "Hyper-V answers again" 17:18:28
- [ ] Short TTL (30/10) with VMMS suspended longer than the TTL: the lease never lapses (hold ticker); timing Warning at
      start
- [ ] One slow or unreadable VHDX: the cycle still pins a newly Saved VM; no Hyper-V alarm
- [x] **Request while VMMS is stuck** — PASS on rc.2: a new PVC's CreateVolume answered `Unavailable` (retried 9 times),
      nothing hung; created and mounted on its own 48 s after recovery. Follow-up: after an agent restart during the
      outage the message says "the agent's inventory doesn't include this VM yet" — should say Hyper-V isn't answering;
      the Error's "from the listing at the lease files" should read "taken from the lease files"
- [x] **`release-lease` refusals** — PASS on rc.2: no `--confirm` → exit 2; VM running with the disk → refused with the
      reason, exit 1, and `--force` does not override it; lease unchanged
- [ ] Manual release (full): Saved VM deleted → pinned lease kept with a Warning; `release-lease` refuses while the VM is
      present with the disk, releases after `Remove-VM`, audit line written; refuses (without `--force`) when the
      cluster can't be asked or a `_hosts` file is unreadable; on a failover cluster, refuses while the VM resource
      exists
- [ ] Can a disk be removed from a Saved VM?
- [ ] A Save longer than 120 s: lease live while saving, pinned once saved
- [ ] FastSaved: `EnabledState` 32779? Does `vmwp` keep the disk open?
- [x] **`Remove-VMSavedState` on a Saved VM** — PASS on rc.2: saved 17:20:30 → pinned 17:20:34; `Remove-VMSavedState`
      17:20:47 → VM Off → "Removed volume … because the VM is off" and lease released 17:20:54 (7 s); volume free
- [ ] `Stop-VM -TurnOff` on a Saved VM (the documented alternative)
- [ ] Host reboot with the Save stop action: `sc.exe queryex` shows `ACCEPTS_PRESHUTDOWN` (preshutdown timeout left at Windows' default);
      "PRESHUTDOWN: pinning …" logged; lease pinned throughout; attach from the other node refused; unpinned after the
      VM resumes; shutdown delayed by at most ~40 s
- [ ] Host reboot with `kubectl drain` just before it: no pin created for the detached disk
- [ ] Host reboot with the ShutDown stop action: nothing pinned; disks released after boot
- [ ] Quick migration of a Saved VM: the destination re-pins with its own host name; the source never takes it back
- [ ] Host shutdown in a failover cluster (drain on shutdown live-migrates instead of saving): if the source pinned
      first (`hostShutdownSave`), the destination unpins within one reconcile cycle ("back to the normal TTL"), takes
      the host name, and no volume stays pinned; if the destination renewed first, the source's pin is skipped
- [ ] `vmwp` kill recovery with VMMS suspended, then `release-lease --force`
- [ ] Cross-host lock: leases lapsed, VM Running → Hyper-V refuses the attach on the other host as "in use"
- [ ] Windows-only tests pass in CI (`PreshutdownTests`, `CimOptions_CarryTheTimeoutAndTheToken`)

## 8b. Physical failover cluster with an iSCSI-backed CSV (waiting for hardware)
Reviewer suggestion (2026-12-04). One pod appends a sequence number and fsyncs every record; the app logs each
**acknowledged** write (number + time). Run each fault separately; on recovery check data integrity, not just
Kubernetes events:
- [ ] **Host loss** (power off the Hyper-V host holding the node VM mid-write): on recovery the volume holds a
      **contiguous prefix** of the acknowledged writes (no gaps, no duplicates, nothing acknowledged missing);
      correlate the last successful write with the lease transition (expiry/takeover in the agent logs and lease file
      generation) and with the next attach on the surviving host
- [ ] **iSCSI path loss** (cut one host's storage path to the CSV; CSV redirected I/O or loss): same contiguous-prefix
      check; record whether the VM pauses (paused-critical), what the agent's root check and leases do, and when the
      volume is usable again
- [ ] For both: timeline of last acknowledged write → lease expiry or release → attach elsewhere → first new write;
      no window where two VMs could write
- [ ] **Lost attach response** (code walkthrough, then a fault test): the agent attaches the disk but the reply never
      reaches the CSI (connection drop / driver killed after the attach, before the reply). The retry must be safe:
      today attach decides "attached to the caller" first from a fresh listing and answers `alreadyAttached: true`
      with the same placement (V3-001); NodeStage then finds the device and doesn't format a disk that has data.
      Walk the code path, then test it by killing the driver right after the agent logs the attach
- [ ] Same for a lost **detach** response (NodeUnstage retried after the agent detached): must succeed without
      touching another VM's attachment (seen once on k3s after a power-off; repeat on the cluster)

## 9. Not yet tested (M2 and later stages)
- [ ] Online expansion ext4; offline expansion; read-only publish during expansion
- [ ] `stats/summary` volume stats; `NodeGetVolumeHealth`; Prometheus scrape of every series
- [ ] Self-check failure (wrong `--kubelet-dir`); orphan event end to end; storage-ID change via `storage regenerate-id`
- [ ] Stage 13: two storage IDs (multi-segment); `GET_CAPACITY` with `storageCapacity: true`; Kubernetes external
      storage e2e suite on kubeadm and k3s
- [ ] Stage 14: upgrade and uninstall procedures (rc → final needs uninstall first); CSI ↔ agent version skew;
      VHDX-without-PV report; v0.1.0
- [ ] MSI signing (SignPath) once approved

## 10. Clean-up after testing
- [ ] Rotate the pool key (it appeared in chat) and update the Secret from a file
- [ ] Change the VMs' `setup` password; remove the test SSH key from both VMs
