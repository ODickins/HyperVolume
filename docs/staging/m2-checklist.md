# M2 checklist (owner, real Hyper-V)

The Stage 10 (design §15, M2) items that need a real Hyper-V host and cluster, and the fault-injection tests (design
§14.5) that can't be scripted with the fake agent. Everything scriptable runs in CI: `Faults/RootFaultTests`
(RequiresRoot: driver killed mid-stage and restarted, agent unavailable, wrong key then rotation, checkpoint between
NodeStage attempts and a chain, full SCSI controller, interrupted mkfs + runbook recovery, two driver processes on one
flock dir), the online-expansion root tests (xfs and ext4), csi-sanity, and the external-resizer startup check.

Run it after the [M1 checklist](m1-checklist.md) on the same cluster (kubeadm, optionally k3s; Linux nodes as VMs on
two or more Hyper-V hosts sharing one CSV), with the Stage 10 image and `kubectl apply -k deploy/kubernetes` (now
including the resizer Deployment). Record each result (pass/fail, notes, log excerpts) in the Stage 10 pull request.
The shell helpers (`NS`, `DS`, `drv`, `pvof`) and command conventions are the M1 checklist's.

```bash
NS=hypervolume-system; DS=hypervolume-csi-node
drv() { kubectl -n "$NS" get pod -l app.kubernetes.io/name=hypervolume-csi,app.kubernetes.io/component=node --field-selector spec.nodeName="$1" -o name; }
pvof() { kubectl get pvc "$1" -o jsonpath='{.spec.volumeName}'; }
readyz() { kubectl get --raw "/api/v1/namespaces/$NS/pods/${1#pod/}:9811/proxy/readyz"; }
metrics() { kubectl get --raw "/api/v1/namespaces/$NS/pods/${1#pod/}:9811/proxy/metrics"; }
```

## 1. Install
- [ ] `kubectl -n $NS get deploy hypervolume-csi-resizer`: 1/1 ready; its `csi-resizer` log has
  `The CSI driver supports node resize only, using trivial resizer` and a leader lease
  (`kubectl -n $NS get lease`).
- [ ] Every node pod is Ready (the driver's `/readyz`): `readyz $(drv <node>)` → `ok`.
- [ ] `metrics $(drv <node>) | grep -E '^hypervolume_csi_(ready|agent_ready|self_check_passed|storage_id_changed) '`
  → `1 1 1 0`.
- [ ] No Node events from a healthy install:
  `kubectl get events -n default --field-selector involvedObject.kind=Node,source=csi.hypervolume.io` → none.

## 2. Expansion
- [ ] **Online, xfs**: a pod with a 1 GiB `hypervolume-xfs` PVC writes a file; `kubectl patch pvc <pvc> -p '{"spec":{"resources":{"requests":{"storage":"3Gi"}}}}'`;
  within a minute `kubectl get pvc <pvc>` shows 3Gi, `kubectl exec <pod> -- df -h <mount>` shows ~3 GiB, the file is
  intact, the driver log has `Expanded volume`, and on the host `& $agent volume show --pool <pool> --name <pv>` shows
  the new virtual size. **Verify on a real host**: the guest sees the new size after the capacity rescan
  (`/sys/class/block/sdX/device/rescan`) within the 30 s wait (the driver log has no "still shows").
- [ ] **Online, ext4**: the same with `kubectl apply -f deploy/kubernetes/storageclass-ext4.yaml` and a `hypervolume-ext4`
  PVC (1 GiB → 3 GiB, then 3 GiB → 40 GiB: past the reserved-GDT range, so the kernel's online resize must use meta_bg).
- [ ] **Offline**: scale the pod's workload to 0 (volume unstaged), raise the PVC, scale back to 1: the PVC shows
  `FileSystemResizePending` until the pod starts, then the new size (kubelet calls NodeExpandVolume after NodeStage).
- [ ] **Over quota**: set a pool quota just above the current usage on the host, raise a PVC past it: the pod's events
  show `OutOfRange` with `agent: quotaExceeded: …` and *"the PVC stays FileSystemResizePending and kubelet retries"*;
  raise the quota and the expansion completes without other action.
- [ ] **Read-only publish**: a pod mounting the PVC `readOnly: true` (another RWO pod writes): expansion still grows
  the filesystem (through the staging mount).

## 3. Stats and health
- [ ] `kubectl get --raw /api/v1/nodes/<node>/proxy/stats/summary | jq '.pods[].volume[]? | select(.pvcRef) | {name: .pvcRef.name, capacityBytes, usedBytes, inodes}'`
  shows each HyperVolume PVC's bytes and inodes (kubelet's NodeGetVolumeStats).
- [ ] **Verify**: whether kubelet calls `NodeGetVolumeHealth` (CSI v1.14 alpha; the driver's replacement for the
  removed `VolumeCondition`) and surfaces it (feature gate `CSIVolumeHealth`): with the gate on, the next step's
  `DeviceMissing` should appear as a pod event; record what (if anything) Kubernetes shows.
- [ ] Device removed underneath a staged volume (node: `echo 1 > /sys/class/block/sdX/device/delete` on a test
  volume): the driver log has `Volume … health: Inaccessible DeviceMissing` on the next health call. Recover with the
  stuck-volume runbook (delete the pod; unstage rescans and detaches).

## 4. Node events, readiness, metrics
- [ ] **Self-check failure**: deploy with a wrong `--kubelet-dir` (an overlay, M1 §6): `readyz` lists every
  `self-check:` problem, the pod is not Ready, a `SelfCheckFailed` event is on the Node. Revert.
- [ ] **Checkpoint warning**: `Set-VM <node-vm> -CheckpointType Standard`: within a minute a `CheckpointWarning`
  event (`checkpointsEnabled`, "Set-VM -CheckpointType Disabled") on the Node and
  `hypervolume_csi_handshake_warnings{code="checkpointsEnabled"} 1`. Take a checkpoint: a second event
  (`hasCheckpoints`). Remove the checkpoint and set `Disabled` again: the gauges return to 0.
- [ ] **Orphan**: the M1 orphan test (pod deleted while kubelet is down after an uncertain stage) also produces an
  `OrphanedVolume` event on the Node, once per 30 minutes.
- [ ] **SCSI slots**: fill a node VM's SCSI controller (attach throwaway VHDXs on the host until
  `& $agent volume show` / the handshake reports no free slot): a `NoFreeScsiSlots` event; a new pod on that node
  gets `ResourceExhausted` (`agent: noFreeSlot`) and is rescheduled elsewhere if the scheduler can.
- [ ] **Storage-ID change** (a test cluster only): `& $agent storage regenerate-id --confirm` on one host: that
  node's driver logs the change, `readyz` fails with `storage ID changed from … to …`, `hypervolume_csi_storage_id_changed 1`,
  a `StorageIdChanged` event; the driver never restarts or re-registers. Unpublish works, unstage of an old-root volume
  stays `Aborted`. Follow runbook §6 to recover; after deleting the plugin pod `readyz` is `ok`.
- [ ] Prometheus can scrape port 9811 of every driver pod (or `metrics $(drv <node>)`): every series name and label
  in the runbook's "Metrics"; no volume name or ID in any label.

## 5. Real-host faults (design §14.5; not scriptable without Hyper-V)
Each with a pod writing to a 1 GiB volume (`dd` loop with `fsync`), recording what the pod, the driver log and the
agent log show, and that the data written before the fault is intact afterwards.
- [ ] **Live migration** of a node VM while a volume is staged and in use: I/O continues; after the move, the
  driver's next handshake shows the same VM ID and the new host; unstage/detach later works from the new host.
- [ ] **Live migration during attach** (NodeStage in progress: start a pod, migrate at once) and **during detach**
  (delete the pod, migrate at once): the operation either finishes or returns `Aborted` and the retry finishes; the
  agent never leaves the VHDX attached to two VMs; no orphan after 10 minutes.
- [ ] **Live migration during CreateVolume** (a new PVC, migrate the node it lands on): the PV is created once;
  retries are idempotent (`created:false`).
- [ ] **Quick migration / Saved state** of a node VM with a staged volume: after resume the pod's I/O continues.
- [ ] **Guest reboot** (`reboot` in the node VM): pods come back; volumes are staged again (attach answers
  `alreadyAttached`, the mount is the same filesystem); no orphan.
- [ ] **VM Off** (Stop-VM -TurnOff) with a StatefulSet pod on it: force-delete the pod
  (`kubectl delete pod --force --grace-period=0`); the replacement on another node gets `volumeInUse` naming the old
  VM until its lease lapses or the VM's disks are detached on its host (stuck-volume runbook), then stages.
- [ ] **Host failure** (power off a Hyper-V host in a failover cluster): the node VM restarts on another host; its
  agent there serves it (same storage ID); volumes stage again; leases from the dead host expire.
- [ ] **Transient CSV error during attach and delete** (e.g. move the CSV's owner node, or pause the CSV, while a PVC
  is created/deleted): NodeStage returns `Unavailable`/`Aborted` and retries; DeleteVolume returns `Unavailable` and
  the VHDX is deleted on a later retry (never orphaned).
- [ ] **Gen1 VM or no SCSI controller**: NodeGetInfo fails `Unavailable` with the "add a SCSI controller" message and a
  `NoFreeScsiSlots` event.
- [ ] **DaemonSet rollout during a stage** (`kubectl -n $NS rollout restart ds/$DS` while a large volume's mkfs runs):
  the old pod finishes the mkfs within its grace period (or refused to start it), the new pod's NodeStage joins after
  the flock is released; no interrupted-mkfs volume.
- [ ] **Agent service stopped** on a host (`Stop-Service HyperVolumeAgent`) for 2 minutes: that node's `readyz`
  fails (`agent: …`), stages fail `Unavailable`, nothing is detached; after `Start-Service` everything recovers without
  restarting the driver.

## 5a. Agent command line and single instance (plan 01; elevated PowerShell on a host, `$agent` as in M1)
- [ ] After installing the new MSI: `sc.exe qc HyperVolumeAgent` shows `BINARY_PATH_NAME` ending in
  `HyperVolume.Agent.exe" run`.
- [ ] Service running: `& $agent` prints the help summary, exit 0 (`$LASTEXITCODE`), no listener started (a vsock ping
  from a guest is still answered by the service only); `& $agent pol list` prints `Unknown command 'pol'.` and the
  summary on stderr, exit 2; `& $agent auth --help` prints the auth usage, exit 0.
- [ ] Service running: `& $agent run` is refused with "another agent instance is already running", exit 1; the service
  is unaffected (vsock ping still answered); no `agent-YYYYMMDD_001.log` appears in the log folder.
- [ ] `& $agent run` from an **unelevated** prompt: refused ("must run elevated"), exit 1, before the lock is touched.
- [ ] `Stop-Service HyperVolumeAgent`, `& $agent run` in a console, then `Start-Service HyperVolumeAgent` in another:
  the service fails to start, with the Fatal in the Application Event Log (source "HyperVolume Agent"); Ctrl+C the
  console, then the service starts.
- [ ] Restart and upgrade race: `1..10 | % { Restart-Service HyperVolumeAgent }` with no failure (each start waits up
  to 10 s for the stopping process to release the instance lock), and install the same MSI over itself
  (`msiexec /i <msi> REINSTALL=ALL REINSTALLMODE=vamus /qn`, then a MajorUpgrade from the previous build) with no
  rollback and the service Running afterwards.
- [ ] Kill the console agent with Task Manager (or `Stop-Process -Force`), then start the service: it starts and logs
  a Warning that the previous instance ended without releasing the instance lock.
- [ ] Squatting: a non-admin user can't create `Global\HyperVolume.Agent` from an interactive session
  (`SeCreateGlobalPrivilege`); and with the service stopped, a scheduled task running as a non-admin user in session 0
  that creates a mutex of that name and sleeps makes `Start-Service` fail with "an object named
  Global\HyperVolume.Agent exists and isn't owned by SYSTEM or Administrators" in the Event Log (never starts silently).
- [ ] With the service running, check the mutex is owned by Administrators with only SYSTEM + Administrators full
  control (e.g. Sysinternals `accesschk -o \BaseNamedObjects\HyperVolume.Agent` or Process Explorer's handle
  view), and that an elevated console's `run` reports "already running", not the squatting message, both ways round
  (service first, console first).

## 5b. Agent command-line colour (plan 02; elevated PowerShell on a host, `$agent` as in M1)
- [ ] Server 2022/2025 classic conhost (`powershell.exe` from Start, not Windows Terminal): `& $agent auth show-key`
  shows the key in bold green, `Pool:`/`Key:`/`Created:` dim, the kubectl/PowerShell steps cyan; with an untrusted key
  file (or a pool with no key) the `Refused:`/error text is red. After the command exits the console works normally:
  typed text and later output in the default colour, the console mode restored (no lingering colour, no stray escape
  characters from other programs).
- [ ] Windows Terminal (PowerShell 7 and 5.1 profiles, a dark and a light theme): the same.
- [ ] `& $agent auth show-key > k.txt`: `k.txt` has no escape characters (`Format-Hex k.txt | Select-String 1B` finds
  nothing), and any warning on stderr is still coloured on the console.
- [ ] `Enter-PSSession` to the host, `& $agent auth list`: plain, readable (no escape codes).
- [ ] `$env:NO_COLOR=1; & $agent pool list`: plain. `Remove-Item env:NO_COLOR; & $agent --no-colour pool list` and
  `& $agent --no-color pool list`: plain. `& $agent pool list --no-colour` is a usage error (the flag only goes before
  the command). `& $agent help` lists `--no-colour, --no-color` under Options.
- [ ] `& $agent pool list`: in the `limits:` lines the open-state words (`unlimited`, `no cap`, `no limit`,
  `not suspended`, also `enabled`/`true`/`no key yet`) read clearly in magenta on Windows Terminal (dark and light
  themes) and on the classic blue PowerShell 5.1 console; set values are bold; `SUSPENDED`/`DISABLED` yellow. If
  magenta is hard to read on the blue background, the plan's fallback is `Setting` → bright cyan (96) and
  `Command` → plain bold (1), in `Cli/CliStyle.cs` (record the choice in plan 02; not underline).
- [ ] Classic blue PowerShell 5.1 console background: dim (`Pool:` labels, timestamps in `auth list`) and bright blue
  (`Note:` lines, "nothing changed") are readable; if dim isn't, map `Dim`/`Label` to plain in `Cli/CliStyle.cs`.
- [ ] Ctrl+C during a slow `& $agent pool list` (many volumes, or Hyper-V slow): the prompt comes back in the default
  colour, no raw `←[…m` text appears, and the console still interprets later output normally (VT processing is
  deliberately left on after Ctrl+C).
- [ ] `& $agent run` in a console: Serilog's coloured log as before; with `$env:NO_COLOR=1` (or `& $agent --no-colour
  run`, or `& $agent run > run.log`) the console log has no colour.

## 5c. Agent `logs` command (plan 03; PowerShell on a host, `$agent` as in M1)
- [ ] With the service running, `& $agent logs` opens at the newest lines, `g` goes to the oldest, `/lease` finds and
  highlights (inverse), `n` moves to the next match, `q` restores the console exactly, on classic conhost (Server 2022 and
  2025) and in Windows Terminal. Resize the window, then press a key: the view re-wraps.
- [ ] `& $agent logs tail` while the agent works: new lines appear within ~0.5 s; run `& $agent pool list` in another
  window: its audit lines appear interleaved with `audit-…:` prefixes.
- [ ] A size roll during `logs tail` (`FileSizeLimitMB` 1 on a test host, restart the service): the `_001` file is picked
  up, no lines lost or doubled.
- [ ] Reading never blocks the service's writes: no `agent-…_001.log` appears because of us; the sink keeps writing while
  `logs` holds the file open in the pager (and while `logs tail` polls).
- [ ] As a non-admin user: `logs` works if Users can read the folder; otherwise a clear "run elevated" per file (or for
  the folder, exit 1).
- [ ] `& $agent logs --since 1h > out.txt`: no escape characters in `out.txt` (`Format-Hex out.txt | Select-String 1B`
  finds nothing), every line starts with its file's name.
- [ ] Ctrl+C in the pager (quits) and in `logs tail` (exit 0): console mode, colours and cursor restored. `logs` with
  stdin redirected (`'' | & $agent logs`) streams instead of paging. `$env:NO_COLOR=1; & $agent logs`: the pager still
  opens, without colour.
- [ ] `& $agent logs list`: the folder, both kinds with sizes and first/last times, and the level/retention/roll line.
- [ ] Ctrl+Break in the pager: the alternate screen is left, the cursor shown, the prompt usable. Ctrl+C during a long
  `logs` read (before the pager opens): the progress line is cleared, exit 0, no stack trace.
- [ ] While the service writes, `logs list` sizes and `logs tail` keep up although `Get-ChildItem` shows a stale size
  for the open `agent-*.log` (NTFS updates the listed size lazily): the command uses the open handle's length.

## 5d. Agent log levels in cluster.json (plan 04; elevated PowerShell on a host, `$agent` as in M1)
- [ ] Two hosts: `& $agent logs level debug` on host A; within `ClusterConfigPollSeconds` both agents log
  `Log level now Debug (cluster.json, until …)` and then Debug lines, with no restart (service PID unchanged:
  `(Get-CimInstance Win32_Service -Filter "Name='HyperVolumeAgent'").ProcessId` before and after).
- [ ] `& $agent logs level verbose --host hv02 --for 5m`: only hv02 goes Verbose; after 5 minutes (and up to 30 s more)
  it logs `Log level back to … the cluster.json setting expired at …` and stops writing Verbose lines.
- [ ] `& $agent logs level reset --all`: both hosts back to their `agent.json` level (`logs level` and `logs list` show
  `(agent.json)`).
- [ ] While at Verbose, run a full PVC lifecycle from a guest and search every log for the pool key and its first 8
  characters (`& $agent logs --grep <first 8>`, and `Select-String` over the log folder): nothing.
- [ ] `& $agent logs level` right after a change: hosts that haven't polled yet show `not applied yet on <host>`; the
  guests' handshakes report `configOutOfSync` meanwhile (at most one `AgentWarning` Node event per 30 min).

## 5e. Agent support snapshot (plan 05; elevated PowerShell on each host, `$agent` as in M1)
- [ ] Two-node cluster, root on a CSV: `& $agent support snapshot` on both; `& $agent support list` shows both (sizes,
  `complete`, failed-collector counts); `& $agent support pack` on one writes a zip with both hosts' folders,
  `cross-host.txt`, `held-by-host.txt` and `pack.txt`; open it and read each host's `summary.txt`.
- [ ] Search the whole unpacked zip (and the `logs.zip` inside each snapshot, unpacked) for each pool's key and its
  first 8 characters (`Select-String -SimpleMatch -Path <unpacked>\* -Pattern <key>` recursively): no hits.
- [ ] Take the CSV offline (or rename the marker): the snapshot goes to `%ProgramData%\HyperVolume\support` with the
  reason in yellow, and nothing is created under the root.
- [ ] On a node whose cluster service is stopped: the `cluster` and `eventlog.failoverclustering` collectors end
  `skipped` or `failed` within their timeout and the snapshot is still written. `root\MSCluster` with packet privacy
  (amendment 19) works on a healthy node; note which `MSCluster_ClusterSharedVolume` properties exist (the collector
  picks `Name`, `VolumeName`, `OwnerNode`, `FaultState`, `BackupState`, `RedirectedAccess`, `State`) and that
  `cluster\cluster.json`'s `vhdRootCsv` names the CSV holding the root.
- [ ] `icacls <VhdRoot>\_support`, a snapshot folder, `%ProgramData%\HyperVolume\support`, `...\support\packs` and a
  pack zip: SYSTEM + Administrators only, protected (no inherited Authenticated Users / Users), owner Administrators.
- [ ] Pre-create `_support` as a non-admin user (or add `Users:(M)` to it): `support snapshot` uses the local folder,
  says why, and doesn't re-permission `_support`; `support pack` and `clean` skip it with a warning.
- [ ] A junction inside a snapshot folder pointing at `_keys` (`New-Item -ItemType Junction`): `support pack` and
  `support clean` warn and never follow it.
- [ ] Snapshot while the service writes logs at Debug (`& $agent logs level debug`): no sharing violation in either,
  the service unaffected (`LeaseContended` never logged).
- [ ] Timing: a full snapshot with 14 x 50 MB logs; note duration and `logs.zip` size here.
- [ ] Check the Windows-only parts against the real host: `agent\service.json`'s `failureActions` matches
  `sc.exe qfailure HyperVolumeAgent`; `agent\install.json` finds the MSI by its UpgradeCode (packed GUID) with the
  right version; `hyperv\guest-services.json` shows the agent's service ID registered; the Hyper-V VMMS, Worker and
  StorageVSP channels are read (names right) and filtered to HyperVolume's VMs; `hyperv\vms.json` has generation,
  configuration version, processors and memory for each VM; `host\network.json` and `host\storage.json` are filled.
- [ ] Review fixes (Windows-only parts): a junction at `_hosts` or `_config` pointing at `_keys` is reported and not read,
  and no key file's SHA-256 appears in `manifest.json` (checks the path a handle really reaches,
  `GetFinalPathNameByHandle`, on a CSV path); `--out` into a folder Users can write is refused; while a snapshot runs,
  renaming or deleting its `.partial` folder fails (held open without delete sharing); Ctrl+C mid-snapshot and
  mid-pack leaves no `.partial` folder or zip; `host\network.json` has `Speed`/`DriverVersionString` per adapter and
  IP addresses (the CIM `MSFT_NetIPAddress` property names).
- [ ] `--volume <pv name>`: `view\volume-<pv name>.txt` has the volume's entry and its agent log lines; it is first in
  `summary.txt`. Rename a `.vhdx` from another node mid-snapshot (or put the CSV into redirected access on one node): the
  view shows `?` or the disagreement in `cross-host.txt`, never a wrong `NO`.

## 5f. Stuck VMMS and Saved VMs (plan 06; elevated PowerShell on the hosts, `$agent` as in M1)
Volume on a node VM of `setup2` ("Test VM 2"), a second node on `setup`. Each item's agent log lines are in
`& $agent logs --since 30m --level inf`.

- [ ] **Saved hole closed:** `Save-VM "Test VM 2"` → `volume show` on `setup2`: `held while the VM is saved: expires never
  (pinned at …, vmSaved)`, `Verdict: held while Test VM 2 is saved`. `Stop-Service HyperVolumeAgent` on `setup2` for 5
  minutes (> TTL): the lease is still live (`volume show` from `setup`); a pod forced onto `setup`'s node →
  `volumeInUse` naming the saved VM ("… while that VM is saved"; before plan 06 the attach succeeded). Start the agent,
  `Start-VM "Test VM 2"` → lease back to 120 s (Information "back to the normal TTL"); data intact.
- [ ] **Stuck VMMS:** suspend `vmms.exe` (`pssuspend vmms`, or `Suspend-Process`). Within one cycle a Warning, by the
  second the Error "Hyper-V isn't answering"; the CSI raises an `AgentWarning` Node event (`hyperVUnavailable`);
  `_hosts\setup2.json` has `hyperVUnavailableSinceUtc`. After 5 minutes `volume show` (from `setup` if this CLI hangs too)
  shows the lease still renewed and "setup2's agent can't list its VMs since …"; an attach from `setup` → `volumeInUse`
  (not a Hyper-V "in use" error). Resume VMMS → "Hyper-V answers again", normal cycles.
- [ ] **Each CIM operation under a suspended `vmms`:** a listing (the reconciler), `GetInstance` (a job poll: resize a
  volume while suspending mid-job) and `InvokeMethod` (an attach) each return `timedOut` within
  `Agent:HyperVTimeoutSeconds` (+5 s); note whether MI honoured the timeout or the guard abandoned the call (Warning
  "didn't return within … and was abandoned"); no growing number of agent threads (Task Manager → Details → Threads).
- [ ] **Agent restart during stuck VMMS:** suspend VMMS, `Restart-Service HyperVolumeAgent`: Warning "holding this host's N
  live lease(s) … taken from the lease files"; leases still renewed; an expired one isn't revived.
- [ ] **Requests during stuck VMMS:** a NodeStage on that host's VM → `Unavailable` (agent `notReady`) within ~30 s,
  retried; no hung requests in the agent log.
- [ ] **Manual release:** with the VM deleted while saved (`Remove-VM` after `Save-VM`; or `Remove-VMHardDiskDrive` from a
  saved VM first: note whether Hyper-V allows removing a disk from a saved VM) → Warning "pinned … no longer on this
  host … volume release-lease"; `volume release-lease --name <pv> --confirm` refuses while the VM is present and saved
  with the disk; after `Remove-VM` it releases it, and the audit log has the Warning with the full lease. On a failover
  cluster: refused while a cluster VM resource for it exists (`--force` overrides).
- [ ] **Saving longer than the TTL** (a large-memory VM, or throttled storage): the lease stays live (renewed while
  `Saving`), then pinned once `Saved`.
- [ ] **FastSaved:** what `EnabledState` a fast-saved VM reports (32779 expected → pinned) and whether `vmwp` keeps the
  disk open meanwhile (`Get-Process vmwp` / handle).
- [ ] **Discarding saved state:** which of `Remove-VMSavedState` and `Stop-VM -TurnOff` works on a saved node VM; both
  should leave it Off → disk detached, lease released within one cycle.
- [ ] **Host reboot, default stop action (Save):** `sc.exe queryex HyperVolumeAgent` lists `ACCEPTS_PRESHUTDOWN`, and the
  preshutdown timeout is 30 s (MSI `ServiceConfig PreShutdownDelay`; registry
  `HKLM\SYSTEM\CurrentControlSet\Services\HyperVolumeAgent\PreshutdownTimeout` = 30000); reboot `setup2` with a Save-action node VM →
  the agent log has "PRESHUTDOWN: pinning …" and "pinned the lease … automatic stop action is Save"; the lease stays
  pinned throughout (check from `setup`); an attach from `setup` is refused; after the reboot the VM resumes and the
  lease unpins. The shutdown isn't delayed beyond 30 s. The handshake warning `vmAutomaticStopSaves` and the agent
  Warning name the VM before the reboot.
- [ ] **Host reboot, `-AutomaticStopAction ShutDown`:** the VM shuts down cleanly, nothing is pinned, its disks are
  detached and leases released after the host is back.
- [ ] **Quick migration of a saved VM** (failover cluster): the destination re-pins the lease with its own host name;
  the source never takes it back.
- [ ] **`vmwp` kill recovery** (runbook §11 step 2) with VMMS suspended: the VM goes off; `release-lease --force` frees the
  volume; after VMMS resumes the agent detaches the disk from the Off VM.
- [ ] **Cross-host lock check** (informs the risk): with leases forcibly lapsed (agent stopped > TTL) and the VM
  **Running**, an attach from the other host fails with Hyper-V's in-use error.
- [ ] `PreshutdownTests` and `HyperVGuardTests.CimOptions_CarryTheTimeoutAndTheToken` pass on Windows (they skip on Linux).

## 6. Results
Record per item: date, Kubernetes version, kernel, host build, image digest, pass/fail, notes. Failures become issues
or plan items before Stage 11.
