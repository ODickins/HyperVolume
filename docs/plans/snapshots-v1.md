# HyperVolume v1 Snapshot Plan

7 Dec 2026 · Oliver Dickins · **final**, revision 20 (simplified after review rounds 1–10, then rounds 11–18; review loop stopped by Oliver; see "Simplification" and "Review changelog")

## Overview

v1 adds filesystem-consistent, deduplicated volume snapshots to HyperVolume without putting any live I/O through new code. Live PVCs stay plain `<pool>\<name>.vhdx` files on the CSV; only snapshots live in the dedup store.

**Goals**

- CSI `CreateSnapshot`, `DeleteSnapshot`, `ListSnapshots` and restore (`CreateVolume` from a snapshot) for the `csi.hypervolume.io` driver.
- Filesystem-consistent snapshots: `FIFREEZE` in the guest around a VSS shadow copy of the CSV, while the VM keeps running.
- Snapshots are stored as compressed, verifiable 64 KiB chunks. A snapshot reuses every chunk that is unchanged **at the same offset** since that volume's previous snapshot; other chunks are stored again. Data that moved, or that came back after an intermediate change, is therefore stored again, and so is identical data in another volume. **This is narrower than the original goal of storing each unique chunk once per pool.** See "Simplification".
- Every existing security invariant holds:
  - a pool is the trust boundary;
  - every request needs VM identity plus the pool key;
  - no host paths in replies;
  - agents coordinate only through files on the CSV.
- No new dependencies: no NuGet packages or third-party libraries beyond the .NET BCL and what HyperVolume already uses. VSS interop, VHDX parsing, packs and manifests are our own code. Everything ships in the MSI agent and Helm charts.
- Off by default. With snapshots disabled (cluster.json `Snapshots:Enabled`, driver `--snapshots`, Helm `snapshots.enabled`), the agent, the driver and the default chart render behave exactly as today. VSS runs in a separate helper process, so nothing process-wide in the agent changes.

**Non-goals for v1**

- Live volumes on the dedup store, inline dedup, or write interception.
- Application-consistent hooks (database quiesce).
- Mounting a snapshot directly; Kubernetes only restores to a new PVC.
- `volumeMode: Block`, the OCFS2 driver (`ocfs2.hypervolume.io`) and volume-to-volume cloning.
- Restoring into another pool or another storage segment.
- Dedup across volumes or pools; repacking partly-dead packs; per-pool snapshot byte quotas.
- Several volumes sharing one cut (batched cuts).
- Resuming a stream after an agent restart.
- Cloud Files placeholders, off-site replication, encryption.

## Simplification (revision 12)

After 10 review rounds the plan had grown to 1,331 lines and wasn't converging, so revision 12 cuts features whose complexity caused most later findings. Oliver chose this route on 7 Dec 2026.

| Removed or deferred | What it removes |
| --- | --- |
| Batched cuts (one shadow for up to 16 volumes) | Batch locking, partial-batch rules, per-batch packs and index, per-target freeze budgets |
| Cross-volume dedup | A pool-wide index lookup per chunk: Bloom filters, filter files, the index-merge pass, the index memory budget |
| Repack | Repack crash ordering, waiting markers, small-index rewrites |
| `SnapshotQuotaGB` | Cross-host byte counters (`MinFreePercent`, `MaxSnapshots` and the cut-rate limit remain) |
| Per-pool fairness for shadow slots | Fairness markers. The cut-rate limit bounds how often a pool cuts, not how long it holds slots: a pool with many queued volumes can re-take slots as soon as they free, so its occupation is unbounded except by queue order (each slot is held at most `ShadowMaxHoldHours` at a time). Other pools' snapshots queue and park after `CapacityParkAfterMinutes` (documented in the runbook's capacity model) |

Costs, which are documented:
- Bulk restores are serialised too: one restore per host at a time (`MaxRestoresPerHost`), each possibly hours long. A DR restore of many PVCs takes correspondingly long (capacity model).
- Bulk snapshots are serialised. Cluster-wide parallelism is min(`MaxConcurrentShadows` (2), hosts × `MaxStreamsPerHost`), and by default each host runs one stream, so every volume on one host's node VMs waits behind that host's current stream.
- Identical data in different volumes, or at a different offset, is stored again.
- Packs that are partly dead after deletions stay until all their chunks are dead.

**Decisions by Oliver (7 Dec 2026):**
1. **Dedup scope:** per volume (temporal, same offset) in v1. Pool-wide dedup is deferred to v2. Because manifests record chunk locations, a later pool-wide index can be added without changing the stored format.
2. **VHDX lock invariant:** reading a VSS shadow copy of a VHDX that a running VM holds open is **not** working around Hyper-V's exclusive VHDX lock. A shadow is a read-only point-in-time copy, and the live file is never opened, attached or written. CLAUDE.md gets this line when snapshots are implemented, and `security.md` (owner's) is to be updated to match.

## Architecture

The design follows the repo's fixed architecture (`docs/reference/csi-design.md` §1):
- Provisioning is distributed; no controller Deployment talks to an agent.
- A driver talks only to its own host's agent over vsock, and only with requests it sends.
- The agent never calls a guest.

| Component | Runs in | Snapshot responsibilities |
| --- | --- | --- |
| `csi-snapshotter` sidecar | Node DaemonSet (`--node-deployment`, `NODE_NAME`, `--extra-create-metadata`, no leader election) | Calls CreateSnapshot, DeleteSnapshot and ListSnapshots on its own node's driver, for contents labelled with its node |
| `snapshot-controller` | Cluster (exactly one, `--enable-distributed-snapshotting`) | Upstream. Labels each content with a node matching the PV's node affinity, which can be any node on the volume's storage segment |
| CSI driver, node mode, `--snapshots=true` | Each k8s VM (DaemonSet) | Snapshot RPCs; the **cut loop**, which freezes and cuts volumes on this node. First-stage fix-ups of restored volumes run in node mode whatever `--snapshots` is set to |
| **Thaw guard** (container in the node pod; same image, `--mode thaw-guard`) | Each k8s VM | Watches the freeze journal and thaws expired freezes; survives the death of the driver container |
| CSI driver, resizer mode | Key-less Deployment | Unchanged |
| Host agent | Each Hyper-V host | Snapshot records, cut requests, pool limits, restore |
| **VSS helper** (`HyperVolume.Agent.exe vss-helper`, one child process per cut) | Each Hyper-V host | Holds one `IVssBackupComponents` session; killing it releases its shadow |
| Snapshot worker | Inside the agent (dedicated threads) | Streams a shadow's VHDX into the pool's store; restore, verify, GC |

**Routing a cut to the right VM.** The node that receives CreateSnapshot (call it L) is any node on the segment. The freeze must run on the VM that has the volume (X, the lease holder). The handoff goes through the agent and files on the CSV.

1. **Request.** L's driver sends `requestSnapshot`. The agent writes `requests\<snap>.json`, then the record in state `requested`, and answers with a placement:
   - `cutHere`: the caller holds the lease; L queues the cut itself.
   - `cutByAgent`: no live lease, and the volume isn't attached to any VM on this host; the agent cuts it in the background, unfrozen.
   - `waitingForHolder`: another VM holds the lease.
   - `notReady`: the volume is attached to a VM on this host but has no lease yet (Running, not yet taken by the reconciler), or it is attached to an Off VM here (waiting for the reconciler's detach). The record is created in `requested` first, so the parking timer exists.

   The placement comes from the inventory and the lease file, never from a fresh WMI listing.
   - **Remote holders.** For a holder on another host, only its lease is evidence. A `vmSaved` pin means `volumeInUse` (park). Anything else, including a `hostShutdownSave` pin (that VM may still be running), waits under the `holderNotCutting` timer with a generic message.
   - **Local holders.** The holder-state rules (Paused, Transitioning, Off) apply only when the holder is on this host. Every new handler finishes within 20 s, under the CSI's 30 s `--agent-timeout`.
2. **Re-drive.** `requestSnapshot` on an existing record re-drives it:
   - it recomputes the placement;
   - it restarts a single-flight agent-side cut where needed;
   - it re-arms a `parked` record, or a retryable `failed` one, once the backoff allows.

   csi-snapshotter keeps calling CreateSnapshot while the VolumeSnapshot exists, so these calls drive every record forward.
3. **Discovery.** While `Snapshots:Enabled` is true, each agent's reconciler cycle lists `requests\` in each pool. Request files are cached by name and last-write time. The agent keeps the requests whose volume is attached to one of its own VMs.
4. **Pickup.** Every node's cut loop polls `pendingCuts` every 5 s. The agent answers from memory, filtered to the caller VM and its pool, skipping requests still in backoff (`notBefore` in the request file), capped at 64 entries.
   - On `snapshotsDisabled` the loop backs off to 5 min.
   - Without `--snapshots` it doesn't run.
   - On `ApplicationStopping` it takes no new cut.
5. **Answer.** L polls `getSnapshot` every 2 s for up to 60 s, but only while a cut is in progress or about to start: `cutting`; `streaming` not yet confirmed; or `requested` with placement `cutHere` (queued on L itself) or `cutByAgent` (a live single-flight agent cut). A fresh CreateSnapshot therefore succeeds in one call, which csi-sanity requires. A record that is only queued (`waitingForHolder`, `notReady`, capacity) gets `Unavailable` at once, so csi-snapshotter's workers aren't held in waits. It returns once the reply carries `creationTimeUtc`, which happens only for a confirmed `streaming` record or a `ready` one; otherwise it returns `Unavailable`.

## Identifiers, layout and file rules

- **Snapshot ID** = `<storageId>/<snapshotName>`, with `snapshotName` = `VolumeIds.AgentNameFor(CSI name)`. The agent enforces `VolumeNames.Validate` plus a 91-character cap.
- **Restore target** = `VhdRoot\<caller pool>\<name>.vhdx`.
- **New reserved folder `_snapshots`**, added to `VolumeFiles.ReservedFolders`. It is never a pool, never scanned for volumes or leases, and excluded from listings. The support snapshot's `tree.txt` shows its structure only.

```
VhdRoot\_snapshots\
  _cut.lock                            cross-host VSS cut lock
  _sets\<host>.json                    snapshot-set IDs this host created (orphan sweep, shadow count)
  _shadow.<n>.lock                     held-shadow slot, n < MaxConcurrentShadows
  <pool>\
    records\<snap>.json                snapshot record
    records\<snap>.lock                per-snapshot lock
    records\<snap>.cut / <snap>.str    liveness of `cutting` / `streaming`
    requests\<snap>.json               written before the record enters `requested`, removed after it leaves
    cutrate.json + cutrate.lock        per-pool cut-rate token bucket
    sources\<hash>\                    one store per source volume (32-hex hash of the source name; chunks are only ever shared within a source)
      manifests\<snap>.manifest        binary manifest (attemptId, chunk locations)
      packs\<packId>.pack              ~64 MiB immutable packs, self-describing footer
      locks\<host>-<guid>.lock         shared store locks
      gc.lock, gc-pending              GC exclusive lock / writer preference
      gc-last.json, lost.json          GC generation and last run / packs verify found missing or corrupt
      gc-dirty                         touched by deletes, reaps and failures; cleared by GC
    restore\<hash>.lck .json .progress .poll .cancel .vhdx   liveness, reservation, progress (writer only), last poll (pollers only), cancel marker (deleteVolume only), partial
    restored\<name>.json               "restored from" marker
```

- **Locks** (every `.lock`, `gc-pending`) are open handles: `FileShare.None` plus `DeleteOnClose`, like `_quota.lock`. Access denied while the file exists counts as busy.
- **Liveness files** (`.cut`, `.str`, `restore\*.lck`) are open handles too, decided three ways, like `VolumeFiles.Stat`:
  - **gone:** confirmed not found, or a successful exclusive open;
  - **alive:** a sharing violation, or access denied while the file exists;
  - **can't tell:** any other error. Nothing is taken over.

  A liveness file is created before the record enters its state, and released after the record leaves it. Observers never create one to probe it.
- **One write rule for records.** Every write of `records\<snap>.json` is a read-modify-write under `<snap>.lock`, after a fresh re-read. That includes retry refreshes of `updatedUtc`, re-drive and re-arm, recreating a request file, and `listSnapshots` marking a record `reported`. Nothing else ever writes the file, so no host can write back a stale copy.
- **Owners carry an `attemptId`.** Every owner (streamer, bookkeeping, agent-side cut) re-reads the record under `<snap>.lock`, and checks that the state and `attemptId` are still its own, before every transition and before renaming its manifest from `manifests\.<attemptId>.tmp`.
- **Writes.** Records, request files, reservations and progress files are written atomically (temp file with a short name, `WriteThrough`, `File.Move(overwrite: true)`). A replace that fails on a sharing violation or access denied is retried with jitter for 5 s. Exhausted retries give `notReady` to a handler, and a retry on the next step in a background path.
- **Reads.** Readers open with `FileShare.ReadWrite | FileShare.Delete`. The pool always comes from the folder path, never from file content. Names read from files are re-validated before any path is built.
- **Format versions.** Every file format carries one (JSON `formatVersion`, binary magic plus version), and readers refuse an unknown version.
- **Root availability.** The store lives under VhdRoot. Long-running work re-checks `IVhdRootState` and the marker before creating each file.
- **Path length.** Store folders and restore files are named by hash, so the longest snapshot path is about 37 (root) + 11 + 64 + 42 + 10 + 100 = 264 characters with a 63-character pool name. Typical pool names stay under 240. The startup check warns, above 240 as today, on the snapshot paths that actually exist, not on a theoretical maximum.
- **Delete invariant.** Files under `_snapshots`, restore partials included, are not managed volumes. The `.vhdx` delete rule keeps covering pool folders, and CLAUDE.md states the exception.
- **Enumerating pools** under `_snapshots`: skip `_sets`, `_cut.lock` and `_shadow.*`, but keep `_default` (the default pool's folder name starts with `_`).
- **`pool remove`** is refused while `_snapshots\<pool>\records` holds a record. `snapshot delete --all-for-pool` clears a decommissioned pool. `PoolKeyStore.InUse` needs no change, because `_keys\<pool>.lock` already persists.

## Security

- **Pool boundary.** Every new request goes through `RequestDispatcher` and `RequestAuthoriser`, and every path is `_snapshots\<caller pool>\…`. Another pool's snapshot answers `notFound`.
- **Holder-only cuts.** Background cut preparation checks, on a fresh listing, that the volume is attached to the caller VM: only the holder VM can freeze-cut it. `commitCut`, `confirmCut` and `abortCut` make no WMI call and don't ensure the pool folder. They rely on the token binding.
- **Cut tokens** are 128-bit CSPRNG values, bound in memory to the caller VM ID, its pool, and a `cutNonce` the driver process generated for this cut. Any mismatch is answered like an unknown token (`cutExpired`). Tokens are never logged, and journal files store only a hash of the token.
- **CSV-wide resources** (`_cut.lock`, the shadow slots, the `DoSnapshotSet` write pause, copy-on-write load) are shared by every pool on the CSV. Each pool has a cut-rate limit (`SnapshotCutsPerHour`, default `Snapshots:DefaultCutsPerHourPerPool` = 30), a token bucket in `cutrate.json` under `cutrate.lock`, whose capacity (burst) equals the hourly rate. A token is checked and spent atomically in `prepareCut`, under `cutrate.lock`, at the moment it answers `included`, and before an agent-side cut. Capacity is checked before `included`, so a capacity wait spends nothing. Over the limit, the cut is `deferred`, with no state change. A cut-rate deferral clears on its own, so it doesn't count towards `ParkAfterMinutes`. The residual cross-pool impact needs that pool's key, and is bounded by the rate times the 70 s maximum `_cut.lock` hold per cut (see VSS, Serialisation). It is documented like the connection-limit decision.
- **ACLs.**
  - `_snapshots` and its subfolders are created with the protected SYSTEM + Administrators DACL (`IPoolFolderCreator`), only while the root is available.
  - The verdict is checked like `VerifyKeysFolder`, cached and re-checked at most every 30 s off the request thread.
  - Untrusted → `snapshotStoreUntrusted`, never re-permissioned. If no record exists yet, that is a final error; otherwise it is retryable and parks after `ParkAfterMinutes`.
  - Pack data is plaintext, so the ACL is what protects it.
- **Restored VHDX ACL.** After the final move, inheritance is turned on and the creation-time entries are removed. On the idempotent `created:false` path this is re-applied only while the volume has no lease and no attachment, so Hyper-V's per-VM entries are never stripped.
- **Parsing hardening.** Every length, offset and count is bounds-checked; decompression is capped at the entry's raw length (≤ 65,536); checksums are verified before contents are trusted.
- **Disclosure rule.** Replies carry no shadow device paths, CSV or store paths, and no VSS or I/O exception text; errors give a code and "see the agent log". The `WireDisclosure` sweep covers every new request, and its patterns gain `GLOBALROOT`, `\Device\` and `HarddiskVolumeShadowCopy`.

## Snapshot record and state machine

**Record fields.**
- Identity: `snapshotName`, `sourceName`, `sourceVirtualSizeBytes`, `sourceVirtualDiskId`.
- State: `state`, `attemptId`, `parkedUntilUtc`, `requestedUtc`, `updatedUtc`, `creationTimeUtc`, `confirmed`, `reported`.
- Snapshot content: `consistency` (`fsFrozen` | `notMounted` | `crashConsistent`), `fsType`, `allocatedBlocks` (1 MiB blocks with a non-zero chunk).
- Attempts and failures: `cutHost`, `cutCount`, `nextCutNotBeforeUtc`, `failureCode`.
- Sizes: `storedBytes` (new pack bytes this snapshot wrote), `manifestBytes`, `hadBase`.

| State | Meaning | Transitions |
| --- | --- | --- |
| `requested` | Waiting for a cut; the request file exists | `cutting` (prepare, or an agent-side cut); `parked` (final error, long wait, source missing); removed (DeleteSnapshot, reaper) |
| `cutting` | Token issued (preparing, prepared, or committed with bookkeeping running); `.cut` held | `streaming` (commit); `requested` (abort, expiry, owner gone, preparation failed); `parked` (long wait hit while preparing, which cancels the preparation first); `deleting` |
| `streaming` | Shadow taken, worker copying; `.str` held | `ready`; `failed`; `requested` (abort or a retryable failure, while not `reported`); `parked` (source missing from the shadow, not `reported`); `deleting` |
| `ready` | Manifest durable and verified | `deleting`; removed by the reaper only if never `reported` |
| `failed` | `failureCode` set | `requested` (retryable code, backoff passed); `parked` (quota or space); stays (permanent codes, or a `snapshotDataLost` tombstone); removed (DeleteSnapshot, or the reaper if not `reported`) |
| `parked` | A final error was returned; no request file | `requested` on the next `requestSnapshot`; removed (DeleteSnapshot, reaper) |
| `deleting` | DeleteSnapshot seen (if this happens mid-cut, bookkeeping and confirm see `deleting`: they release the shadow and remove the record instead of moving it to `streaming`) | Removed (by the owner, the next delete, or GC once no liveness file is held) |

**Rules**

- **Entering `requested`.** Every transition into `requested` writes the request file first, then the record, and deletes any manifest. `requestSnapshot` recreates a missing request file.
- **Takeover.** A request handler that finds `cutting` with `.cut` gone, or `streaming` with `.str` gone, only detects it. It queues the takeover to the snapshot worker and answers `notReady` meanwhile, because verifying a manifest of several GB doesn't fit in a handler. The worker takes the store lock and then `<snap>.lock` (the lock order), and takes over:
  - `cutting` → `requested`.
  - `streaming` with a manifest that verifies, carries the record's `attemptId`, and every pack in its `packId` list section exists (pack footers verified) → `ready`. GC already treats such a manifest as live. If the record wasn't confirmed, it is first confirmed as `crashConsistent`.
  - Other `streaming`, not `reported` → `requested`.
  - Other `streaming`, `reported` → a `failed` tombstone.
- **`confirmed`** is set in one of three ways:
  - by `confirmCut`, sent only after a clean thaw;
  - by the **confirm deadline**, 90 s after the commit reply with no confirm or abort. Consistency is downgraded to `crashConsistent`, and a later abort gets `cutExpired`;
  - at commit, for `notMounted` and `crashConsistent` cuts.
- **`ready` waits for `confirmed`.** The worker holds `.str` until the record is confirmed or the deadline passes. An abort that arrives first cancels the stream. No record is ever exposed unconfirmed.
- **`reported`.** Set under the lock, before replying, the first time a reply carries `creationTimeUtc`.
  - Only `requestSnapshot`/`getSnapshot` replies carry it, and only for a confirmed `streaming` record or a `ready` one.
  - `listSnapshots` and `getSnapshot` skip `deleting` records (`getSnapshot` answers `notFound`). An unfiltered `listSnapshots` returns only `reported` records. A listing filtered by `snapshotName` may also return a `ready` record, and marks it `reported`.
  - **Trade-off, decided:** reporting at confirmed `streaming` lets csi-snapshotter clear its being-created annotation, so a VolumeSnapshot stays deletable during a long stream. The cost: `reported` is set within seconds of the confirm, so almost every stream is `reported` for its whole length. **Any** failure during the stream then leaves a terminal tombstone (`snapshotDataLost`), whether unplanned (agent crash, reboot without drain, a CSV failover that kills the stream) or planned (`insufficientSpace`, a diff-area `shadowLost`, the maximum hold time). The user deletes it and recreates the VolumeSnapshot. The retry rules below therefore apply mainly to the short window before reporting. To keep planned failures rare, a cut is only started when the pre-cut estimate passes (see Cut procedure).
- **Re-cut and backoff.**
  - Retryable codes (`shadowLost`, owner gone, abort, `inCheckpointChain` found late, `cutExpired`) re-cut only while not `reported`.
  - Every re-cut after the first waits min(2^(cutCount−1) min, 60 min). The wait is kept in the record and the request file.
  - Three consecutive `shadowLost` failures make the record permanently `shadowExhausted`.
  - Other permanent codes: `unsupportedDisk`, and `snapshotsUnsupportedVolume` for the static volume-type check only.
  - Changeable volume conditions park, and `requestSnapshot` re-checks them under the re-arming rule: `foreignShadowsPresent` (shadows that aren't HyperVolume's exist on the volume, for example during a backup window), and `diffAreaNotConfigured` (no maximum, or the diff area is on another volume; an admin fixes it).
  - `vssProviderUnavailable` is retryable (the VSS service may be restarting), bounded by `ParkAfterMinutes` like any other wait.
  - A failed or timed-out preparation, and any abort before the freeze (busy flock, lost connection, `EBUSY`, slow freeze), doesn't count towards `cutCount`. Each sets `notBefore` to now + 1 min, so it can't loop every 5 s, and ordinary NodeStage activity never pushes a snapshot into long backoff.
  - **Bounded loop.** A record in `requested` for `ParkAfterMinutes` that has had failing attempts but no successful commit is parked. A failing attempt is an `included` preparation that then fails or aborts for a non-capacity reason (a pre-freeze abort, a freeze or commit failure). Deferrals of any kind and `snapshotCapacityBusy` preparation failures don't count; they count only towards `CapacityParkAfterMinutes`. Such a record is parked with a final `FailedPrecondition`, code `cutNotCompleting`. The message names the last abort reason ("slow freeze", "frozen by someone else", "see the agent log"). A slow-freezing volume therefore can't stall its application every minute for good, and the VolumeSnapshot stays deletable.
  - A positive disk-identity **mismatch** parks at once (`cutNotCompleting`, "disk identity mismatch"), because it needs a human.
- **Parking (final errors).** For conditions that can last a long time, CreateSnapshot returns a **final** `FailedPrecondition`, so csi-snapshotter clears its annotation and the VolumeSnapshot stays deletable. The record is parked: its request file is removed, so nothing can cut it after the VolumeSnapshot is gone. Parking applies to:
  - `holderNotCutting`: no cut attempt (a `prepareCut` that returned `included` or `deferred`) within `Snapshots:HolderTimeoutMinutes` (10) of max(the last entry into `requested`, the backoff end);
  - a Saved holder (`volumeInUse`);
  - `inCheckpointChain` at request time;
  - `quotaExceeded`/`insufficientSpace`;
  - source not found once a record exists. CreateSnapshot answers `NotFound`, which is final, and the record parks. With no record yet, it answers `NotFound` without creating one;
  - a Paused or Transitioning holder on this host, under the `holderNotCutting` timer (message "holder VM paused"); a remote holder only gets the generic message;
  - **queueing for internal capacity** (shadow slots, stream slots, `_cut.lock`) answers retryable `snapshotCapacityBusy` (non-final `Unavailable`), so backup tools don't see a failure for ordinary queueing. It parks only after `Snapshots:CapacityParkAfterMinutes` (120). Until then a queued VolumeSnapshot can't be deleted, which is accepted.
  - Conditions that need a human (above) park at once, or after `ParkAfterMinutes` (15) for other waits.

  **Re-arming.** csi-snapshotter puts its being-created annotation back before every CreateSnapshot retry, so re-arming on the very next retry would leave the VolumeSnapshot deletable only in short windows. Instead, `requestSnapshot` on a `parked` record keeps returning the same final error until the parking condition has cleared:
  - for conditions it can check at once (holder Saved or pinned, checkpoint chain, space, quota, `volumeTooLargeForShadow` inputs, the source existing again), it re-checks them;
  - for `holderNotCutting` and capacity, it waits out a cool-off of `ParkAfterMinutes`, stored in the record as `parkedUntilUtc`.

  Only then does it re-arm the record.
- **Reaper.** A never-`reported` record not refreshed for 7 days is no longer asked for. A `parked` record goes sooner: it is reaped once it hasn't been refreshed for 2 × `CapacityParkAfterMinutes`, because csi-snapshotter's retries refresh it while its VolumeSnapshot exists. GC removes it (manifest first) in any state; a `streaming` one only once `.str` is gone. The reaper takes `<snap>.lock` and re-reads the record first, skipping it if it changed.
- **Idempotency.** Same name and same source returns the existing record. A different source gives `alreadyExists`. A retry rewrites only `updatedUtc`, apart from the transitions above. While `Enabled` is false, `requestSnapshot` on an existing record still answers.

## Cut procedure (one volume per cut)

The cut loop and the `cutHere` path share one queue per node, and run one cut at a time.

0. **Before preparing** (the first `syncfs` runs before step 1; the freeze connection is opened right after step 1 returns `included`).
   - **Freeze connection.** Once `prepareCut` returns `included`, open a dedicated vsock connection outside the pool's budget, through the pool's one-pre-authorisation-at-a-time gate (so a rollout overlap can't fill the VM's unauthorised budget), and authorise it with `handshake`. Send a keep-alive `handshake` whenever it has been idle for 20 s. It carries only this cut's `getCut`, `commitCut`, `confirmCut` and `abortCut`, and keep-alives. If it is lost before the freeze, reopen it once. `Agent:MaxConnectionsPerVm` must be at least 8, because a rollout overlap needs 2 × (3 + 1); the agent logs a Warning at start, and when `Snapshots:Enabled` becomes true on a cluster.json apply.
   - **First `syncfs`.** Find the target from the cached handshake's `attachedDisks` (VMBus ID + LUN → device → `MountsOfAsync`). Run `syncfs()`, bounded at 15 s; if it doesn't finish in time, the cut is skipped this round and reported to the agent as a failing attempt (an `abortCut`-style notice with reason "slow sync"), so the timers and messages stay accurate, not `holderNotCutting`. A volume with an unfinished freeze-journal entry is skipped entirely.
1. **Prepare.** `prepareCut {cutNonce, snapshotName, sourceName, expectedStorageId}` is sent over the pool. It answers at once with one outcome:
   - `included`: the record goes to `cutting`, with `.cut` created first, and a token is issued;
   - `deferred` (backoff, cut-rate, the pre-cut estimate, or **capacity**; no state change, no token used), `busy`, `done` (with its status), or `gone`.
   - **Capacity:** this host's stream slot is busy, or the cached shadow count (see VSS, Orphaned shadows) is already at `MaxConcurrentShadows`. It is checked here, before `included`, so a queued volume never ties up the node's cut queue in a long preparation. It counts only towards `CapacityParkAfterMinutes`, never towards `holderNotCutting`.

   **Pre-cut estimate** (synchronous, before `included`). The expected new bytes must fit in the free space above `ReservePercent` + `MinFreePercent`.
   - For a source's first snapshot, the expected new bytes are its allocated bytes (the live VHDX file size).
   - For later snapshots, the estimate uses the snapshot the stream will actually use as its tier-1 base: the newest `ready` manifest of the source. It is found by listing `sources\<hash>\manifests\` (names are snapshot names) and reading only those records, not the whole `records\` folder. The record notes whether a stream had a base (`hadBase`).
     - Base was itself a full copy (no base of its own): the base's `manifestBytes` plus 10 % of the allocated bytes.
     - Otherwise: min(allocated bytes, 2 × the base's `storedBytes`) plus `manifestBytes`.

     The snapshot after a full copy therefore isn't refused, and the runtime space checks stay the real guard.
   - Diff-area growth is handled by the diff-area maximum and the runtime checks. The expected stream time must fit within `ShadowMaxHoldHours`. The rate used is this host's observed rate from its recent completed streams (bytes read and duration, recorded in each record). With no history, the rate is `Snapshots:AssumedStreamMBps`, whose default comes from M0. The capacity model documents it.
   - A space failure is `deferred`. If it persists for `ParkAfterMinutes`, the record parks as `insufficientSpace`.
   - A hold-time failure parks at once as `volumeTooLargeForShadow`.

   Both clear under the re-arming rule.

   **Background preparation.** The agent then:
   - re-checks the record and limits;
   - runs the checkpoint gate on a fresh listing (child files included);
   - checks the volume is attached to the caller;
   - reads `sourceVirtualDiskId`;
   - reserves, in this order, a stream slot on this host, the source store's shared lock (holding no CSV-wide resource while it waits), a shadow slot, then `_cut.lock`;
   - starts the helper and prepares VSS. The helper start, `InitializeForBackup`, `SetContext` (and `GatherWriterMetadata` on the fallback) all finish **before** `_cut.lock` is taken. Only `StartSnapshotSet`, `AddToSnapshotSet` and `PrepareForBackup` run under it.

   **Polling.** The driver polls `getCut` every 500 ms on the freeze connection, until `prepared` (which carries the placement: VMBus ID, LUN, `virtualDiskId`) or `failed`.

   **Lifetimes.**
   - **Which connection is the freeze connection.** While `preparing`, the token is tied to the connection that sent the first `getCut`. The first `getCut` must arrive within 10 s of the freeze connection being authorised, and at most 30 s after `included` (so a lost `prepareCut` reply or a crashed driver doesn't let preparation take the locks), and after it the 5 s no-poll timer applies. If that connection closes, or 5 s pass without a poll, the preparation is cancelled.
   - From `prepared` on, any connection from the same VM, pool and `cutNonce` is accepted, which allows a reconnect after a loss.
   - The 20 s `prepared` expiry stops once `commitCut` has arrived.
   - The deadline is 5 min.
   - A `prepared` token expires 20 s after `prepared`, since `_cut.lock` is held by then. At expiry the agent kills the helper, releases everything and returns the record to `requested`.
2. **Lock and locate.**
   - The rest of the cut runs inside the existing `VolumeOperations.RunAsync(volumeId, (cut, snapshotName), work)`, which holds the volume's flock, so NodeStage/NodeUnstage/NodeExpand get `Aborted`. If the flock is busy, the cut is aborted.
   - The driver locates the device from the placement (sysfs) and matches `virtualDiskId` against VPD page 83 with `DiskIdentityRules`. The check follows `--disk-identity`; a mismatch always aborts.
   - Then `MountsOfAsync(major:minor)` decides:
     - no read-write mount → no freeze. The existing `O_EXCL` open is tried as well: `EBUSY` (for example, a mount leaked into a pod's namespace) → `crashConsistent`; otherwise `notMounted`, and that `O_EXCL` fd is held until the commit reply, so no mount can appear in between;
     - a read-write mount under the kubelet dir (the staging mount preferred), opened `O_DIRECTORY|O_NOFOLLOW` with an `fstat` `st_dev` check, and the fd held → freeze target;
     - read-write mounts only outside the kubelet dir, or an unreadable mount table → no freeze, `crashConsistent`.
3. **Warm up.**
   - Run a second `syncfs`, bounded at 5 s.
   - No key reload is needed. On a freeze connection authorised by a trusted read within the last 60 s, the agent answers `commitCut`, `confirmCut` and `abortCut` from the cached trusted key without waiting on a reload. The existing `MaxFallbackAge` and "file changed → fail closed" rules apply. A slow CSV therefore can't push the commit past the window.
4. **Freeze.**
   1. Write a journal entry `<pluginDir>/freeze/<random id>.json` in state `pending`. Every journal write is atomic: a temp file, `rename`, then an fsync of the folder, so a torn read can't trigger the blanket fallback. The folder is mode 0700. The entry holds: volume ID, boot ID, mount path, major:minor, token hash, driver PID and start time, `CLOCK_BOOTTIME` times.
   2. Call `ioctl(FIFREEZE)` on the held fd. `syncfs` and `FIFREEZE` can't be cancelled, so they run on dedicated threads. The watchdog is armed just before the ioctl and thaws 30 s after it returns. A volume whose earlier call is still hung is skipped, so at most one thread per volume can leak.
   3. **Success:** mark the entry `frozen` and fsync it. Each journal file has one writer: the driver. The guard records its actions in a separate `<id>.guard` file, and the driver never moves an entry the guard has thawed back to `frozen`.
   4. **`EBUSY`** (someone else's freeze): mark the entry `notOurs`, delete it, and abort. The record goes back to `requested`, with no `cutCount` backoff (`notBefore` + 1 min).
   5. **Slow:** if `FIFREEZE` took more than 4 s, thaw at once and abort, with no backoff.
5. **Commit.** Send `commitCut {cutToken, cutNonce, consistency, fsType}` on the freeze connection.
   - The helper runs `DoSnapshotSet` with a 20 s deadline; past it, the helper is killed, the record returns to `requested`, and the reply is `notReady`.
   - On success the agent replies **at once**, then releases `_cut.lock`.
   - **Bookkeeping** follows in the background:
     1. create `.str`;
     2. read `sourceVirtualSizeBytes` from the shadow's VHDX, through the same reader with log replay (an online resize goes through the VHDX log);
     3. set `creationTimeUtc` (the commit start), `consistency` and `fsType`;
     4. move the record to `streaming` (confirmed at once for `notMounted` and `crashConsistent`);
     5. release `.cut`;
     6. queue the stream.
6. **Thaw.** Call `ioctl(FITHAW)` on the fd, mark the entry `thawed` and fsync it, then release the flock. The result is the evidence:
   - **Success**, the watchdog not fired, and at most 25 s from the freeze to the commit reply → send `confirmCut`. The agent records the confirm against the token in memory at once, and applies it when bookkeeping moves the record to `streaming`. Slow bookkeeping therefore never downgrades a clean freeze.
   - **`EINVAL`** (thawed by someone else), a fired watchdog, or the window exceeded → send `abortCut`. The record returns to `requested` and the stream is cancelled.
   - **`cutExpired`** on either is final for that token.
   - **Freeze connection lost here:** open one new freeze connection only to send the pending confirm or abort. If that fails too, the confirm deadline decides.
7. **Clean up.** Delete the journal entry and close the freeze connection.

The timing constants (4 s, 20 s, 25 s, 30 s, 45 s) are provisional. They are set from M0's measured `DoSnapshotSet` distribution, keeping at least 3 s of margin under the watchdog.

**Thaw guard, start and stop.**
- **Thaw guard.** Polls the journal every second.
  - A `frozen` or `pending` entry older than 45 s, from this boot, whose device and volume still match → `FITHAW` (`EINVAL` is harmless).
  - An entry is **deleted** only when its owner (PID plus start time) is gone and a later `FITHAW` returned success or `EINVAL`.
  - While the owner lives, the guard handles each state differently:
    - a `frozen` entry is thawed once, then marked `thawed`, and never thawed again;
    - a `pending` entry is retried every second, but only on `EINVAL`, because its `FIFREEZE` may still be in flight. Once a `FITHAW` succeeds it is marked `thawed`.

    A later legitimate freeze by someone else is therefore never thawed repeatedly.
  - **Non-blocking.** `FITHAW` can block in the kernel, against a superblock mid-freeze or hung I/O. So the guard runs each `FITHAW` on a dedicated thread, with at most one outstanding call per volume, and its poll loop never blocks. Other volumes keep their safety net. A thaw that hasn't returned after 10 s raises a metric and an alert.
  - **preStop.** The guard has a `preStop` that waits up to 45 s for live entries to clear, then thaws them, so an uninstall during a hung cut doesn't leave a filesystem frozen.
  - Entries from a previous boot, and `thawed`/`notOurs` entries, are deleted without a thaw. So is an entry whose owner is gone and whose mount or device no longer exists (or whose `st_dev` no longer matches). The guard writes its own decisions (`thawed by guard`) to `<id>.guard`, never to the driver's entry.
  - The guard mounts the kubelet dir and `pluginDir` with `mountPropagation: HostToContainer` (it never mounts anything itself, yet still sees new staging mounts), has `CAP_SYS_ADMIN`, and needs no key or vsock. Its owner-PID checks work across containers only because the pod sets `hostPID: true`. The chart refuses a snapshots-enabled render without it. It runs an HTTP-only host for metrics and a liveness probe.
- **Quarantine.** An entry the driver can't rewrite or delete within 10 s is moved to `freeze/quarantine/`, with an Error, a metric and a Node event. After 1 hour the driver tries one `FITHAW` (volume ID and boot ID must match), then deletes it.
- **Driver start.** `--mode node` first parses `--kubelet-dir` and `--plugin-dir` leniently from every source, then runs the journal thaw, before anything else, using the guard's rules (entries whose PID is dead or older than 30 s). `preStop` (`--thaw-all`, rendered with the same paths) does the same.
- **Blanket fallback.** `FITHAW` on every mount under `<kubeletDir>/plugins/kubernetes.io/csi/csi.hypervolume.io/` runs only when the journal is unreadable or corrupt, and is logged.
- **Forced pod deletion or uninstall mid-freeze:** the runbook gives a manual thaw (`kubectl debug node/…` with the image and `--thaw-all`, or `fsfreeze -u`).
- **Host backups.** A Hyper-V-writer backup's `hv_vss_daemon` gets `EBUSY` on our freeze, and thaws everything when it ends; our `EINVAL` check then aborts. One residual case is accepted and documented. If the driver crashes between an `EBUSY` and the `notOurs` mark, the `pending` entry makes the guard thaw someone else's freeze. That is the safe direction: it never leaves a freeze of ours in place. Schedule snapshots and host backups apart. M0 and M4 exercise this.
- **Rollout overlap.** A new pod thaws only stale entries. If it ever thaws a live cut, step 6 sees `EINVAL` and aborts.

**Driver options.**
- `--snapshots` gates the capabilities, the RPCs, the cut loop and `preStop`.
- Restore needs `--snapshots` on the provisioning node; otherwise CreateVolume keeps refusing content sources, as today.
- Restored-volume fix-ups and `ackRestore` run regardless.
- `--mode thaw-guard` and `--thaw-all` never start the gRPC host.
- **Pool connections.** Snapshot requests on the pool connections are limited to one in flight per driver by a semaphore. Requests hold no connection while they wait between polls.

**Consistency per volume state**

| Volume state | Result |
| --- | --- |
| Read-write mounted under the kubelet dir on a Running holder | `fsFrozen` (`crashConsistent` if never confirmed) |
| Frozen by someone else (`EBUSY`) | Retried later |
| Attached, no read-write mount | `notMounted` |
| Read-write mounts only outside the kubelet dir, or an unreadable mount table | `crashConsistent` |
| No live lease, not attached on the requesting host | Agent-side cut, `crashConsistent` |
| Holder Saved | Parked (`volumeInUse`) |
| Holder Paused or Transitioning | Parked under the holder timer (10 min) |
| Attached to an Off VM | Wait (`notReady`) for the reconciler's detach, parked after 15 min |
| Checkpoint chain | Parked at request time; back to `requested` if found at preparation or inside the shadow |

**Live migration mid-cut.** The connection drops. If that happens while frozen and before the commit reply, the driver thaws at once instead of waiting for the watchdog. `DoSnapshotSet` may already have succeeded with only the reply lost, in which case the confirm deadline marks the cut `crashConsistent`. If the commit hadn't happened, the prepared token expires. If it had, the confirm deadline confirms the cut as `crashConsistent`. A `prepareCut` to the new host gets `busy` until then.

**Agent-side cut (`cutByAgent`).** This runs single-flight per record, with the same record rules (`cutting` with `.cut`, `busy` for others, DeleteSnapshot and takeover).
1. Under `VolumeLocks`, held only for this step: run the checkpoint gate and check the lease.
2. Reserve, prepare and commit through a helper, without a freeze. `VolumeLocks` is never held across a VSS call.
3. The cut is confirmed as `crashConsistent` at commit. It is a crash-consistent point-in-time image, whenever any attach happened.

**Inside the shadow, before streaming.**
- If the source is gone → `notFound`: parked if not `reported`, else a tombstone.
- If `<name>_*.avhdx` or `.avhd` is present, or a holder on this host has a chain (WMI) → nothing is streamed, and the record goes back to `requested` (or becomes a tombstone if `reported`).

## VSS on the CSV

- **Supported VhdRoot volumes.** v1 targets NTFS and ReFS CSVs (Storage Spaces Direct included), plus a standalone host's local NTFS or ReFS root. M0 confirms each type and pins the VSS provider per type. Unconfirmed types get `snapshotsUnsupportedVolume`, a start-up Warning and a handshake warning.
- **Helper process.**
  - A hidden mode, dispatched in `Program.cs` before the elevation handling, the instance lock and unknown-argument handling. It refuses to run without an inherited pipe from the agent, and speaks NDJSON over anonymous pipes.
  - It calls `CoInitializeSecurity` and drives `IVssBackupComponents` through hand-written `[GeneratedComInterface]` interop. The agent's COM, CIM and MSCluster use is untouched.
  - It is created straight into a Job object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` (`PROC_THREAD_ATTRIBUTE_JOB_LIST`), and exits on pipe EOF. At start the agent kills any stray `vss-helper`.
- **Context.** `VSS_CTX_FILE_SHARE_BACKUP` (writer-less, non-persistent). The fallback is `VSS_CTX_BACKUP` with `DisableWriterClasses` for every reported writer. M0 decides, and confirms `hv_vss_daemon` is never triggered.
- **Provider pinned.** The provider ID per volume type is passed to `AddToSnapshotSet`, never `GUID_NULL`. If it's unavailable → `vssProviderUnavailable`.
- **Guard.** `DoSnapshotSet` has a 20 s budget. The set-up calls made under `_cut.lock` share one combined 30 s budget. Other preparation calls get 60 s each, within the 5-minute preparation deadline. Over budget, the helper is killed, which releases the shadow, and `_cut.lock` is freed. A helper that won't die within 10 s trips a breaker: no new cuts on this host, except one probe every 5 min, plus an Error.
- **Slot release is confirmed.**
  - A normal release (the helper exits on pipe EOF) frees the shadow at once.
  - After a **kill**, VSS may only notice the dead requester at COM rundown, which can take minutes. So a fresh helper deletes the recorded snapshot-set ID explicitly (`DeleteSnapshots` by set ID) and confirms it is gone. The slot is then freed.
  - The breaker trips only if that explicit delete fails. The confirmation bound comes from M0's measurement, not a fixed 60 s. M0 also confirms that an auto-release set can be deleted from another process.
- **Orphaned shadows.**
  - **Recorded first.** The agent owns `_snapshots\_sets\<host>.json`; helpers never write it. It is a read-modify-write under an in-process lock, with an atomic replace. The agent adds a set ID before `DoSnapshotSet` and removes it on confirmed release.
  - **Swept at agent start.** Any recorded set that still exists is deleted through a helper, and then the file is cleared.
  - **Counted before each slot.** Only a helper queries VSS; the agent process never does. HyperVolume shadows are those whose snapshot-set ID is listed in any host's `_sets\*.json`, so a backup product's shadows are never counted.
    - The agent keeps a cached count, refreshed by a helper query every minute and after every confirmed release.
    - `prepareCut`'s synchronous capacity check uses the cached count plus the held `_shadow.<n>.lock` slots.
    - The authoritative recount runs in background preparation, before the slot is taken; a count already at `MaxConcurrentShadows` → a failed preparation (`snapshotCapacityBusy`). Orphans from a crashed host therefore can't pile up unnoticed. Shadows another host recorded are deleted only by that host's own start-up sweep, or by an administrator through `snapshot gc --orphan-shadows` (audited).
- **Serialisation and budget.**
  - Cuts are serialised by `_cut.lock`. It is taken only for the set-up calls that collide across hosts (`StartSnapshotSet`, `AddToSnapshotSet`, `PrepareForBackup`), and is released when `DoSnapshotSet` returns.
  - While `_cut.lock` is held, a `prepared` token expires after **20 s**, enough for the driver's lock, second `syncfs` (5 s) and freeze (4 s). At expiry the lock is released.
  - One cut therefore holds the lock for at most 30 s (set-up calls) + 20 s (`prepared`) + 20 s (`DoSnapshotSet`) = 70 s, and typically a few seconds. The cross-pool bound is cuts per hour × 70 s: at the default 30 cuts/h, at most 35 min per hour in the worst case.
  - At most `Snapshots:MaxConcurrentShadows` (2, or 1 if M0 shows concurrent shadows misbehave) are held per CSV.
  - `VSS_E_SNAPSHOT_SET_IN_PROGRESS` → `notReady`.
- **Path mapping.** `GetVolumePathName(VhdRoot)` → `GetVolumeNameForVolumeMountPoint`. Source paths are made relative and joined to the shadow device. The open refuses reparse points and checks `GetFinalPathNameByHandle`.
- **Right volume.** A CSV offline can make a path under `C:\ClusterStorage` resolve to the system drive, so three checks guard against shadowing the wrong volume:
  - immediately before `AddToSnapshotSet`, the root must be available, and the resolved volume GUID must equal the VhdRoot volume GUID the root monitor recorded while the root was available;
  - before streaming, the shadow must contain `.hypervolume` with the current storage ID;
  - any mismatch aborts the cut (retryable), and C: is never shadowed.
- **Diff area and space.**
  - **Other shadows.** When the diff area reaches its maximum, VSS deletes the oldest shadows on the volume, whoever owns them. If shadows that aren't HyperVolume's exist on the VhdRoot volume (the customer's Previous Versions, or a backup product's persistent shadows), preparation refuses with `foreignShadowsPresent` (parked, re-checked on the next request) and an explanatory message, unless `Snapshots:AllowForeignShadows` is set (default false). M0 checks the eviction behaviour, and the runbook documents it.
  - **Precondition.** Preparation queries the shadow-storage association for the VhdRoot volume (`IVssDifferentialSoftwareSnapshotMgmt`), or uses M0's recorded finding for the volume type. It refuses with `diffAreaNotConfigured` (parked, re-checked on the next request) unless the diff area is on the same volume and has a configured maximum, so a held shadow can never fill another volume such as the host's C:.
  - The runbook sets the diff-area maximum inside `Snapshots:MinFreePercent`.
  - While a shadow is held, the worker checks free space every 30 s or 1 GiB read, whichever comes first (not per pack: a well-deduped stream may seal no pack for hours). It releases the shadow (`shadowLost`) before free space falls below `ReservePercent` + `MinFreePercent` / 2.
  - A vanished shadow → `shadowLost`.
  - A shadow held longer than `ShadowWarnMinutes` logs a Warning every 15 min. At `Snapshots:ShadowMaxHoldHours` (8), the shadow is released (`shadowLost`).
- **Throughput.** One shadow per volume, held while it streams, with at most `MaxConcurrentShadows` per CSV. A bulk run of N volumes is serialised accordingly. The runbook gives a capacity model: CSV read rate and one core's SHA-256 plus compression (measured in M0), allocated bytes, manifest overhead of about 1/1150 of allocated data per retained snapshot (so 30 retained snapshots of 1 TiB ≈ 27 GB), and a recommended schedule.

## Streaming

- **VHDX reader (our code).**
  - Headers: CRC-32C via `BitOperations.Crc32C`; the highest valid sequence number wins.
  - The region table.
  - Metadata, with no parent locator allowed.
  - The BAT, including sector-bitmap entries interleaved every chunk ratio.
  - Log replay into an in-memory overlay when `LogGuid` ≠ 0. The shadow is never written.
- **Block states.**
  - `NOT_PRESENT`, `UNDEFINED`, `ZERO` and `UNMAPPED` read as zeros (M0 confirms `UNMAPPED` after an `fstrim`).
  - `FULLY_PRESENT` is read.
  - Anything else, or a differencing or fixed disk → `unsupportedDisk`.
- **Chunks.** 64 KiB of each allocated block at a time: a zero check, SHA-256, then the dedup lookup:
  - **Tier 1:** the previous `ready` manifest of the same source, at the same offset, streamed alongside the read so memory stays constant. An equal hash, in a pack not listed in `lost.json`, means the chunk is present, and its location is copied into the new manifest. GC can't delete a live manifest's packs while the stream holds the shared lock. A pack can only go missing through outside damage, which `snapshot verify` finds and records in `lost.json`.
  - **Tier 2:** an in-memory map from hash to location for chunks this stream has written, capped at `Snapshots:StreamHashSetMB` (256). Past the cap, duplicates within the stream are stored again, and a Warning is logged.
  - Otherwise: compress and append the chunk to the stream's current pack, and record its location.
- **Space.** Every 30 s or 1 GiB read, and before each pack, free space must stay above `ReservePercent` + `MinFreePercent`, which protects live volumes that grow into the same space. Below it → `insufficientSpace`: parked if the record isn't `reported`, otherwise a tombstone.
- **Release.** The shadow (helper) is released as soon as reading ends.
- **Isolation.**
  - `MaxStreamsPerHost` (1) and `MaxRestoresPerHost` (1).
  - Dedicated below-normal threads, and low I/O priority on read handles.
  - Cancellable on stop and PRESHUTDOWN.
  - A test asserts lease-renewal timing during a full-speed stream.
- **Drain.** `snapshot drain [--wait] | --off` sets a host-local flag that the agent polls every 5 s. While it is set, this host's preparations, agent-side cuts and new restores get `notReady`. `--wait` waits for running work. Before a CAU run, a node drain or planned failover, the runbook drains **every** host (`snapshot drain --wait`), not just the one being updated, because a coordinator move may end held shadows. The runbook also disables automatic CSV balancing (`(Get-Cluster).CsvBalancer = 0`) where snapshots are used.

## Chunk store (per source volume)

The layout follows restic's model of immutable, self-describing packs, simplified for v1:
- **One store per source.** Dedup happens only within a source volume, so every source has its own store under `sources\<hash>\`, with its own locks, packs and manifests. GC of one volume never blocks another volume's snapshots.
- **No index files.** v1 never repacks, so a chunk never moves once written. Each manifest therefore records every chunk's location directly.

| Element | v1 choice |
| --- | --- |
| Chunk | 65,536 bytes of the virtual disk; chunk i = bytes [i × 65,536, (i+1) × 65,536) |
| Hash | SHA-256 via System.Security.Cryptography, verified on every read |
| Zero chunk | Never stored; a zero run in the manifest |
| Compression | Per chunk, BCL only; stored raw if it doesn't shrink; a codec byte per entry (M0 picks Deflate or Brotli, or Zstandard if the .NET 11 BCL has it) |
| Pack | ~64 MiB, one stream's, sealed, then immutable; `packId` = random GUID. Entries (codec, raw length, stored length, hash, data), then a footer (entry table, its SHA-256, magic); a pack alone can be re-read |
| Manifest | Binary: magic, version, JSON header, a **sorted, distinct `packId` list** with its own checksum (written at seal time; a few KB), then a run-length table of zero runs and **location runs** (per chunk: hash, `packId`, offset, stored length, codec; about 1/1150 of the allocated data), then a SHA-256 trailer. The header holds pool, snapshot, source, virtual size, sector sizes, chunk size, creation time, fsType, storage ID, `attemptId`, `allocatedBlocks`, `sourceVirtualDiskId` and the store's GC generation at the time of the cut. Consistency lives only in the record, which is the authority |

- **Store locks** (per source store).
  - **Shared** (stream, restore, verify): if `gc-pending` is held, wait until the deadline, then `notReady`. Otherwise open `gc.lock` exclusively, create and hold a `locks\` file, then close `gc.lock`.
  - **Exclusive** (GC): hold `gc.lock` and confirm that no `locks\` file is held. If one is held, release `gc.lock` and back off 10 min. A back-off never touches `gc-last.json`.
  - **Writer preference:** after `GcMaxWaitHours` (6), GC holds `gc-pending`, so new shared users wait while existing ones drain.
- **Lock order** (global): store lock → `PoolLocks`/`_quota.lock` → CSV-wide resources (slots, `_cut.lock`). `<snap>.lock`, with `cutrate.lock` nested inside it, is a **leaf**: it may be taken while holding anything, but nothing is waited on while holding it. Every lock wait is also bounded.
- **Lock fences.** A long-held lock handle could lapse during a CSV event while the stream carries on. So:
  - GC never deletes a pack younger than 24 h (or `GcMaxWaitHours` × 2, if larger).
  - The store's GC generation in `gc-last.json` is incremented **only after** GC holds `gc.lock` and has confirmed that no shared lock is held. A GC attempt that backs off never changes the generation.
  - A stream or restore records the generation when it takes its shared lock. Before renaming its manifest, it checks two things: its lock file still exists with the same file ID, and the generation is unchanged. It checks again after the rename and before moving the record to `ready`.
  - If either check fails, the stream deletes the manifest and fails as retryable, and its packs become orphans for GC.
  - Takeover (see the state machine) doesn't need the generation: GC's live set already includes a `streaming` record's manifest with a matching `attemptId`. Instead it checks that every pack the manifest references exists.
- **Crash ordering (stream).**
  1. Seal the last pack (footer, flush).
  2. Write the manifest (temp `.<attemptId>.tmp`, flush), check ownership and the fence, rename, then check the fence again.
  3. Move the record to `ready`, then release `.str`.

  A crash leaves only orphan packs, which GC removes.
- **Reading.** The manifest gives each chunk's pack and offset directly. A pack's footer is verified once per reader (cached). A missing pack, or a hash mismatch → `snapshotCorrupt`, never zeros.
- **Garbage collection** (per source store).
  1. **Trigger.**
     - 10 min after the last DeleteSnapshot of that source, at most every `GcMinIntervalHours` (6), unless deleted snapshots exceed 20 % of that source's records.
     - Nightly at `GcHourLocal`, but only if the store's `gc-dirty` file exists. DeleteSnapshot, the reaper and stream failures touch it, from any host or the CLI, and GC clears it under `gc.lock`. Without repack, nothing else creates garbage.

     One host collects each store. **No cluster settings at all → GC, the reaper and clean-up are idle**, because the agent changes nothing without settings.
  2. **Mark** (exclusive).
     - Each verified manifest whose record is `ready`, or `streaming` with a matching `attemptId`, contributes the `packId` list section of its manifest (read alone, with its own checksum, not the whole manifest) to a set of live packs. The set is small (one entry per pack), so it needs no temporary files and no external sort.
     - **Record reads use the three-way rule.** "Can't tell" keeps the manifest and its packs live.
     - **Manifest deletion.** A manifest is deleted only when its record was read cleanly under `<snap>.lock` in a state that doesn't own it. DeleteSnapshot and the reaper always go through `deleting`. A manifest whose record is missing is an orphan only after two GC runs at least 24 h apart have seen it missing (tracked in `gc-last.json`).
     - **Bad manifests.** A manifest that is confirmed not found during mark (deleted meanwhile) is skipped. Only a content or checksum failure aborts that store's GC, with an Error, a metric and an alert rule. The runbook step is `snapshot verify`, then `snapshot delete --name`.
  3. **Sweep.** Delete packs that aren't in the live set and are older than the fence age. Partly-dead packs stay (no repack in v1).
  4. **Clean-up:**
     - stale restore files (`.lck` gone, older than 1 h);
     - manifest temp files older than the fence age whose record isn't `streaming` with that `attemptId`;
     - reaped records (see the state machine);
     - `deleting` records with no liveness file;
     - a whole `sources\<hash>\` store with no manifests, no packs, no records naming the source and no held lock (removed while holding its `gc.lock`);
     - `restored\` markers whose volume doesn't exist and whose restore isn't live;
     - request files whose record is missing or isn't `requested`;
     - packs in `lost.json` that no live manifest references any more.
  5. **Monitoring.** A Warning is logged if GC hasn't completed for 24 h.

## Restore flow

1. A PVC with `dataSource: VolumeSnapshot` reaches CreateVolume on the selected node. external-provisioner only passes a snapshot whose `readyToUse` is true.
2. The driver parses the ID.
   - Malformed → `NotFound`.
   - Another storage ID → `ResourceExhausted`, which makes the provisioner reschedule. The message names the snapshot's segment.
   - For multi-segment clusters, the runbook recommends StorageClasses with `allowedTopologies` for restores.
3. **`restoreVolume {name, sizeBytes, snapshotName, fsType, expectedStorageId}`.** After the create prelude, checks run in this order:
   1. **Existing file:** `<name>.vhdx` with a matching size and a `restored\` marker naming this snapshot → `created:false`. Any other existing file → `alreadyExists`.
   2. **In progress:** try to take `restore\<hash>.lck` first (`FileShare.None`, `DeleteOnClose`). If it is held elsewhere → `volumeRestore {inProgress, bytesDone, bytesTotal}`, answered from `.progress` by any host. The polled host stamps `.poll` (each file has a single writer, so no update is lost). A reservation naming a different snapshot → `alreadyExists`. If this request got the `.lck`, any previous restore is stale: delete its partial and continue, holding the `.lck` from now on, so the reservation (step 8) is only ever written by a `.lck` holder. Can't tell → `notReady`.
   3. **Snapshot:** take the source store's shared lock first, then `<snap>.lock`, held only through sub-step 3.8 (the reservation). After that, the `.lck` protects the snapshot, and the background writer holds its own shared store lock. The snapshot must be in the caller's pool and `ready`. Missing → `notFound`; not ready → `notReady`. DeleteSnapshot checks under `<snap>.lock` for held restore `.lck`s that name the snapshot, so it can't delete the manifest between this check and the reservation.
   4. **Size and type:** for a restore the CSI bypasses `CreateVolumeRules.ChooseSize`'s defaults. It sends 0 when `required_bytes` is 0, the agent uses `sourceVirtualSizeBytes`, and the CSI checks `limit_bytes` against the size the agent answers. `sizeBytes` is rounded up to a whole MiB, as for `createVolume`, and must be at least `sourceVirtualSizeBytes`. A recorded `fsType` must match; a null one skips the check, and an empty requested `fs_type` takes the snapshot's `fsType`.
   5. **Enabled:** only now; a **new** restore is refused with `snapshotsDisabled`.
   6. **Slots:** a restore slot must be free, and the host not draining → otherwise `notReady`.
   7. **Limits,** under `PoolLocks` + `PoolQuotaLock`: `Suspended`, `MaxVolumeGB`, `MaxVolumes` and the quota, counting reservations; and physical space, `allocatedBlocks` × 1 MiB + 1 %, against free space minus the reserve.
   8. **Reservation:** write `restore\<hash>.json` (name, target size, snapshot).
4. **`deleteVolume` during a restore.** `deleteVolume` probes `restore\<hash>.lck` **before** it stats the volume file. If the probe finds it unheld, it re-stats the volume file afterwards, so "not held and not found" really means no restore is running or about to move a file into the pool.
   - **Held:** it creates `restore\<hash>.cancel`. The writer checks for it every 30 s, and again under `VolumeLocks` right before the final move, then deletes its partial and reservation. Until the `.lck` is released, `deleteVolume` answers `notReady`.
   - **Can't tell** (the `.lck` probe fails some other way): `notReady`, never `deleted:false`.
   - **Not held:** it deletes the stale partial and reservation. Then the re-stat decides: the volume file is there (a restore finished in between) → the normal delete; confirmed not found → `deleted:false`.

   A restore therefore never moves a VHDX into a pool after its volume was deleted.
5. **Volume paths stay safe.** The snapshot hooks in ordinary volume operations (reservation counting, `deleteVolume`'s `.lck` probe) never fail a volume request because of `_snapshots`:
   - a confirmed-missing `_snapshots` or `restore` folder means no reservations and no restore. A negative result is cached only while this host's applied `Snapshots:Enabled` is false, and then for at most `ClusterConfigPollSeconds`. Otherwise the folder is stat'ed on each create, resize or delete (one cheap stat), so another host starting a restore is never missed;
   - an untrusted `_snapshots` means reservations are ignored, with an Error;
   - only `deleteVolume`'s "can't tell" answers `notReady`.

   M3 regression tests cover this: with snapshots never enabled, and with `_snapshots` untrusted or unreadable, create, resize and delete behave exactly as before.
6. **Reservations everywhere.** Every usage and count computed under `_quota.lock` adds the reservations whose `.lck` is held: `PoolCapacity` (create, resize, capacity), `PoolCommand`, `pool list` and `MaxVolumes`. Counters that hold the lock delete stale reservations; read-only counters skip them.
7. **Writer.**
   - The partial starts as an empty dynamic VHDX that Hyper-V creates (`CreateVirtualDiskAsync`, which gains sector-size parameters: today the constants `LogicalSectorSizeBytes`/`PhysicalSectorSizeBytes` in `CimHyperVHost.Disks.cs` fix 512/4096. The `IHyperVHost` signature change also touches `GuardedHyperVHost`, `ReadOnlyHyperVHost` in `Support/SupportContext.cs` and the test fakes; 1 MiB blocks, sector sizes from the manifest, the requested size) under `restore\`, so the headers, the metadata and a fresh Page 83 are Hyper-V's own.
   - Our writer only appends payload blocks and updates BAT entries (which have no checksum; interleaved bitmap entries are left as Hyper-V laid them out) while nothing else has the file open. Before the final flush, it updates the header with new `FileWriteGuid` and `DataWriteGuid`, a new sequence number and a CRC-32C, as the VHDX spec requires after data changes.
   - Chunk locations come straight from the manifest, already in offset order: no index lookup, no sort, no temporary files. Blocks are allocated only where a chunk is non-zero.
   - Every chunk is verified. A mismatch → `snapshotCorrupt`, and the partial and reservation are deleted.
   - Every 30 s (or 1 GiB written) it updates `.progress`, checks for `.cancel`, and re-checks free space.
8. **Finish.**
   1. Flush and close the partial (the `.lck` stays held).
   2. Validate with WMI: dynamic, the right size, and a `VirtualDiskId` that isn't `sourceVirtualDiskId`.
   3. Write the `restored\` marker.
   4. Under `VolumeLocks`, with the root available: `File.Move(partial, <pool>\<name>.vhdx, overwrite: false)`.
   5. Still under `VolumeLocks`, fix the ACL. Then delete the reservation and release the `.lck`.
9. **Abandoned restores.** If `.poll` is more than 30 min old, the restore is cancelled. If M0 shows external-provisioner leaves a late-finished volume behind, the reconciler warns about unattached volumes whose marker is older than 24 h, and `pool list`/`volume show` flag them.
10. **In-call wait.** CreateVolume polls every 2 s for up to 60 s, including on `notReady` (csi-sanity creates from a snapshot at once), then returns `Aborted`, which is non-final. FakeAgent simulates multi-second restores.
11. **`content_source`.** The response always carries `content_source.snapshot.snapshot_id`, including `created:false`, because external-provisioner deletes a volume whose response lacks it.
12. **First stage of a restored volume.**
    - **Marker visibility.** `getVolume`/`volumeAttached` return `restoredFrom` while the marker exists. Only a positive "`restored` folder exists" result is cached; attach re-checks a negative one, and the writer updates its own cache. The handshake's `attachedDisks` carry `restoredFrom` from the reconciler's cache.
    - **Fix-ups** are chosen by `blkid -p`:
      - **xfs:** replay the log with a one-off `-o nouuid` mount in a **throwaway mount namespace**: `unshare --mount --propagation private <absolute mount path from the pinned KnownTools lookup> -t xfs -o nouuid <dev> /run/hypervolume/replay`. The absolute path keeps the child from resolving `mount` through `PATH`.
        - The container's own propagation isn't relied on: a container with a Bidirectional volume may have a shared rootfs.
        - The namespace, and the mount with it, vanish when `unshare` exits, even if the driver dies. The log is replayed at mount time.
        - The driver then waits until the device can be opened `O_EXCL`, so the implicit unmount has finished.
        - `unshare` (util-linux) is added to `KnownTools` and the Dockerfile tool check.
        - M4 checks that no mount is left in the host's `findmnt --task 1`. This is the only use of `nouuid`, allowed only while `restoredFrom` is set. Once the `O_EXCL` open succeeds, run `xfs_db -x -c "uuid generate"` (extracted from `xfsprogs-extra` like `xfs_growfs`, `scanelf`-checked, version-checked, added to `KnownTools`).
      - **ext4:** keeps its UUID.
      - **After the mount,** grow the filesystem.
    - **Acknowledgement.** The driver then sends `ackRestore`, including from NodeStage's fast path. `ackRestore` is idempotent: it rewrites the marker with `acked: true` instead of deleting it. `restoredFrom` is returned only while the marker isn't acked. The `created:false` check (step 3.1) still finds the marker, so a late duplicate CreateVolume stays idempotent. `deleteVolume` deletes the marker.

## Pool limits and settings

**`Snapshots` section in cluster.json** (validated in full; every setting hot-reloads):

| Setting | Default | Range |
| --- | --- | --- |
| `Enabled` | false | |
| `MaxConcurrentShadows` | 2 | 1–8 |
| `MaxStreamsPerHost` / `MaxRestoresPerHost` | 1 / 1 | 1–4 |
| `ShadowWarnMinutes` / `ShadowMaxHoldHours` | 240 / 8 | 10–4319 / 1–72; `ShadowWarnMinutes` < `ShadowMaxHoldHours` × 60 |
| `AllowForeignShadows` | false | |
| `AssumedStreamMBps` | from M0 | 10–10000 |
| `GcHourLocal` / `GcMaxWaitHours` / `GcMinIntervalHours` | 3 / 6 / 6 | 0–23 / 1–168 / 1–168 |
| `StreamHashSetMB` | 256 | 64–2048, host-wide, split across the host's running streams |
| `MinFreePercent` | 10 | 1–50; `ReservePercent` + `MinFreePercent` ≤ 60 |
| `DefaultCutsPerHourPerPool` | 30 | 1–50 (bound: cuts/h × 70 s of `_cut.lock` < 1 h) |
| `ParkAfterMinutes` / `HolderTimeoutMinutes` / `CapacityParkAfterMinutes` | 15 / 10 / 120 | 5–1440 |

- **With no cluster settings at all:** every mutating snapshot path is idle, as for volumes: no cuts, streams, restores, GC, reaper or clean-up. Only read-only answers continue.
- **While `Enabled` is false:**
  - new snapshot records, `prepareCut`, `pendingCuts` and new restores get `snapshotsDisabled`;
  - no `requests\` scan runs;
  - existing records answer, running streams and restores finish, and frozen cuts can still commit, confirm or abort;
  - delete, list, `ackRestore`, GC, the marker check and reservation counting continue.
- **Per pool** (`PoolsOptionsValidator`):
  - `MaxSnapshots`: null or 1–100000; counts every record, parked records and tombstones included; a soft limit.
  - `SnapshotCutsPerHour`: overrides the default.
  - `pool set` writes both under `_quota.lock`.
  - `Suspended` refuses new snapshots and restores.
  - `pool list` shows the snapshot count and store bytes, from a listing done by the CLI.
- **VolumeSnapshotClass parameters:** the `--extra-create-metadata` keys are accepted. `csi.storage.k8s.io/volumesnapshot/name` and `…/namespace` are used only to post the `crashConsistent` event **on the VolumeSnapshot**. It is namespaced, the API server accepts the event in its namespace, and it is what users `kubectl describe`. `KubernetesApi` gains a GET of `snapshot.storage.k8s.io/v1` `volumesnapshots/<ns>/<name>` to fill the event's `involvedObject` UID (the snapshot RBAC in the enabled render allows it). The other keys are ignored. Anything else → `InvalidArgument`, naming the key.

## Wire protocol additions

`protocolVersion` stays 1 (pre-release rule). Each message gets a record, union case, codec arm, converter arm, `[JsonSerializable]` entry and tests.

| Request | Response | CSI path |
| --- | --- | --- |
| `requestSnapshot {snapshotName, sourceName, expectedStorageId}` | `snapshotStatus` | pool |
| `getSnapshot {snapshotName, expectedStorageId}` | `snapshotStatus` | pool |
| `pendingCuts {}` | `pendingCutList {cuts}` (≤ 64) | pool |
| `prepareCut {cutNonce, snapshotName, sourceName, expectedStorageId}` | `cutPrepared {cutToken?, outcome, status?}` | pool |
| `getCut {cutToken, cutNonce}` | `cutState {state, failureCode?, message?, placement?}` | freeze connection |
| `commitCut {cutToken, cutNonce, consistency, fsType}` | `cutCommitted` | freeze connection |
| `confirmCut` / `abortCut {cutToken, cutNonce}` | `cutConfirmed {state}` | freeze connection (abort over the pool if it was never opened) |
| `deleteSnapshot {snapshotName, expectedStorageId}` | `snapshotDeleted {pool, snapshotName, deleted}` | pool |
| `listSnapshots {maxEntries?, startingToken?, sourceName?, snapshotName?}` | `snapshotList` (≤ 100 per page) | pool |
| `restoreVolume {name, sizeBytes, snapshotName, fsType?, expectedStorageId}` | `volume {created}` or `volumeRestore` | pool |
| `ackRestore {name, expectedStorageId}` | `volumeRestoreAcked` | pool |

- **Reply fields** (exact; nothing else from the record goes on the wire):
  - `snapshotStatus`: `pool`, `snapshotName`, `sourceName`, `state`, `placement`, `creationTimeUtc` (only under the `reported` rule), `sizeBytes`, `consistency`, `readyToUse`, `failureCode`, `terminal`, `message` (generic text, plus the holder VM's short name for `waitingForHolder`/`holderNotCutting`).
  - `pendingCutList.cuts[]`: `snapshotName`, `sourceName`.
  - `snapshotList.snapshots[]`: `snapshotName`, `sourceName`, `creationTimeUtc`, `sizeBytes`, `readyToUse`.
  - `cutPrepared`: `cutToken`, `outcome`, `status` (a `snapshotStatus`).
  - `cutState.placement`: `controllerVmbusId`, `controllerLocation`, `virtualDiskId`.
  - **Host-side only:** `cutHost`, `attemptId`, `cutCount`, backoff times, liveness, and paths. The `WireDisclosure` sweep asserts this.
- **Cut-message key rule** (per connection, for these message types only; the revocation window is the existing 60 s authorisation lapse). On a connection authorised by a trusted read within the last 60 s, `getCut`, `commitCut`, `confirmCut` and `abortCut` are answered from the cached trusted key without waiting on a reload, under the existing `MaxFallbackAge` and changed-file rules. The handshake is unchanged.
- `getVolume`, `volumeAttached` and the handshake's `attachedDisks` gain `restoredFrom`.
- **Budgets.** Every handler except `commitCut` answers within 20 s. `commitCut` is bounded by the `DoSnapshotSet` deadline plus 5 s, which must stay under `--agent-timeout`. With `--snapshots`, the driver requires `--agent-timeout` ≥ 30, enforced by option validation and a chart guard. Preparation, agent-side cuts, bookkeeping, streams and restores run in the background. `commitCut` ≤ 20 s + reply; `confirmCut` ≤ 20 s; `deleteSnapshot` never waits.
- **Idempotency.**
  - `prepareCut` with the same nonce while its token lives returns the same token.
  - `commitCut`, `confirmCut` and `abortCut` are idempotent per token.
  - An unknown, expired or foreign token, or another nonce → `cutExpired`.
- **New codes.**
  - Retryable: `cutExpired`, `vssProviderUnavailable`, `snapshotStoreUntrusted`, `snapshotCapacityBusy` (until it parks).
  - Non-retryable: `snapshotsDisabled`, `volumeTooLargeForShadow` (parked), `cutNotCompleting` (parked), `foreignShadowsPresent` (parked), `diffAreaNotConfigured` (parked), `unsupportedDisk`, `snapshotDataLost`, `snapshotCorrupt`, `shadowExhausted`, `holderNotCutting`, `snapshotsUnsupportedVolume`.
  - Existing codes are reused where they fit.

## CSI RPC semantics

- **Capabilities** (node mode with `--snapshots` only): `CREATE_DELETE_SNAPSHOT`, `LIST_SNAPSHOTS`.
- **CreateSnapshot** returns `snapshot_id`, `source_volume_id`, `creation_time`, `size_bytes` (= `sourceVirtualSizeBytes`, the source's virtual size, which csi-snapshotter copies to `restoreSize`) and `ready_to_use` (true only from `ready`).
- **DeleteSnapshot**, under `<snap>.lock`:
  - `requested` or `parked` → removed at once;
  - `cutting` → `deleting`, answered `deleted:true`;
  - `streaming` → `deleting`, answered `deleted:true` at once. The streamer re-reads its record every 30 s or 1 GiB read. On `deleting`, or a changed `attemptId`, it cancels, releases its shadow and removes the record. Once `.str` is gone, GC finishes the job;
  - `deleting` → `deleted:true`;
  - `deleting` with no liveness file → finish the removal;
  - `ready` or `failed` → `deleting` first, then the manifest, then the record;
  - a snapshot that a live restore names → `notReady`;
  - missing → `deleted:false`.

**Error mapping** (new columns in `Rules/ErrorMapping.cs`):

| Condition | CreateSnapshot | DeleteSnapshot | ListSnapshots | CreateVolume (from snapshot) |
| --- | --- | --- | --- | --- |
| Empty name / ID; unknown class parameter | `InvalidArgument` | `InvalidArgument` | n/a | `InvalidArgument` |
| Malformed ID | `NotFound` | OK | empty | `NotFound` |
| Foreign storage ID | `FailedPrecondition` | `FailedPrecondition` | empty | `ResourceExhausted` |
| `notFound` | `NotFound` (record parked) | OK | empty | `NotFound` |
| `alreadyExists` | `AlreadyExists` | n/a | n/a | `AlreadyExists` |
| `holderNotCutting`; `cutNotCompleting`; `foreignShadowsPresent`; `diffAreaNotConfigured`; `volumeInUse` (Saved holder); `inCheckpointChain`; `quotaExceeded`; `insufficientSpace`; `volumeTooLargeForShadow`; `snapshotCapacityBusy` past 120 min; long wait | `FailedPrecondition` (final; record parked) | n/a | n/a | quota → `OutOfRange`, space as createVolume today |
| `snapshotsDisabled`, `unsupportedDisk`, `shadowExhausted`, `snapshotsUnsupportedVolume`; untrusted store with no record | `FailedPrecondition` | n/a | n/a | `FailedPrecondition` (disabled) |
| `snapshotDataLost` | `Internal` | n/a | n/a | n/a |
| `snapshotCorrupt` | n/a | n/a | n/a | `Internal` |
| `invalidToken` | n/a | n/a | `Aborted` | n/a |
| Size below snapshot / fsType mismatch | n/a | n/a | n/a | `OutOfRange` / `InvalidArgument` |
| Restore in progress past 60 s | n/a | n/a | n/a | `Aborted` |
| Retryable: `notReady`, `vssProviderUnavailable`, `snapshotCapacityBusy` (under 120 min), `cutExpired`, untrusted store on an existing record, `vhdRootUnavailable`, `poolKeyUnavailable`, transport, holder wait under 10 min | `Unavailable` | `Unavailable` | `Unavailable` | `Unavailable` |

## Kubernetes integration

- **Main chart, `snapshots.enabled`** (default false):
  - the driver gets `--snapshots=true` and the `preStop` hook;
  - the thaw-guard container (privileged, kubelet dir and `pluginDir`, a metrics port in the port-clash guard);
  - `csi-snapshotter` (`--node-deployment`, `NODE_NAME`, `--extra-create-metadata`, `--timeout=150s`, `--retry-interval-max=60s`, pinned by digest);
  - the provisioner gets `--retry-interval-max=30s`, enabled render only, and keeps `--snapshot-orphan-sweep-interval=0` until M0 checks what the sweep does in the pinned provisioner; its RBAC is now granted, so the value is decided on that basis;
  - snapshot RBAC in `rbac-node`;
  - a default `VolumeSnapshotClass`, gated on `.Capabilities.APIVersions`;
  - `snapshots.installController` (default false) deploys `snapshot-controller` with `--enable-distributed-snapshotting`.
- **NOTES:**
  - exactly one controller must run;
  - if the CRDs are missing, NOTES warn, but don't fail the render;
  - Velero and other backup tools need timeouts of at least the stream time.
- **Render checks.** The default render stays byte-identical (`check-equivalence.sh`, `ExpectedOmissions` unchanged). A second check covers the enabled render with `--api-versions`. `test/chart/ChartCheck.cs` gains:
  - the snapshotter's upstream `rbac.yaml` as an input;
  - per-render expected omissions. In the enabled render, the provisioner's volumesnapshots and volumesnapshotcontents rules are granted (restore needs them), so the `rbac-node.yaml` comment changes there.
- **CRDs.** A separate chart, `charts/hypervolume-snapshot-crds`, carries the pinned upstream CRDs as templates with `resource-policy: keep`. They are pinned to the same external-snapshotter release as `snapshot-controller` and csi-snapshotter. VolumeGroupSnapshot CRDs are left out, and the group-snapshot feature gate stays off.
- **Turning snapshots off after use.** NOTES and the runbook say to delete VolumeSnapshots first. Otherwise no csi-snapshotter remains to clear their finalizers; the runbook gives the manual removal.
- **Runbook additions:**
  - relabelling a stuck content (`managed-by`);
  - labelling static contents;
  - detecting a controller without distributed snapshotting (contents with an empty `managed-by` label);
  - multi-segment restores;
  - `storage regenerate-id` strands snapshots (`snapshot delete --all-for-pool`, then remove the contents' finalizers; regenerate-id's warning mentions snapshots);
  - an antivirus exclusion for `_snapshots`.

## Operations

- **Agent CLI:** `snapshot list|show|verify|gc|stats|drain|delete [--pool]`, elevated with the root available.
  - `verify` hash-checks chunks and records missing or corrupt packs in `lost.json`. Every write of `lost.json` (verify, GC clean-up) is a read-modify-write under the store's `gc.lock`.
  - `gc` takes `--dry-run`.
  - `delete --name <snap> --confirm` or `--all-for-pool --confirm` follows the DeleteSnapshot rules.
  - `verify`, `gc`, `drain` and `delete` are audited.
- **Support snapshot:** a `hypervolume.snapshots` collector for records, held locks and liveness files, store sizes, GC results, the drain flag and helpers. Never data.
- **Logs:**
  - shadow held too long (Warning);
  - helper breaker (Error);
  - GC results (Information);
  - verify failures and `snapshotCorrupt` (Error);
  - per-cut timeline and stream rate (Information).
- **Metrics:**
  - snapshot RPC latency and results;
  - cuts by consistency; a Kubernetes event on the VolumeSnapshot when a cut is confirmed `crashConsistent` (CSI has no field for it), and a line in the docs;
  - freeze-duration histogram;
  - watchdog, `EINVAL`, `EBUSY` and thaw-guard thaws, plus quarantined entries;
  - an alert rule for thaw-guard thaws.
- **Periodic verify:** a runbook step.

## Failure handling

| Failure | Handling |
| --- | --- |
| Driver process or container dies while frozen | Thaw guard at 45 s; the restarted driver thaws first |
| Pod deleted, or node rebooted, while frozen | `preStop` and the guard; a reboot ends the freeze, and previous-boot entries are dropped |
| Someone else thaws or freezes | `EINVAL` → abort; `EBUSY` → `notOurs`, never thawed by us |
| Agent dies while frozen | The driver thaws at once when the connection is lost (watchdog at 30 s as the backstop); `.cut` released; the Job object kills the helper |
| Driver dies after commit | Confirm deadline → `crashConsistent` |
| VSS stuck | Helper killed; breaker if it won't die |
| Checkpoint mid-cut | Re-check in the shadow |
| Agent restart mid-stream | Drain avoids it; otherwise a re-cut, or a tombstone if `reported` |
| Long wait, quota or space, holder down | Final error, record parked, VolumeSnapshot stays deletable |
| Space low | Store and shadow stop at their thresholds above the reserve |
| Restore crash or live migration | `.lck` liveness and the shared `.progress` file; abandoned after 30 min without polls |
| Corruption | `snapshotCorrupt`; `verify` plus `lost.json` re-stores data on the next snapshot |
| GC versus stream or restore | Readers-writer locks with writer preference; three-way record reads |
| Two driver processes in one VM | `cutNonce` |
| Liveness can't be told | Nothing taken over; attempt IDs stop stale owners |
| Labelled snapshotter node down | Runbook relabel |

## Spikes (M0, gating: decide before M1 starts)

- [ ] **VSS through the helper, per volume type** (NTFS CSV, ReFS CSV, local NTFS and ReFS):
  - a helper on another node can query, and `DeleteSnapshots`, a set created by a different node, with the coordinator on either side. **Fallback** if it can't: a set listed in another host's `_sets` file counts as present until that host's own sweep removes it, or until an admin runs `snapshot gc --orphan-shadows` on that host;
  - context and provider;
  - shadow readable with the VM on the same node and on another;
  - path mapping;
  - `hv_vss_daemon` not triggered;
  - auto-release and release latency when the helper is killed;
  - Job-object kill when the agent is killed;
  - `DoSnapshotSet` duration and the CSV-wide write pause;
  - two hosts racing;
  - two shadows held at once;
  - diff-area location and maximum;
  - other VMs' I/O latency while a shadow is held;
  - `.avhdx` visible in the shadow;
  - the agent's CIM and MSCluster calls unaffected.
- [ ] **The shadow stays fixed under writes:** hash the shadow's copy of the VHDX at the start and end of a stream-length hold while the VM writes heavily. Run it with the VM on the coordinator, on a non-coordinator node that creates the shadow, and across a coordinator move and redirected I/O. The hashes must be identical.
- [ ] **VHDX in a shadow:** how often `LogGuid` ≠ 0; fixtures, including one larger than a chunk ratio and one taken after `fstrim`.
- [ ] **.NET 11 BCL:** SHA-256 throughput and the available codecs.
- [ ] **CSV durability and locks:** flush and rename durability during redirected I/O; open-handle locks across nodes; which errors a CSV returns for a missing file while redirected or paused.
- [ ] **`VirtualDiskId`:** WMI `VirtualDiskId` equals Page 83.
- [ ] **Distributions:** which ship CRDs or a controller, and with which flags.
- [ ] **Upstream behaviour:**
  - csi-snapshotter's `creationTime` handling, its re-calls until ready, and how final errors clear the annotation;
  - external-provisioner's `content_source` check and readiness gating, and what happens to a volume that finishes after its PVC was deleted;
  - whether a VolumeSnapshot deleted while its record is parked is removed reliably, before the sidecar's next retry; whether `status.error` clears after a later success, whether csi-snapshotter keeps re-calling CreateSnapshot after a final error (re-arming depends on it), and how Velero and snapscheduler react to final and non-final errors. **Decision point:** if a parked VolumeSnapshot can't be re-armed, every parking condition becomes non-final instead.
- [ ] **Image:** `xfs_db` libraries and `uuid generate`.

- [ ] **Copy-on-write acceptance.** At a representative load, with a shadow held and one of our own streams writing packs to the same CSV: other VMs' p99 write latency must rise by no more than 2× (or 5 ms, whichever is larger), and diff-area growth per hour must fit the runbook's reserve sizing. The thresholds go into `evidence.md`.

- [ ] **Freeze-length decision.** The guest stays frozen across `DoSnapshotSet`, and **25 s is the hard upper bound on a freeze**.
  - If `DoSnapshotSet` p99 + 3 s exceeds 20 s on any supported volume type, stop and return to Oliver with two options:
    - (a) a different approach;
    - (b) a v1 with crash-consistent cuts only: no freeze, so no freeze journal, thaw guard or freeze connection. That is a large simplification.
- [ ] **Shadow survival.** Power off the requesting host with the coordinator on another node: is the shadow released, and when? Move the CSV coordinator while a shadow is held: does the shadow survive or vanish? "Vanished" is a separate outcome from "drifted". If a routine move kills held shadows, return to Oliver: post-report tombstones would be common.

If VSS fails (no writer-less shadow), the shadow drifts in any topology, the copy-on-write acceptance fails, or a decision point above is hit, stop and return to Oliver before M1.

## Milestones and test plan

- [ ] **M0** spikes (above).
- [ ] **M1 Chunk store:** packs, manifests with locations, locks and fences, crash ordering, read/verify, GC mark and sweep, parsing hardening. Tests:
  - byte-for-byte round trips;
  - temporal dedup ratio;
  - crash injection at every ordering point;
  - several processes writing one store;
  - GC against streams, with writer preference;
  - three-way record reads under replace contention;
  - torn packs, bad manifests and fuzzed headers refused;
  - a 1 TiB scale test with bounded memory.
- [ ] **M2 VHDX reader and writer.** Tests:
  - Hyper-V fixtures, including a dirty log, a disk larger than a chunk ratio, and `fstrim`;
  - restored disks pass `Test-VHD`, attach with the inherited ACL, and pass the strict identity check beside their source;
  - WMI validation leaves the `restore` folder ACL trusted;
  - fuzzed headers, region tables, BATs and logs refused without crashing.
- [ ] **M3 Agent.**
  - **Scope:** settings and hot reload; records, liveness, request files, parking, reaper, tombstones and backoff; the VSS helper and guard; cut requests with tokens and the nonce; bookkeeping and the confirm deadline; the worker with the in-shadow checks; restore with `.lck`, `.progress`, reservations and space; cut-rate limit; ACLs; wire messages; CLI; support collector.
  - **Unit tests:**
    - every transition in the table;
    - every path into `requested` writes the request file;
    - resend idempotency;
    - owners dying in each state;
    - the `confirmed` and `reported` rules;
    - parking, then deletion, then the condition clearing → nothing left behind;
    - a backoff longer than 10 min → no `holderNotCutting`;
    - cross-pool, wrong-key, token and `WireDisclosure` sweeps;
    - renewal timing during a stream;
    - `Enabled` off with snapshots present, mid-freeze and mid-restore;
    - a delete-and-recreate loop is rate-limited;
    - `verify` → `lost.json` → re-stored;
    - stale reservations;
    - capacity queueing for 30 min doesn't park (only `CapacityParkAfterMinutes` applies);
    - foreign shadows during a backup window park and re-arm once they're gone;
    - GC mark and takeover read only the manifest's `packId` section;
    - a records folder with 100,000 records: handlers stay within budget;
    - several nodes racing for the last cut-rate token: exactly one is `included`, and the others are `deferred`;
    - a restore finishing between another host's `deleteVolume` probe and stat → a normal delete, never a leaked VHDX (two hosts);
    - foreign shadows on the VhdRoot volume → refused unless `AllowForeignShadows`;
    - two hosts: one enables snapshots and starts a restore while the other has a cached negative `_snapshots` result → the other host's `deleteVolume` still sees the `.lck`;
    - the snapshot after a full copy passes the pre-cut estimate;
    - a kill-released shadow is deleted explicitly and the slot freed without tripping the breaker;
    - a capacity wait spends no cut-rate token and doesn't count towards `holderNotCutting`;
    - an older snapshot deleted on another host while a newer stream copies tier-1 locations from its manifest, then GC, then the newer snapshot restores;
    - a remote holder in each VM state (only the lease is evidence);
    - every record write goes through the lock (stale-copy test across two processes);
    - orphaned-shadow sweep at agent start, and the VSS shadow count before a slot;
    - a root that resolves to the wrong volume → the cut aborts and C: is never shadowed;
    - takeover is queued to the worker, and handlers stay within 20 s;
    - DeleteSnapshot mid-cut → bookkeeping releases everything;
    - lock-fence violation (lock file replaced, GC generation changed) fails the stream;
    - `deleteVolume` during a restore cancels it;
    - DeleteSnapshot of a `streaming` record cancels within 30 s or 1 GiB;
    - a failed preparation waits 1 min;
    - no cluster settings → no GC;
    - per-source GC doesn't block another source's stream;
    - `pool remove` refused while records exist.
  - **Host tests:**
    - a cut under heavy writes;
    - agent and helper kills;
    - drain;
    - concurrent cuts from two hosts;
    - coordinator failover and redirected I/O during a cut, a stream and a restore;
    - an agent-side cut racing an attach;
    - a checkpoint between the gate and the commit;
    - record replace contention;
    - antivirus handles.
- [ ] **M4 CSI.**
  - **Scope:** `--snapshots`; the RPCs, error mapping and parameters; the cut queue; the freeze connection; mount discovery with the identity and `fstat` checks; the journal, watchdog, guard and quarantine; restore with the in-call wait and `content_source`; first-stage fix-ups; FakeAgent support.
  - **Tests:**
    - the csi-sanity snapshot suite (a fresh CreateSnapshot succeeds in one call; FakeAgent finishes a `cutByAgent` within the wait);
    - each pre-freeze abort cause repeated → `cutNotCompleting` parks after `ParkAfterMinutes`; an identity mismatch parks at once;
    - **image smoke test** (Native AOT): the thaw guard starts and serves `/metrics`, `--thaw-all` exits 0, and grpcurl calls CreateSnapshot and ListSnapshots;
    - driver-container kill mid-freeze → thaw ≤ 45 s;
    - agent kill → thaw ≤ 30 s;
    - watchdog before commit;
    - someone else thawing (rollout overlap, `preStop`);
    - `EBUSY`, including a crash right after it;
    - a crash between `FIFREEZE` and the `frozen` mark;
    - a stalled `FIFREEZE`, plus a second volume that the guard still thaws (non-blocking guard);
    - a node reboot mid-freeze;
    - quarantine;
    - two slow attaches occupying the pool during a cut;
    - a slow key reload during a cut: the commit is still answered from the cached trusted key;
    - a restage at the same LUN (identity mismatch);
    - two driver processes;
    - a host backup overlapping a cut;
    - xfs restored beside its source (including a null `fsType`), a dirty-log xfs restore, and ext4 beside its source;
    - restore to a larger size;
    - restore after the source was deleted;
    - live migration after commit and during a long restore.
- [ ] **M5 Helm + end-to-end** on kubeadm (k3s when available). Tests:
  - PVC → VolumeSnapshot → new PVC, with the PV surviving;
  - data integrity, with the writer on a non-coordinator node, for `fsFrozen` and `crashConsistent` restores (`xfs_repair -n` / `e2fsck -n` plus checksums);
  - a snapshot staged on another node than the labelled one;
  - live migration during a cut;
  - the labelled node down, then a relabel;
  - multi-segment restore;
  - a VolumeSnapshot deleted while queued or waiting for the holder;
  - a parked VolumeSnapshot deleted: no DeleteSnapshot and no re-arm, and the record is reaped after 2 × `CapacityParkAfterMinutes`;
  - a PVC deleted mid-restore;
  - a restore on another host than the stream's;
  - a bulk run of 20+ (throughput recorded);
  - Velero and snapscheduler behaviour, including one Velero run over more than 12 PVCs in one pool;
  - the default render still equivalent.
- [ ] **M6 GC and verify** at scale. Tests:
  - deletions reclaim fully dead packs, and the remaining snapshots restore;
  - writer preference under continuous streams;
  - a multi-TiB, many-snapshot GC run with bounded memory;
  - GC attempts that back off during a stream leave its fence unchanged, and the stream reaches `ready`.

Real-host checks go into `docs/testing/test-progress.md`; verified facts go into `evidence.md`.

## Docs impact

- **Ours:**
  - `CLAUDE.md`:
    - architecture: thaw guard, VSS helper;
    - reserved folders, settings, wire protocol;
    - CSI capabilities, options and modes;
    - `xfs_db`;
    - the `nouuid` exception;
    - under Security invariants: cross-host coordination also through the `_snapshots` lock, liveness and record files; the `.vhdx` delete exception for restore partials; reading a VSS shadow is not working around the VHDX lock (Oliver's decision, 7 Dec 2026);
    - the installer leaves `_snapshots` untouched.
  - `csi-design.md`: §1, the RPC table, §11 and §3.
  - `requirements.md`: digests.
  - `runbook.md`:
    - operations, verify, GC cost, drain;
    - frozen-filesystem recovery;
    - diff area;
    - relabelling;
    - multi-segment restores;
    - the capacity model and schedule;
    - regenerate-id;
    - antivirus exclusion;
    - manual thaw.
  - `docs/testing/*`.
- **Owner's (report only):**
  - README, CHANGELOG;
  - `architecture.md`;
  - `security.md` (store ACL, plaintext packs, `nouuid`, cross-pool shadow use);
  - `getting-started.md` (CRDs, controller flag and alpha status, backup-tool timeouts);
  - `monitoring.md`, `troubleshooting.md`;
  - `upgrading.md` (drain);
  - `command-line.md`.

## Deferred to later versions

- Cross-volume and cross-pool dedup; repack; per-pool snapshot byte quotas; batched cuts.
- A snapshot CSV or store outside VhdRoot; SAN-array dedup.
- Application-consistent hooks.
- Incremental manifests; resuming after an agent restart.
- Cross-segment restore; cloning.
- Scheduled verify; an automatic check for contents labelled with a missing node.
- Cloud Files placeholders; encryption at rest; off-site replication.
- A deduplicated block StorageClass over NBD on vsock.

## Known low-severity items

None open. See "Accepted risks and known possible issues" at the end.

## Review changelog

- **Round 1** (4 Critical, 9 High, 12 Medium, 5 Low): cuts rerouted through the node DaemonSet and agent cut requests; per-pool stores; restic-style packs and index with open-handle locks; VHDX log replay; reserved `_snapshots` with ACLs; writer-less VSS; freeze safety nets; the record state machine; checkpoint gate; xfs fix-ups; pool limits; off by default.
- **Round 2** (0/3/19/13): `content_source`; xfs dirty-log replay via `nouuid` and `xfs_db`; `EINVAL` thaw evidence and a freeze journal; the `reported` flag; idempotent cut messages; VSS guard; `--snapshots`; full error mapping.
- **Round 3** (0/3/15/19): `confirmCut`; thaw-guard container; checkpoint re-check in the shadow; asynchronous preparation; restore `.lck` and reservations; drain; two-phase GC.
- **Round 4** (0/1/16/15): dedicated freeze connection; locks after preparation; commit replies straight after `DoSnapshotSet`; confirm deadline; VSS helper process; GC writer preference.
- **Round 5** (0/1/11/18): Job-object helpers; `ready` waits for confirm; journal `thawed`/`notOurs`; final errors keep VolumeSnapshots deletable; early reporting kept as a decided trade-off.
- **Round 6** (0/1/10/17): parking; never-reported reaper; forced key reload; batch nonce; three-way liveness with attempt IDs; `MinFreePercent`.
- **Round 7** (0/1/10/11): quota and space park; `refreshKey` instead of token-only auth; manifests carry `attemptId`; replace retries; provider pinned; confirmed slot release.
- **Round 8** (0/0/5/23): size read before exposure; holder timer after backoff; 15-minute parking for long waits; disk identity check; bounded memory.
- **Round 9** (0/1/5/14): gating M0 test that the shadow stays fixed; shared restore progress; restore `Enabled` order; cut-rate limit; index scaling.
- **Round 10** (0/2/8/11): GC three-way record reads; batch index coverage; store lock before slots; state table completed; boot ID in the journal; supported volume types; backup-tool behaviour.
- **Revision 12 simplification** (Oliver's decision after round 10, which wasn't converging): removed batched cuts, cross-volume dedup, repack, `SnapshotQuotaGB` and shadow fairness. One volume per cut; temporal dedup only; GC deletes fully dead packs only. The plan went from 1,331 lines to 781. The dedup-scope change is flagged for Oliver under "Simplification".

- **Round 11 on revision 12** (0 Critical, 1 High, 9 Medium, 20 Low; all fixed).
  - **High:** lock fences: GC never deletes files younger than 24 h; streams check their lock file ID and the GC generation before renames.
  - **Stores:** one per source volume (simpler, and bounds GC); GC temp-space check.
  - **Restores:** `deleteVolume` cancels a running restore.
  - **Wire:** exact reply fields, with host-side fields listed.
  - **Preparation:** a 1-min wait after a failed one; cut-rate tokens consumed at `included`; default 120/h, exempt from parking.
  - **DeleteSnapshot** on `streaming` answers at once; the streamer cancels at the next pack seal.
  - **Trade-off text:** now states that all post-report failures are tombstones; a pre-cut space and hold-time estimate; `ShadowMaxHoldHours`.
  - **No cluster settings:** GC idle.
  - **M0:** a copy-on-write acceptance gate.
  - **Lows:**
    - restore holds `<snap>.lock` and the store lock;
    - guard thaws a frozen entry once, and has a `preStop`;
    - residual `EBUSY` case documented;
    - `size_bytes` defined;
    - chart tooling;
    - orphan request files cleaned;
    - `cutNonce` rename;
    - serialisation costs;
    - accurate dedup wording;
    - delete order;
    - `ackRestore` marks the marker acked;
    - GC keeps an entry in a verified pack;
    - freeze connection opened after `included`;
    - VHDX fuzzing;
    - bad-manifest alert;
    - thaw on connection loss;
    - `refreshKey` coalesced;
    - agent-side cut keeps its shadow;
    - no record for a missing source.

- **Round 12** (0 Critical, 0 High, 7 Medium, 15 Low; all fixed).
  - **`_cut.lock`:** taken only for the colliding VSS set-up calls; the `prepared` expiry is 20 s while it's held; a stated bound of 70 s per cut; default rate 30/h.
  - **Restore files:** single-writer `.progress`, `.poll` and `.cancel`.
  - **Timers:** space, cancel and ownership checks run every 30 s or 1 GiB, not per pack.
  - **Diff area:** must be on the same volume, with a maximum.
  - **GC orphans:** a manifest with a missing record is an orphan only after two runs 24 h apart.
  - **Volume paths:** never fail because of `_snapshots`, with regression tests.
  - **Capacity queueing:** non-final up to 120 min, with M0 checks on re-arm and status behaviour.
  - **Lows:**
    - the freeze-connection key rule replaces `refreshKey`;
    - stale rows fixed;
    - the "cut attempt" definition;
    - `snapshotCapacityBusy` listed;
    - hashed store folders;
    - fence re-check after the rename;
    - streamed tier 1;
    - `lost.json` cleared;
    - record owns consistency;
    - list and get skip `deleting`;
    - pre-freeze aborts exempt from backoff;
    - crash-consistent event;
    - `volumeTooLargeForShadow` parked;
    - GC releases its lock while backing off;
    - uncancellable syscalls on dedicated threads;
    - non-propagating replay mount.

- **Round 13** (0 Critical, 0 High, 3 Medium, 15 Low; all fixed).
  - **GC generation:** bumped only after GC confirms no shared lock, so back-offs never fail a stream.
  - **Parked records:** keep returning their final error until the condition clears, with a cool-off for `holderNotCutting` and capacity, so deletion isn't undone by the next retry.
  - **Pre-cut estimate:** moved into `prepareCut` (truly `deferred`, no token); persistent space failure parks.
  - **Simplification (a Low, adopted):** manifests carry chunk locations. That removes index files, index consolidation, restore's merge-join and re-sort, GC's temporary runs and `GcMemoryMB`.
  - **Lows:**
    - 30 s combined budget under `_cut.lock`;
    - single-writer journal with `.guard` files;
    - replay mount outside the kubelet dir;
    - takeover checks the GC generation;
    - global lock order;
    - waits only while a cut is in progress;
    - placement from the inventory, handlers ≤ 20 s;
    - Off-VM placement;
    - live-migration wording;
    - test text;
    - warning wording;
    - rate cap 50;
    - path arithmetic;
    - serialisation wording;
    - restore defaults, mismatch, can't-tell and ACL-under-lock.

- **Round 14** (0 Critical, 1 High, 7 Medium, 13 Low; all fixed).
  - **High:** an M0 freeze-length decision point (25 s hard bound; fallback: crash-consistent-only v1).
  - **Mediums:**
    - orphaned-shadow record, start-up sweep and a VSS count before slots;
    - M0 shadow-survival outcomes, CSV balancer off, and drain on every host;
    - volume-GUID and storage-ID checks around the shadow;
    - a temporal-aware pre-cut estimate;
    - takeover verification moved to the worker;
    - replay mount in a throwaway namespace (`unshare`);
    - a freeze-connection identity rule.
  - **Lows:**
    - `O_EXCL` check for leaked mounts;
    - manifest overhead 1/1150 in the capacity model;
    - 20 s handler budget;
    - Off-VM record creation;
    - token burst;
    - empty stores removed;
    - timing wording;
    - delete mid-cut;
    - the VHDX-lock reading added to Oliver's decisions;
    - restore partial created by Hyper-V;
    - parked records reaped sooner;
    - size read with log replay;
    - host-wide hash-set cap.

- **Round 15** (0 Critical, 0 High, 5 Medium, 12 Low; all fixed).
  - **Capacity:** checked in `prepareCut` (`deferred`); cut-rate tokens spent when `_cut.lock` is taken.
  - **Corrected cost** of dropping shadow fairness.
  - **Remote holders:** judged by their lease only.
  - **One write rule** for records.
  - **Non-blocking thaw guard.**
  - **Lows:**
    - agent-side cut wording;
    - `_sets` in the layout, and "HyperVolume shadows" defined;
    - VHDX writer header and GUID update (no BAT CRC);
    - `storedBytes`/`manifestBytes` recorded;
    - nightly GC only after changes;
    - first `getCut` within 10 s;
    - `hostPID` dependency;
    - restore lock span;
    - key-rule wording;
    - `O_EXCL` fd held for `notMounted`;
    - our own streams in the copy-on-write test;
    - tests.

- **Round 16** (0 Critical, 1 High, 4 Medium, 13 Low; all fixed), plus Oliver's two decisions recorded.
  - **High:** repeated pre-freeze aborts park as `cutNotCompleting` after `ParkAfterMinutes`; an identity mismatch parks at once.
  - **Mediums:**
    - the in-call wait covers `cutHere` and `cutByAgent` (csi-sanity);
    - the estimate is based on the actual tier-1 base;
    - an explicit delete of kill-released shadows;
    - the negative `_snapshots` cache is bounded.
  - **Lows:**
    - fairness cost and parallelism corrected;
    - confirm recorded in memory;
    - the content name used for the event;
    - deleted manifests skipped in GC;
    - `CreateVirtualDiskAsync` sector parameters;
    - preparation order around `_cut.lock`;
    - orphan-sweep flag decided by M0;
    - CRD pinning and the group-snapshot gate off;
    - turning snapshots off after use;
    - `gc-dirty` marker;
    - `lost.json` under `gc.lock`;
    - xfs wording;
    - AOT image smoke test.

- **Round 17** (0 Critical, 0 High, 4 Medium, 10 Low; all fixed).
  - **Cut-rate tokens:** checked and spent atomically in `prepareCut`.
  - **VSS shadow count:** queried by a helper only, cached, with an authoritative recount in background preparation.
  - **Restore `.lck`:** taken before the reservation; `deleteVolume` probes the `.lck` before the stat, then re-stats.
  - **Foreign shadows:** refused unless `AllowForeignShadows` (eviction risk).
  - **Lows:**
    - not-found code and re-arm check;
    - agent owns `_sets`;
    - `getCut` timer from authorisation;
    - warn < max-hold validation;
    - event API and namespace;
    - all `IHyperVHost` implementers;
    - guard uses HostToContainer;
    - absolute `mount` path under `unshare`;
    - takeover checks packs, not the generation;
    - `--agent-timeout` ≥ 30 with snapshots.

- **Round 18** (0 Critical, 0 High, 6 Medium, 9 Low; all fixed).
  - **Changeable VSS conditions park** (`foreignShadowsPresent`, `diffAreaNotConfigured`); `vssProviderUnavailable` is retryable.
  - **Failing attempts defined:** capacity and deferrals excluded from `cutNotCompleting`.
  - **Event on the VolumeSnapshot:** the old target, the cluster-scoped content in a non-default namespace, would have been rejected.
  - **M0 cross-host shadow visibility**, with a fallback.
  - **Manifest `packId` section** for GC and takeover.
  - **Observed stream rate**, plus `AssumedStreamMBps`.
  - **Lows:**
    - leaf-lock rule;
    - `gc-dirty`, manifest temps and pool enumeration;
    - restore size and `fs_type` with the CSI rules;
    - atomic journal writes and deletion of vanished mounts;
    - `getCut` in the key rule;
    - wording;
    - records scale;
    - constant names;
    - restore serialisation cost.

- **Stop** (7 Dec 2026): Oliver stopped the loop after round 18 and cancelled round 19; see "Review status at stop".

## Implementation instructions for Claude Code

This plan is handed to Claude Code in stages: review the plan to a stable state first, then stop before writing any code.

1. Create and switch to a new branch, `feature/snapshots-v1`, from the current default branch.
2. Commit this plan to the repo as `docs/plans/snapshots-v1.md`.
3. Get an independent review of the plan from a fresh subagent that has not seen it being written. Give it the plan and the repository, and ask it to return every issue with a severity: Critical, High, Medium or Low, plus the reason and a suggested fix.
4. Fix every Critical, High and Medium issue in the plan. Fix a Low issue only if it is quick and clearly worthwhile; otherwise list it under "Known low-severity items".
5. Rerun the review with a new fresh subagent on the updated plan. Repeat steps 3 to 5 until a review returns no Medium-or-higher issues.
6. Don't chase Low issues round after round; stop once no Medium-or-higher issues remain, even if Lows are left.
7. Commit the final plan with a short changelog of review rounds and what changed.
8. Stop and wait for Oliver's go-ahead. Do not start implementation.

Constraints to keep throughout: SHA-256 for hashing; no NuGet packages or third-party code beyond the .NET BCL and HyperVolume's existing dependencies; C# on .NET 11; live volume I/O never goes through the chunk store.

## Accepted risks and known possible issues

**Why the review loop stopped.** Oliver stopped the review loop on 7 Dec 2026, after round 18, and cancelled round 19 before it reported. That departs from step 5 of the instructions above.
- Every round still found something. The count of Medium-or-higher findings had settled at 3–8 per round, with no High after round 16.
- Most late findings were finer races and inconsistencies, and many came from fixes to earlier findings. **Settling one issue may open another**, so further rounds weren't expected to reach zero.
- The largest remaining risks can only be settled on a real cluster, and M0 gates each one with a decision point back to Oliver: VSS on a CSV, freeze length, shadow survival across coordinator moves, copy-on-write cost, and cross-host shadow visibility.

**Last review round's catches (round 18).** All 15 were addressed in revision 20, but **no independent review has checked those fixes**. Treat each as a known possible issue to re-check during implementation and its code review:

| # | Sev | Catch | What revision 20 did |
| --- | --- | --- | --- |
| 1 | Medium | Changeable VSS conditions (foreign shadows, no diff-area maximum, VSS service restarting) were classed as permanent failures | Park with `foreignShadowsPresent`/`diffAreaNotConfigured`, re-checked on re-arm; `vssProviderUnavailable` is retryable |
| 2 | Medium | The bounded-loop park (`cutNotCompleting`) contradicted the capacity and cut-rate rules | "Failing attempt" defined; deferrals and `snapshotCapacityBusy` excluded |
| 3 | Medium | The `crashConsistent` event on a cluster-scoped content in a non-default namespace would be rejected by the API server | Event posted on the namespaced VolumeSnapshot |
| 4 | Medium | The shadow count and orphan sweep assumed cross-host VSS visibility that M0 didn't test | M0 item added, with a fallback (another host's recorded sets count as present) |
| 5 | Medium | GC mark and takeover read every full manifest (GBs per source) | Manifest gains a sorted `packId` section with its own checksum, read alone |
| 6 | Medium | The pre-cut hold-time estimate used a fixed M0 rate | Host's observed rate from recent streams; `AssumedStreamMBps` default |
| 7 | Low | Lock order incomplete (`cutrate.lock`), and bookkeeping took `<snap>.lock` after CSV-wide resources | `<snap>.lock` (with `cutrate.lock`) declared a leaf lock; all waits bounded |
| 8 | Low | `gc-dirty` missing from the layout; manifest temp files never cleaned; pool enumeration under `_snapshots` unclear | Added to the layout, to GC clean-up, and an enumeration rule |
| 9 | Low | Restore size defaults and an empty `fs_type` conflicted with `CreateVolumeRules.ChooseSize` | Restore bypasses the defaults; an empty `fs_type` takes the snapshot's |
| 10 | Low | Freeze-journal writes not atomic; entries for vanished mounts never deleted | Temp + rename + folder fsync; delete when owner and mount are gone |
| 11 | Low | `getCut` outside the cached-key rule | Included |
| 12 | Low | Wording: `EBUSY` backoff, a skipped first `syncfs`, untrusted-store timer | Reworded; a skipped `syncfs` reported as a failing attempt |
| 13 | Low | Record-folder scans may not fit handler budgets at 100,000 records | Base found via `sources\<hash>\manifests\`; scale test added |
| 14 | Low | Wrong line reference for the 512/4096 sector constants | Cited by constant name |
| 15 | Low | Restore serialisation (one per host) not in the documented costs | Added to the costs and the capacity model |

**Classes of issue to expect** (the pattern of rounds 13–18), for M0 and each milestone's code review to watch:
- cross-host races on files under `_snapshots`, especially around liveness probes during CSV redirected I/O;
- timers and parking rules contradicting each other;
- error codes classified as final or retryable inconsistently;
- budgets: handler time against `--agent-timeout`, and memory and space at TiB scale;
- assumptions about upstream sidecar and Velero behaviour that M0 hasn't yet confirmed.
