# HyperVolume Agent: independent code review

Scope: `src/HyperVolume.Agent`, `tests/HyperVolume.Agent.Tests`, and the parts of `src/HyperVolume.Protocol` / `src/HyperVolume.Transport` the agent uses. Authorisation work (pool key files, `authKey`, `ping`, `auth` commands, rate limiting) was out of scope and ignored. `src/HyperVolume.Csi` was not reviewed. Nothing was built or run. Every finding below was checked against the code. Anything that depends on how Hyper-V, WMI, CSV or Windows actually behave is marked **verify on a real host**.

Line numbers are from the tree as read on 2026-12-02. Another agent was editing at the same time, so some lines may have moved.

## Summary

The agent is carefully designed. Names are validated rather than sanitised. Paths are always built from the socket VM ID and the caller's pool. Lease read-modify-write happens under an exclusive handle, with `CreateNew` for the cross-host race. Checkpoint chains are detected conservatively. Every catch-all is in the right place, so no single request or volume can kill the listener or a reconcile cycle. I found no way for a request to delete, attach or read a volume outside the caller's pool, or to act for a VM other than the socket's.

The main risks are about **time**: state that goes stale between a decision and the action taken on it, and work that has no upper bound on how long it takes.

1. The reconciler removes disks from VMs that were Off **when the cycle listed them**. It never re-checks the state, so a VM started in the meantime can have a disk hot-removed while it runs (AR-001).
2. No WMI call has a timeout except job polling. Volume locks are held across those calls, and lease renewal depends on a single sequential reconcile cycle. A hung `vmms`/WMI provider, or just a slow cycle, therefore stops lease renewal for every volume on the host. Leases of running VMs then expire, and the only thing preventing a double attach is Hyper-V's exclusive open (AR-002, AR-003, AR-004). CLAUDE.md says never to rely on that on purpose.
3. Request authorisation (which pool a VM is in, and whether it is allowed at all) comes from the reconciler's cached inventory. Nothing bounds how old that cache can be (AR-005).

**Overall risk: Medium-High.** None of the findings is a confirmed data-loss bug under normal conditions. However, AR-001 can hot-remove a disk from a running guest, and AR-002/AR-003 can let leases lapse on a busy or unhealthy host. Both are realistic on production Hyper-V clusters, and both must be checked on a real host before relying on the agent.

**Findings by severity:** Critical 0 · High 2 · Medium 7 · Low 13 · Info 3 (25 total).

---

## Findings

### AR-001: Reconciler can hot-remove a disk from a VM that was started after the cycle listed it
- **Severity:** High (**verify on a real host**)
- **Files:** `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:210` (one listing per cycle), `:586-591` (Off → `HandleOffVmAsync`), `:727-741`; `src/HyperVolume.Agent/HyperV/CimHyperVHost.cs:40-86` (`RemoveDiskAsync`)
- **What's wrong:** VM state is read once, at the start of the cycle (`GetVirtualMachinesAsync`, line 210). Each volume is then processed in sequence. For a VM that was `Off` in that listing, `HandleOffVmAsync` calls `RemoveDiskAsync`, which goes straight to `RemoveResourceSettings`. Nothing re-reads `EnabledState` before the removal: not the reconciler, and not `CimHyperVHost`. The `VolumeLocks` change stamp only protects against agent requests, not against VM state changes. The test fake (`tests/.../TestSupport.cs:154-172`) removes disks whatever the VM's state, so no test can catch this.
- **Failure scenario:** An admin, a cluster failover or an automation script runs `Stop-VM` then `Start-VM` on a k8s node. The cycle lists the VM during its brief Off window. Before the reconciler reaches that volume, the VM is started again. The gap can be long: the cycle does WMI chain walks, size reads and lease I/O for every volume first, and each earlier off-VM removal can wait up to 2 minutes for its job. Hyper-V supports SCSI hot-remove on running Gen2 VMs, so `RemoveResourceSettings` probably succeeds (**verify on a real host**, including during `Starting`, EnabledState 10/32770). The guest loses a disk that is mounted, or about to be mounted. Writes in flight are lost and the filesystem can be corrupted. Afterwards the reconciler also releases the lease.
- **Fix:** Inside `RemoveDiskAsync`, in the same CIM session and immediately before each `RemoveResourceSettings`, re-read `Msvm_ComputerSystem.EnabledState`. Proceed only if it is exactly 3 (Off). Otherwise return a distinct `VmNotOff` result, and have the reconciler skip the volume until the next cycle. Ideally the reconciler's off-VM path should also take the per-VM `VmLocks` lock. Add a test where the fake VM changes from Off to Running between the listing and the removal.

### AR-002: No timeout on any WMI query or method call; locks are held across them
- **Severity:** High (**verify on a real host**: MI's default operation timeout for local sessions)
- **Files:** `src/HyperVolume.Agent/HyperV/CimHyperVHost.cs:26-38, 40-86, 239-288, 334-335, 386-387`; `src/HyperVolume.Agent/HyperV/CimHyperVHost.Disks.cs:25-117`; `src/HyperVolume.Agent/Volumes/VolumeLocks.cs:13-18` (`AcquireAsync`, no timeout); `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:272`; `src/HyperVolume.Agent/Handlers/VolumeRequestHandler.cs:72-73, 127, 192`
- **What's wrong:** `CimSession.Create(null)`, `QueryInstances`, `InvokeMethod` and `GetInstance` are all called without `CimOperationOptions` (no `Timeout`) and are blocking. `Task.Run(..., cancellationToken)` only cancels *before* the work starts. Only `WaitForJob` has a deadline. Request handlers hold the in-process volume lock (and sometimes the pool and per-VM locks) for the whole of these calls. The reconciler waits for each volume lock with no timeout, and works through volumes one at a time.
- **Failure scenario:** `vmms` or the WMI provider hangs, which does happen on busy or failing hosts. An attach request blocks inside `QueryInstances` while holding the volume lock for `prod/pvc-a`. The next reconcile cycle blocks forever at `volumeLocks.AcquireAsync(prod/pvc-a)`. No lease on the host is renewed again. After TTL (30-120 s) every running VM's leases look expired to the other hosts, and any CSI retry elsewhere can take them over. Hyper-V's exclusive open is then the only guard. Also: connection slots fill up with stuck requests, and shutdown can't finish (`ShutdownTimeout` is 15 s, and these calls ignore cancellation).
- **Fix:** Create sessions and operations with `CimOperationOptions { Timeout = ... }` (for example 30-60 s for queries) and pass a `CancellationToken` to the MI async APIs, so cancellation actually reaches WMI. Put a deadline on the whole of each `IHyperVHost` call and turn a timeout into `HyperVError`. Give `VolumeLocks.AcquireAsync` an optional timeout. The reconciler should skip a volume whose lock is busy (log Debug, try next cycle) instead of waiting, so one stuck volume can't stop renewals for the others. Consider renewing leases in a separate loop that is not blocked by removals or WMI chain walks (see AR-003).

### AR-003: Lease renewal is coupled to one sequential cycle whose duration can exceed the TTL
- **Severity:** Medium
- **Files:** `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:228-291, 668-687`; `src/HyperVolume.Agent/HyperV/CimHyperVHost.cs:23` (2-minute job timeout); validation allows `TtlSeconds` 30, `RenewIntervalSeconds` ≤ TTL/3
- **What's wrong:** Even without a hang, one cycle does all of the following in sequence: a full VM listing, a chain bind for every attached disk, a child scan of every pool, size reads, then for each volume (in name order) waiting for its lock, reading its lease, and possibly a `RemoveDiskAsync` whose two jobs can each take up to 2 minutes. Renewal for volume `z…` only happens after everything before it. A request holding a volume lock (an attach can be up to three 2-minute jobs) delays every volume after it. Nothing checks how long a cycle took against the TTL, and nothing reports it.
- **Failure scenario:** With TTL 30 s and renew 10 s, which the validator allows, one slow off-VM removal or one slow attach is enough for leases later in the order to expire while their VMs are running. A pod moved to another host then attaches successfully as far as the lease is concerned, and is stopped only by Hyper-V's lock.
- **Fix:** Renew leases first, in their own pass, before any removal or chain walk, or in a separate timer. Warn when a cycle takes longer than `RenewInterval` and log an Error when it gets close to TTL − RenewInterval. Consider a larger minimum TTL (for example ≥ 4 × the worst-case job time) or bounding how many removals one cycle does.

### AR-004: Leases of running VMs are deliberately left to expire (not allow-listed, cross-pool, refused, transitioning)
- **Severity:** Medium
- **Files:** `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:548-558` (not allowed → `continue`), `:560-565` (Transitioning/Unknown → `continue`), `:593-603` (cross-pool/refused → `continue`)
- **What's wrong:** In each of these cases the reconciler "changes nothing", which also means it stops renewing a lease it, or another agent, took earlier. The disk stays attached to a running VM while its lease expires after TTL. `cluster.json` is hot-reloaded and shared, so one edit to `AllowedVmNamePatterns` or `Pools`, or one re-tag of a VM's Notes, does this on every host at once. A VM stuck in a transitional state (for example 32771 Snapshotting during a long backup checkpoint, or a hung Stopping) has the same effect.
- **Failure scenario:** An admin narrows `AllowedVmNamePatterns` to `k8s-prod-*`, but the running nodes are named `K8S-Prod…`. Matching is case-insensitive, so suppose instead a typo such as `k8s-prd-*`. The running nodes' leases expire within TTL and their disks stay attached. On another host, a VM that is still allowed and is in the same pool tries to attach one of them. The lease is free, so `TryAcquire` succeeds, and only Hyper-V's open lock (**verify on a real host**) stops a double attach. CLAUDE.md: "Never rely on it on purpose."
- **Fix:** Keep *renewing* (but not acquiring) a lease that is already owned by a VM which still has the disk attached and is not Off, whatever its allow-list or pool status. "Change nothing" should mean "don't detach, don't take over", not "let the lease lapse". For Transitioning/Unknown VMs that already own the lease, renew it as well.

### AR-005: Pool and allow-list decisions for requests come from an inventory with no age limit
- **Severity:** Medium
- **Files:** `src/HyperVolume.Agent/Handlers/CallerPools.cs:23-34`; `src/HyperVolume.Agent/Handlers/VolumeRequestHandler.cs:58-116` (create never lists VMs), `:460-479`; `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:210-220, 316` (an error leaves the old snapshot); `VolumeInventorySnapshot.TakenUtc` is never read
- **What's wrong:** `Resolve` takes the caller's pool and refusal status from `inventory.Current`. That snapshot is only replaced when a cycle finishes successfully. If Hyper-V listing fails, the root is unavailable or the reconciler is stuck (AR-002), the old snapshot stays in use indefinitely. Attach, detach, resize and delete already fetch a fresh VM listing, with Name and Notes, but don't re-run `PoolCatalog.Assign` on it. Create does no fresh lookup at all.
- **Failure scenario:** A compromised node is removed from the allow-list, or re-tagged out of `prod-k3s`. While the reconciler is stalled, or WMI listing keeps failing in the reconciler but not in the handler, the VM can still create and delete volumes in `prod-k3s`. That breaks "The Agent only touches VMs on a configured allow-list" and weakens the pool trust boundary.
- **Fix:** Where a fresh listing already exists, recompute `pools.Assign(me.Name, me.Notes)` and require it to match the snapshot (otherwise `notReady`). For create, either do the fresh lookup too or refuse when `inventory.Current.TakenUtc` is older than a few reconcile intervals.

### AR-006: One VM can take every connection slot on the host
- **Severity:** Medium (may overlap with the rate-limiting work under way, which only slows clients down and doesn't cap connections)
- **Files:** `src/HyperVolume.Agent/Sockets/HyperVSocketListener.cs:17` (`MaxConcurrentConnections = 128`, host-wide), `:78-84`; `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:25-37, 53-54`
- **What's wrong:** The cap is global, not per VM. The idle timeout applies per line, and a blank line (or any cheap request) starts a new 30-second window, so a connection can stay open forever.
- **Failure scenario:** A compromised guest in pool A opens 128 connections and sends `\n` every 25 s. Every other VM on the host, in any pool, is refused (`Refused connection: 128 connections already open`), so NodeStage and NodeUnstage fail across clusters. That is a cross-pool effect, which the trust-boundary invariant exists to prevent.
- **Fix:** Cap connections per caller VM ID (for example 4-8), cap each connection's total lifetime, and don't reset the idle timer on blank lines.

### AR-007: A WMI job timeout is treated as a definite failure while the job may still finish
- **Severity:** Medium (**verify on a real host**)
- **Files:** `src/HyperVolume.Agent/HyperV/CimHyperVHost.cs:356-384` (`WaitForJob` returns an error at the deadline; the job keeps running); `src/HyperVolume.Agent/HyperV/CimHyperVHost.Disks.cs:148-175` (a failed drive add is retried at a new slot), `:185-195` (a failed disk add removes the drive); `src/HyperVolume.Agent/Handlers/VolumeRequestHandler.cs:209-212` (lease released on `HyperVError`)
- **What's wrong:** A timed-out `AddResourceSettings` for the drive gets the same treatment as a rejection, so attempt 2 re-scans and can add a **second** drive. If both jobs complete, an empty drive is left behind. A timed-out disk (SASD) add makes the code remove the drive and return `HyperVError`, and the handler then releases the lease it took. The original job can still complete and leave the disk attached to the running VM with no lease. Cancellation on shutdown (`ThrowIfCancellationRequested` in `WaitForJob`) skips the empty-drive cleanup completely.
- **Failure scenario:** On a slow host the disk-insert job takes more than 2 minutes and then succeeds. The disk is attached and the lease is deleted. Until the next reconcile cycle acquires it again, another host can take the lease and attempt an attach, guarded only by Hyper-V's lock. The guest also received `hyperVError`, and CSI may retry or give up while the disk sits attached.
- **Fix:** Return a distinct `JobTimedOut` result. On timeout, don't retry the drive add and don't release the lease: re-list, and decide from what Hyper-V actually has. Cancel the job (`RequestStateChange`) or wait for it to finish before cleaning up.

### AR-008: Attachments are recognised only by exact root spelling; a mismatch releases leases of running VMs
- **Severity:** Medium (**verify on a real host**: how Hyper-V reports `HostResource` after live migration and for paths it was given)
- **Files:** `src/HyperVolume.Agent/Volumes/VolumeFiles.cs:98-118` (`TryGetManagedVolume`: the parent must equal the configured root), `:132-162` (`NormalisePath` doesn't resolve symlinks, junctions, 8.3 names or volume GUID paths); `src/HyperVolume.Agent/Checkpoints/CheckpointInspector.cs:120-130`; `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:609-614` (step 5); `src/HyperVolume.Agent/Handlers/VolumeRequestHandler.cs:416` (delete's holder check)
- **What's wrong:** `VhdRoot` is set per host in `agent.json`. Nothing makes all hosts spell it the same way, and the `_hosts` sync check compares the config hash and storage ID, not the root path. A disk attached on host A as `C:\ClusterStorage\Volume1\hv\…` and live-migrated to host B, where VhdRoot is configured as `\\?\Volume{guid}\hv`, `D:\hv` (a symlink) or an 8.3 form, fails `TryGetManagedVolume` on B and is classed as unmanaged. The same happens to any disk the listing leaves out (for example `QueryMachines` silently skips disks whose controller doesn't resolve, `CimHyperVHost.cs:168-177`).
- **Failure scenario:** On host B the lease's owner is a local VM that "doesn't have the disk", so step 5 **releases the lease of a running VM**. Another host's VM can then take it. Delete on B also doesn't see the attachment. A running VM is stopped by the sharing violation, but a VM that is Off has its disk deleted from under its configuration.
- **Fix:** Canonicalise the root at startup (resolve the final path with `GetFinalPathNameByHandle`, reject a root that is or contains a reparse point) and publish the canonical root and the storage ID in `_hosts`. Warn when another live host's canonical root differs. In `TryGetManagedVolume`, compare canonical forms. As a fallback, when a local VM has a disk whose file *name* matches a leased volume but whose path doesn't match, don't release the lease.

### AR-009: No reparse-point checks, and VhdRoot itself keeps inherited (possibly writable) ACLs
- **Severity:** Medium (defence in depth: needs write access to VhdRoot on the host)
- **Files:** `src/HyperVolume.Agent/Storage/VhdRootMarker.cs:48` (`Directory.CreateDirectory(root)`, inherited ACL); `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:333-354` (any validly named subfolder is a pool); `src/HyperVolume.Agent/Pools/PoolFolders.cs:62-65` (`Directory.Exists` follows junctions); there is no `ReparsePoint`/`LinkTarget` check anywhere in `src`
- **What's wrong:** Only pool folders and reserved folders get the SYSTEM + Administrators ACL. On a CSV, the inherited ACL of the root usually lets Users create folders, and creating a directory junction needs no privilege. A junction `VhdRoot\prod-x → C:\ClusterStorage\Volume1\VMs` (or → another pool's folder) is treated as a pool folder. The agent runs as LocalSystem, follows it, and will create, resize or **delete** `<name>.vhdx` files in the target for any VM tagged `hypervolume:pool=prod-x` (implicit pools are on by default).
- **Failure scenario:** A low-privileged host user, or a compromised service account, plants the junction. A node in an implicit pool then deletes `VMs\<name>.vhdx` (an OS disk with a matching name, if not open) or reaches into another pool's folder. That breaks "only under the configured root" and pool isolation.
- **Fix:** `configure` should apply the restricted ACL to VhdRoot itself (or at least verify it and warn). The reconciler and `PoolFolders.Ensure` should refuse any pool folder, or volume/lease file, that has `FileAttributes.ReparsePoint`, and the root path should be checked the same way (see AR-008).

### AR-010: Unhandled I/O exceptions on some request paths become a non-retryable `internalError`
- **Severity:** Low
- **Files:** `src/HyperVolume.Agent/Pools/PoolQuotaLock.cs:40-57` (only sharing violation and access denied are caught; `DirectoryNotFoundException` and other `IOException`s escape); `src/HyperVolume.Agent/Pools/PoolCapacity.cs:56` (`EnumerateFiles` while the folder vanishes); `src/HyperVolume.Agent/Handlers/PoolRequestHandler.cs:104-110, 131` (`file.Length` on a file deleted mid-listing)
- **What's wrong:** If the CSV goes offline between the root check and these calls, the exception reaches `RequestDispatcher`'s catch-all and comes back as `internalError`. CLAUDE.md treats that as non-retryable, whereas `vhdRootUnavailable`/`notReady` are retryable.
- **Fix:** Catch `IOException`/`UnauthorizedAccessException` and map them to `vhdRootUnavailable` (`DirectoryNotFoundException`) or `notReady`.

### AR-011: Delete checks the lease and the file system separately, so a cross-host race is possible
- **Severity:** Low
- **Files:** `src/HyperVolume.Agent/Handlers/VolumeRequestHandler.cs:401-441`
- **What's wrong:** The lease is read under its exclusive handle (`ReadAsync`), the handle is closed, and `File.Delete` runs afterwards. `VolumeLocks` is in-process only. Another host can create the lease and start an attach in that gap. If Hyper-V hasn't opened the file yet, the delete succeeds and the other host's attach fails.
- **Failure scenario:** Unlikely under Kubernetes semantics (DeleteVolume only after the PV is released), but it breaks the "deleted only when nothing holds it" invariant in letter.
- **Fix:** Hold the lease file open exclusively (or write a short-lived tombstone lease) across `File.Delete`, then delete the lease file.

### AR-012: `RemoveDiskAsync` reports success when it removed nothing, and leaves empty drives behind
- **Severity:** Low (**verify on a real host**)
- **Files:** `src/HyperVolume.Agent/HyperV/CimHyperVHost.cs:59-80`
- **What's wrong:** If the disk's SASD or drive RASD isn't found by the cached InstanceID, or belongs to another VM, the step is skipped silently and the method returns `DiskRemoved`. The detach handler then logs "Detached" and releases the lease, even though the disk may still be attached (for example re-added with a new InstanceID). Separately, if the SASD is removed but the drive removal fails, the empty drive is never cleaned up: `QueryMachines` only lists drives that have a disk, so it keeps a SCSI slot forever.
- **Fix:** After removal, re-query by `HostResource` path for this VM and return success only if the path is gone. List empty synthetic drives on SCSI and clean up ones the agent created.

### AR-013: Detach and reconciler removals don't take the per-VM lock
- **Severity:** Low (**verify on a real host**)
- **Files:** `src/HyperVolume.Agent/Handlers/VolumeRequestHandler.cs:244-254`; `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:730`
- **What's wrong:** Attach serialises per VM (`VmLocks`), but detach of volume B and attach of volume A on the same VM can run `RemoveResourceSettings` and `AddResourceSettings` on one VM at the same time. Hyper-V may reject concurrent configuration changes ("object in current state"), which surfaces as `hyperVError`.
- **Fix:** Take `VmLocks` around `RemoveDiskAsync` too (after the volume lock, as in attach).

### AR-014: In-memory state grows without bound with guest-chosen names
- **Severity:** Low
- **Files:** `src/HyperVolume.Agent/Volumes/VolumeLocks.cs:9, 13, 45, 50`; `src/HyperVolume.Agent/Reconciliation/VirtualDiskSizeCache.cs` (the singleton used by `PoolCapacity`/`PoolRequestHandler` never calls `Retain`)
- **What's wrong:** Every distinct, valid volume name a guest sends (attach, detach, delete, resize or create of a missing name) adds a `SemaphoreSlim` and a change stamp that are never removed. The handler-side size cache keeps entries for deleted files.
- **Failure scenario:** A compromised guest sends millions of `deleteVolume` requests with unique names, and agent memory grows until the process is restarted. Rate limiting slows this down but doesn't bound it.
- **Fix:** Reference-count the keyed semaphores and remove them when they're free. Trim the shared size cache to the files that exist (as the reconciler does with its own cache).

### AR-015: CIM instances and results are not disposed
- **Severity:** Low
- **Files:** `src/HyperVolume.Agent/HyperV/CimHyperVHost.cs:125-160` (every `QueryInstances` result), `:361` (`GetInstance` in the polling loop), `:386-387`; `CimHyperVHost.Disks.cs:121-135, 240-245`
- **What's wrong:** `CimInstance` is `IDisposable` and wraps native MI handles. Every reconcile cycle (by default every 10 s) creates hundreds of them and leaves them to finalizers, and job polling creates one every 250 ms.
- **Fix:** Materialise the needed properties into records and dispose the instances (`using` on each enumerated instance, or dispose them all after projection).

### AR-016: Folder creation can recreate missing parents on the system drive (narrow time-of-check/time-of-use race)
- **Severity:** Low (plausible; **verify on a real host** that `DirectoryInfo.Create(DirectorySecurity)` creates missing parents)
- **Files:** `src/HyperVolume.Agent/Pools/PoolFolders.cs:26, 68-73`; `src/HyperVolume.Agent/Cluster/ClusterConfigManager.cs:306-309`; `src/HyperVolume.Agent/Cluster/HostStatusService.cs:150-155`
- **What's wrong:** The marker is checked, then `Create` runs. If the CSV goes offline in between, the full-path create can make `C:\ClusterStorage\Volume1\hypervolume\<pool>` on the system drive, which breaks "nothing is ever created under VhdRoot while the root is unavailable".
- **Fix:** Create only the last segment: Win32 `CreateDirectory` with a security descriptor, which fails if the parent is missing, or check `Directory.Exists(root)` with a handle-based open of the root held across the create.

### AR-017: Size cache is keyed on directory-entry last-write time, which may lag for files Hyper-V holds open
- **Severity:** Low (**verify on a real host**)
- **Files:** `src/HyperVolume.Agent/Pools/PoolCapacity.cs:56-73`; `src/HyperVolume.Agent/Handlers/PoolRequestHandler.cs:123`; `src/HyperVolume.Agent/Reconciliation/VirtualDiskSizeCache.cs:14-27`
- **What's wrong:** `FileInfo` from `EnumerateFiles` carries the directory entry's timestamps. NTFS/CSV may not update these for a file held open, for example after an online `ResizeVirtualHardDisk` of an attached disk. The cache would then return the old virtual size, so the quota under-counts.
- **Fix:** After a successful resize, invalidate the cache entry for that path, or key on a handle-based `GetFileInformationByHandle` time. Simplest: drop the cache entry in `ResizeAsync`.

### AR-018: Holder checks only see SCSI attachments
- **Severity:** Low
- **Files:** `src/HyperVolume.Agent/HyperV/CimHyperVHost.cs:173-177` (non-SCSI drives skipped); `src/HyperVolume.Agent/Handlers/VolumeRequestHandler.cs:416`
- **What's wrong:** A pool `.vhdx` that an admin manually attached to an IDE controller (Gen1 VM) is invisible to the delete check and to the reconciler. Delete succeeds if that VM is off.
- **Fix:** For holder checks, list every `Microsoft:Hyper-V:Virtual Hard Disk` SASD whatever its controller type; keep the SCSI-only filter for slot logic only.

### AR-019: Leases identify owners by VM ID only; duplicate VM IDs across hosts look like one owner
- **Severity:** Low
- **Files:** `src/HyperVolume.Agent/Leases/Lease.cs:38`; `src/HyperVolume.Agent/Leases/LeaseStore.cs:67-68`
- **What's wrong:** VMs imported with `Import-VM -Copy` without `-GenerateNewId`, or cloned, share an ID. Two such VMs on different hosts both count as owning the lease, so `TryAcquire` returns `AlreadyOwned` and the second host attaches, stopped only by Hyper-V's lock. Live migration needs ID-based ownership, so this is a known limit rather than a bug.
- **Fix:** Document it as unsupported. Detect it: when a renew or acquire finds the lease's `HostName` is another host whose `_hosts` heartbeat is live **and** the local VM isn't migrating in, log an Error.

### AR-020: A faulted background service is ignored; the agent keeps serving with a dead reconciler
- **Severity:** Low
- **Files:** `src/HyperVolume.Agent/Hosting/AgentHost.cs:70`; `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:72-102`
- **What's wrong:** `BackgroundServiceExceptionBehavior.Ignore` means any exception that escapes `ExecuteAsync` outside `RunCycleSafelyAsync` stops the reconciler permanently, with one log line. Examples: from `WhenFirstChecked`, `WarnIfPathsMayBeTooLong`, `PeriodicTimer.Period`, or an `OperationCanceledException` not tied to `stoppingToken`. The listener keeps answering requests with a frozen inventory and leases are no longer renewed. Similarly, a `RegexMatchTimeoutException` from `VmNamePatterns` (100 ms timeout) inside `AssignPool` aborts every cycle before any renewal.
- **Fix:** In the reconciler, catch everything around the loop and restart it after a delay, or call `IHostApplicationLifetime.StopApplication()` so the service-recovery settings restart the process. Treat a regex timeout as "not matched" with an Error.

### AR-021: A guest can flood the log at Warning level
- **Severity:** Low (may be covered by the rate-limiting work)
- **Files:** `src/HyperVolume.Agent/Handlers/RequestDispatcher.cs:42-46`; `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:45`
- **What's wrong:** Every malformed line logs a Warning. Disk use is bounded (rolling, retention), but the audit history rotates away within minutes under a flood.
- **Fix:** Suppress repeats per VM and error code (log a count every N seconds).

### AR-022: A busy storage marker is reported as "needs attention"
- **Severity:** Low
- **Files:** `src/HyperVolume.Agent/Storage/StorageIds.cs:54-64`; `src/HyperVolume.Agent/Storage/VhdRootProbe.cs` (`MarkerUnreadable` → `NeedsAttention: true`)
- **What's wrong:** `Read` opens the marker with shared access, but another host upgrading it (or running `regenerate-id`) holds it with `FileShare.None`. The sharing violation becomes `MarkerUnreadable`, which marks the root unavailable with an **Error**. A shared read of a half-written marker has the same effect. It's transient, but it means a spurious Error and one poll interval of `vhdRootUnavailable` on other hosts.
- **Fix:** Map sharing or lock violations in `Read` to `MarkerBusy`, and retry a parse failure once after a short delay before reporting `MarkerUnreadable`.

### AR-023: There is no DryRun mode
- **Severity:** Info
- **Files:** (none: `grep -i dryrun` finds nothing in `src` or `tests`)
- **Note:** The review brief asked whether DryRun is honoured everywhere. There is no such mode. If one is added, these are every place the agent changes something: `RemoveDiskAsync` in the reconciler, lease acquire/renew/release, orphan-lease deletion, pool-folder creation (reconciler, handshake), `cluster.json` seeding, `cluster.lastgood.json`, `_hosts` files, and storage-ID upgrade.

### AR-024: Off VMs lose every managed disk, including ones attached on purpose by an admin
- **Severity:** Info
- **Files:** `src/HyperVolume.Agent/Reconciliation/VolumeReconciler.cs:586-591`
- **Note:** This is by design, but it is surprising. An admin who attaches `pvc-x.vhdx` to an allow-listed, powered-off utility VM to recover data loses the attachment within one cycle. Also, a VM that is Off while a host-level export or storage move reads its disks has them removed mid-operation (**verify on a real host**). Consider honouring a Notes opt-out tag, or skipping VMs whose `OperationalStatus` shows an operation in progress.

### AR-025: Hyper-V's exclusive open lock and CSV-wide share modes are assumptions the design depends on
- **Severity:** Info (**verify on a real host**)
- **Note:** Lease atomicity (`CreateNew`, `FileShare.Delete`-only handles), the quota lock (`FileShare.None` + `DeleteOnClose`), and the backstop against double attach behind AR-002/003/004/007/008 all depend on (a) CSV enforcing share modes cluster-wide, including in redirected-I/O mode and after a coordinator-node failover, and (b) Hyper-V opening attached VHDX files without read/write/delete sharing. On Linux these semantics aren't enforced at all; four of the 22 baseline test failures come from exactly this. Neither assumption has been checked on a real host in this repository.

---

## Test gaps

1. **VM state changes between the cycle's listing and `RemoveDiskAsync`** (AR-001). The fake removes disks whatever the VM's state (`TestSupport.cs:154-172`), and no test makes the state change mid-cycle.
2. **Hung or slow `IHyperVHost` calls**: no test for a request blocked in WMI while the reconciler waits for its volume lock, and none showing renewals still happen for other volumes (AR-002/AR-003).
3. **Lease renewal for running VMs that are not allow-listed, cross-pool or transitioning**: the current tests (`NonAllowedVm_IsLeftAlone_WithWarning`, `CrossPoolDisk_OnRunningVm_IsAnErrorAndChangesNothing`, `TransitioningOrUnknownVm_IsSkipped`) assert "nothing changed", which includes the lease never being renewed (AR-004).
4. **Stale inventory**: a request after a hot-reloaded allow-list or a pool re-tag but before the next cycle; create with an old snapshot (AR-005).
5. **Connection limits**: per-VM saturation, blank-line keep-alive, accept loop recovering after a transient `SocketException` (AR-006).
6. **Job timeouts and cancellation inside `AttachDiskAsync`**: drive-add timeout then retry, disk-add timeout, `OperationCanceledException` mid-attach. There is no fake-level hook for "job still running" (AR-007).
7. **Path aliasing**: a disk path that names the same file with a different root spelling (symlink, volume GUID, 8.3) (AR-008).
8. **Junctions or reparse points** in place of a pool folder or volume file (AR-009, Windows-only).
9. **Root disappearing mid-request**: pool folder removed between `Resolve` and the quota lock, usage enumeration, or listing (AR-010).
10. **Cross-host delete vs. attach race** (AR-011).
11. **`RemoveDiskAsync` with stale or missing InstanceIDs**, and partial removal leaving an empty drive (AR-012). These are only testable against `CimHyperVHost`, which has no fake for WMI internals.
12. **Corrupt or contended lease paths in `ListVolumesAsync`** when several volumes are listed (one contended lease fails the whole page). The behaviour is intended but untested.
13. **The reconciler's exception paths**: regex timeout in `AssignPool`, an exception before the per-volume loop, `ExecuteAsync` faulting (AR-020).
14. **Memory growth** of `VolumeLocks` under many distinct names (AR-014).

## Things only checkable on Windows / Hyper-V

- Whether `RemoveResourceSettings` succeeds on a VM in Running/Starting (10, 32770) state, which decides how severe AR-001 is.
- MI/CIM default operation timeouts for local sessions, and whether a hung `vmms` blocks `QueryInstances` indefinitely (AR-002).
- Real WMI job durations for drive and disk adds and removals on loaded hosts, and whether a timed-out job later completes (AR-003, AR-007).
- How Hyper-V reports `HostResource` paths (as given, canonicalised, or with `\\?\` or a volume GUID) after live migration between hosts with different `VhdRoot` spellings (AR-008).
- Default ACL of a CSV root and of a `VhdRoot` created by `configure`; whether non-admin users can create junctions there (AR-009).
- `DirectoryInfo.Create(DirectorySecurity)` behaviour with a missing parent (AR-016).
- Whether directory-entry `LastWriteTime` updates after an online VHDX resize while the file is held open (AR-017).
- Whether Hyper-V rejects concurrent `AddResourceSettings`/`RemoveResourceSettings` on one VM (AR-013).
- CSV cluster-wide share-mode enforcement for `CreateNew` lease files, `FileShare.Delete`-only lease handles, delete-pending visibility from other nodes, `_quota.lock` with `DeleteOnClose`, and behaviour in redirected I/O mode and across a coordinator failover (AR-025; covers the baseline `PoolQuotaLockTests` and `TwoHosts_*` failures).
- Hyper-V's sharing mode on attached VHDX files (read, write and delete sharing), which every "last safety net" argument relies on (AR-025).
- WQL `LIKE`/`=` case-insensitivity for lowercase VM GUIDs against uppercase InstanceIDs (`CimHyperVHost.Disks.cs:128, 154, 241`).
- `Socket.RemoteEndPoint` on an accepted AF_HYPERV socket really returning `HyperVolumeSocketEndPoint` with the partition ID. This is the basis of the caller-identity invariant, and only `CallerVmId_ComesFromSocketNotFromMessage` exercises it, through a fake.
- `EnabledState` values seen in practice for checkpoint, backup, export and storage-move operations, and whether "Off" can be reported during operations that are reading the VHDX (AR-024).
- The Windows-path, ACL and FileShare behaviours behind the 22 baseline Linux test failures (`VolumeFilesTests`, `ConfigureCommandTests`, `PoolFoldersTests.RestrictedAcl_*`, `PoolQuotaLockTests`, `VolumeRequestHandlerTests` quota-lock tests, `SettingsLoaderTests`): these must pass on Windows before the findings above can be confirmed there.
