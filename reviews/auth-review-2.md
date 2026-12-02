# Per-pool authorisation: independent review 2

Branch `auth-review-fixes`, scope `git diff ad53d64 HEAD -- src tests` plus the integration points listed in the brief.
I didn't read anything under `reviews/` and didn't rely on commit messages or "fixed" comments.

## Summary and risk assessment

The core authorisation decision holds up. I found **no authorisation bypass and no cross-pool acceptance**:

- Every request except `ping` goes through `RequestAuthoriser`. The only no-key path is `PingRequest`, and a request type that didn't implement `IAuthenticatedRequest` would get `missingKey` (fails closed).
- The pool comes only from the socket VM ID and the inventory.
- Only that pool's `_pool.json` is loaded.
- The comparison is `FixedTimeEquals` on UTF-8 bytes.
- Handlers re-resolve the pool and refuse when `AuthorisedPool` differs (`CallerPools.Resolve`, `HandshakeHandler.Handle`).
- `CallerContext.IsAuthorisedFor` fails closed.
- Keys are redacted in `ToString` and in Serilog destructuring, and the log calls I traced never include key material.
- Create and rotate go through a flushed temp file and a rename under `_pool.lock`. On Windows the no-overwrite move gives a second guard against replacing an existing key.

The real risks are around the edges:

1. **Availability (High).** Any unprivileged pod on any node VM, in any pool, can hold all 128 agent connections forever with keyless `ping`s or blank lines. That denies service to every cluster on the Hyper-V host, which is a cross-pool effect from the exact attacker the auth work targets.
2. **Hung-storage behaviour (Medium).** The "async, single-flight, not tied to cancellation" key load actually runs synchronously inside `Lazy.Value`. Every concurrent caller blocks a thread and ignores its token.
3. **Operational lockout via misleading CLI errors (Medium).** A transient write failure or a Windows access-denied during `rotate-key` is reported as "the key file is unreadable … fix or remove it by hand". Removing the file makes the agent silently mint a new key (Low finding R2-005), which locks out the whole pool.
4. **ACL check is advisory (Medium, host-side attacker).** A key file that is too open or owned by a non-admin is logged but still trusted. The pool folder's own ACL is never checked, and an ACL-only change is never re-checked.

**Counts:** Critical 0, High 1, Medium 3, Low 5, Info 2.

Build: 0 warnings. Tests: Agent 28 failures, which are exactly the 22 baseline failures plus the 6 `PoolKeyAclWindowsTests` (Windows-only). Protocol and Transport tests all pass.

Probes are in `/tmp/claude-1000/-home-oliver-dickins-source-repos/fa0d8f22-8dfa-4281-a5fe-e0502efa113f/scratchpad/probe-r2/`. `Program.cs` currently holds probe P3; P1 and P2 were earlier versions of the same file, and their output is quoted below.

---

## High

### R2-001: Keyless pods can hold every agent connection indefinitely (cross-pool DoS)

**Where**

- `src/HyperVolume.Agent/Sockets/HyperVSocketListener.cs:17` sets `MaxConcurrentConnections = 128`, global with no per-VM cap. Lines 78–83 refuse and log a Warning for every refused connection, unthrottled.
- `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:90–102` creates a fresh 30 s idle window for every line. Lines 118–119 treat a blank line as `continue`, which resets the idle timer without dispatching.
- `src/HyperVolume.Agent/Handlers/RequestDispatcher.cs:263–266`: `ping` needs no key and isn't counted or limited anywhere.

**Problem**

The idle timeout is the only lifetime bound for an unauthenticated connection, and a `ping` or even a bare `\n` resets it. The connection cap is global. The per-connection limits (`MaxRateLimitedResponses`, `MaxProtocolErrors`) don't apply to pings or blank lines.

**Scenario**

1. A pod with no key in cluster A (any node VM on the host, `AF_VSOCK` reachable) opens 128 connections to CID 2:54810.
2. It writes `{"type":"ping"}\n` or `\n` on each one every 20 s.
3. Every CSI request from clusters A, B, C… on that Hyper-V host is now refused at accept time.
4. Each refusal writes an unthrottled Warning ("Refused connection: 128 connections already open"), which floods the log and rotates the auth audit trail out of it. That is the problem `ProtocolErrorLog` was added to prevent.

Probe P3 (`ConnectionSession` with a 300 ms idle timeout):

```
P3: ping every 200 ms, idle timeout 300 ms: session lasted 3041 ms (15 lines, 1185 bytes written back)
P3: blank line every 200 ms, idle timeout 300 ms: session lasted 3005 ms (15 lines, 0 bytes written back)
```

**Recommended fix**

- Add a per-VM connection cap (for example 8–16) in the listener, keyed on `remote.VmId`, so one VM can't take every slot.
- Give connections that haven't completed an authenticated request a hard lifetime. For example, close after N pings or after T seconds with no authorised request, whichever comes first. Don't let blank lines reset the idle timer.
- Throttle the "Refused connection" Warning per VM, the same way as `ProtocolErrorLog`.

**Test that fails before the fix**

Listener-level test with a fake accept source:

1. VM A opens 128 sessions that each send `ping` every half idle-timeout.
2. VM B then connects and sends a keyed handshake. Expect a `handshake` reply.
3. Also check that a session sending only blank lines closes after one idle timeout.

Today the first check fails because B's connection is refused, and the second fails because the session stays open (probe P3).

---

## Medium

### R2-002: The key-file load is synchronous; single-flight callers block threads and ignore cancellation

**Where**

`src/HyperVolume.Agent/Auth/PoolKeyStore.cs`:

- `GetAsync` at lines 34–52: `new FileInfo(path).Exists` at line 38 is a synchronous stat.
- Line 50: `Lazy<Task<…>>` with the default `ExecutionAndPublication` mode.
- Line 51: `load.Value.WaitAsync(ct)`.
- `LoadAsync` at line 55 calls `Reader`, which is `PoolKeyFiles.ReadAsync`.
- Its first `ReadOnce` is synchronous: `PoolKeyFiles.cs:114–119` opens a `FileStream`.

**Problem**

On the normal path (file not busy) `ReadAsync` never awaits, so `LoadAsync` runs to completion inside `Lazy.Value` on the calling thread. While it runs:

- Every other caller for the same pool blocks inside `load.Value`, which takes the `Lazy` lock, before `WaitAsync(cancellationToken)` is ever reached.
- A cancelled request token doesn't release them.
- Nothing bounds how long a hung open can take.

The class comment and CLAUDE.md ("async … never a blocked thread … not tied to any one request's cancellation") describe behaviour the code doesn't have. The missing-file branch (line 41 → `Ensure` → `PoolKeyFiles.Create`) also sleeps with `Thread.Sleep` back-off inside `TryLock` and `Read` on the request path.

**Scenario**

1. A CSV hangs on redirected I/O or during failover, so a `FileStream` open on `_pool.json` blocks for minutes.
2. Until the root monitor flips the root to unavailable (up to one poll interval plus the 10 s probe timeout), every request from that pool's VMs ties up a thread-pool thread.
3. Requests already blocked stay blocked until the I/O returns, and shutdown cancellation doesn't free them either.

Probe P1 used a `Reader` that blocks synchronously, which is what a hung `FileStream` open does:

```
P1: caller with an already-cancelled token returned within 1.5s: False (t1 completed: False)
P1: after release, second caller result: returned completed/cancelled task, waited 1521 ms
```

**Recommended fix**

- Start the shared load off the caller's thread: `new Lazy<Task<…>>(() => Task.Run(() => LoadAsync(...)))`, or use a `TaskCompletionSource` registered in the dictionary before the work starts.
- Bound the shared load with a timeout (for example 10 s, like the root probe). On timeout return `PoolKeyBusy` and let the stuck load finish or fail on its own.
- Move the `FileInfo` stat into the background task as well, or accept it as the same hung-I/O exposure that `PoolFolders.Ensure` already has.
- Don't call the blocking `Ensure`/`Create` path from `GetAsync`.

**Test that fails before the fix**

`PoolKeyStore` with a `Reader` that blocks synchronously on a `ManualResetEventSlim`. Assert that:

- `GetAsync` returns a not-completed `Task` within 100 ms;
- a second `GetAsync` with a cancelled token completes with `OperationCanceledException` within 100 ms.

Both fail today (probe P1). The existing `ConcurrentRequests_ShareOneKeyFileLoad` uses an `async` gate (`await gate.Task`), so it can't see this.

### R2-003: `rotate-key` reports write and replace failures as "key file unreadable … remove it by hand"

**Where**

`src/HyperVolume.Agent/Auth/PoolKeyFiles.cs`:

- Lines 257–274: the replace retry loop retries only `IOException`.
- Lines 280–287: `UnauthorizedAccessException` and any other `IOException` (temp write failure, disk full, network blip) become `PoolKeyUnreadable("cannot update …")`.

`src/HyperVolume.Agent/Auth/AuthCommand.cs:220–222` prints that as "the key file is unreadable (…). Nothing changed; fix or remove it by hand."

**Problem**

1. On Windows, `MoveFileEx(MOVEFILE_REPLACE_EXISTING)` onto a file that another process (antivirus, backup, an admin's editor) has open without `FILE_SHARE_DELETE` commonly fails with `ERROR_ACCESS_DENIED`. .NET maps that to `UnauthorizedAccessException`, so the "another host has it open: retry" loop never retries it. **Verify on a real host** which error code a CSV returns here.
2. Whatever the cause, a failed *write* is labelled as an unreadable *key file*. The key file is in fact fine, and the CLI tells the admin to remove it. If they do, the agent creates a brand-new key on the next request (see R2-005), and every node in the pool gets `invalidKey` until the Secret is updated.

**Scenario**

An admin runs `auth rotate-key --pool prod --confirm` while a backup agent holds `_pool.json` open. The CLI prints "the key file is unreadable … fix or remove it by hand", the admin deletes `_pool.json`, and the whole `prod` cluster is locked out.

Probe P2 used an unwritable pool folder on Linux:

```
P2: rotate with an unwritable folder -> PoolKeyUnreadable { Reason = cannot update '…/_pool.json': Access to the path '…/_pool.json.<guid>.tmp' is denied. }
P2: key file still readable: PoolKeyFound
```

**Recommended fix**

- Add a distinct `PoolKeyWriteFailed(reason)` result (or reuse `PoolKeyBusy` for sharing and access-denied errors on the replace step), and treat `UnauthorizedAccessException` from `File.Move` as retryable busy.
- In the CLI, print "the key was not changed; the current key file is intact" and never "remove it" for write failures.
- Keep `PoolKeyUnreadable` strictly for parse and read failures of the existing file.

**Test that fails before the fix**

Make the pool folder unwritable (Linux `chmod 555`; Windows deny `AddFile`) and run `AuthCommand.Run(["rotate-key","--confirm"])`. Assert:

- exit code 1;
- stderr doesn't contain "unreadable" or "remove it";
- `PoolKeyFiles.Read` still returns the old key.

Today stderr says "unreadable … fix or remove it by hand".

Note on the existing test: `Rotate_WhileAnotherHandleHoldsTheFileExclusively_IsBusy` gets `Busy` from the **read under the lock** (`PoolKeyFiles.cs:240–243`), not from the replace loop. The replace retry path has no test.

### R2-004: The key-file ACL check is advisory, misses the folder ACL, and never re-checks after an ACL-only change

**Where**

- `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:125–138`: `CheckAcl` only logs, and the key is used either way.
- `PoolKeyStore.cs:75–82`: the ACL is checked only when the content or stat changed.
- `src/HyperVolume.Agent/Pools/PoolFolders.cs:63–71`: an existing (hand-made) pool folder is used as is. Its ACL is never checked or restricted, and a key is created in it that inherits whatever it grants.
- `src/HyperVolume.Agent/Auth/PoolKeyAcl.cs:188–216` checks the file only.

**Problem**

- A key file whose owner is a non-admin, or that grants write or `WRITE_DAC` to others (a planted or tampered key), produces an Error log line, but requests carrying that key are **accepted**.
- A principal with `ADD_FILE` plus `DELETE_CHILD` on the pool folder can delete and replace `_pool.json` without any right on the file itself. The replacement is owner-flagged but still trusted.
- An ACL changed after the first load (for example someone adds `Users:Read` with inheritance to the pool folder) doesn't change `LastWriteTime` or the content. The 30 s refresh therefore takes the `unchanged` branch, and the agent never reports it. Only `auth list` would show it.

**Scenario**

1. A pool folder was created by hand under a CSV root whose ACL grants Authenticated Users modify. **Verify on a real host** what default ACL `C:\ClusterStorage\VolumeN` subfolders get.
2. A non-admin on any cluster node deletes `_pool.json` and writes one with a key they know.
3. The agent logs one Error and then authorises that user's requests for the pool from any of its VMs.

The attacker needs host or CSV access, so this sits outside the main pod threat model. It does break "pool is the trust boundary" without failing closed.

**Recommended fix**

- Treat an owner other than SYSTEM/Administrators, or any write, append, delete, `WRITE_DAC`, `WRITE_OWNER` or generic-write grant to another principal, as `poolKeyUnavailable`. That is, fail closed. Keep read-only exposure as Error-and-continue if availability matters more there.
- Check the pool folder's ACL for `AddFile`/`DeleteSubdirectoriesAndFiles`/`WriteData` grants to others when a key is first loaded, and on every periodic refresh. The check is cheap, so it can run every 30 s, or every N minutes.
- Re-run `CheckAcl` on every periodic refresh, not only when the file changed.

**Test that fails before the fix**

1. With `FakeAclVerifier.Result = new PoolKeyAclTooOpen(["S-1-5-21-…-1001 (owner)"])`, send a request with the right key. Expect `poolKeyUnavailable`; today the request is accepted.
2. Second test: load once with a restricted result, switch the fake to `TooOpen` without touching the file, `Clock.Advance(RefreshInterval)`, send a request, and expect one new Error. Today nothing is logged.

---

## Low

### R2-005: A missing `_pool.json` in an in-use pool silently gets a new key

**Where**

- `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:38–41`: missing file → `Ensure` → new key.
- `src/HyperVolume.Agent/Pools/PoolFolders.cs:66–69`.
- The only log line is Information "Created the key file …" (`PoolKeyStore.cs:107`).

**Problem**

The agent can't tell "folder never had a key" apart from "the key was deleted or lost". Losing the file (a mistaken deletion, a restore that skipped `_`-files, or R2-003's advice) immediately replaces the pool's credential. Every CSI pod of that cluster gets `invalidKey`, and nothing above Information says why.

**Scenario**

After R2-003 the admin deletes the "unreadable" file. The next request creates a new key, and the whole cluster's storage operations fail.

**Fix**

If the folder already contains volumes, leases or other HyperVolume files, don't auto-create. Return `poolKeyUnavailable` and log an Error telling the admin to run `auth init`, which then prints the new key. At minimum, log creation in an existing non-empty folder at Warning, naming the Secret to update.

**Test that fails before the fix**

Create a key and one `.vhdx` in the pool, delete `_pool.json`, and send a request. Expect `poolKeyUnavailable` (or a Warning/Error) and no new `_pool.json`.

### R2-006: Keyless requests cost synchronous CSV metadata I/O before any throttling

**Where**

`src/HyperVolume.Agent/Auth/RequestAuthoriser.cs`:

- Line 61 (`poolFolders.Ensure`) runs `Directory.Exists` and `File.Exists` on every request.
- Line 72 (`keys.GetAsync`) stats `_pool.json`.
- Line 78 does the `missingKey` check only after both.
- `AuthFailureTracker` changes only the reply, not the work.

**Problem**

A keyless or rate-limited caller still drives three metadata operations against the CSV per request. With up to 128 connections that is several thousand operations per second. On a CSV, metadata operations from non-coordinator nodes are redirected to the coordinator (**verify on a real host**), so one pod's loop loads the shared storage for every host.

**Fix**

- After the in-memory root check, answer `missingKey` immediately (it needs no key file).
- For a VM that is currently rate-limited, compare against the cached key without re-statting, and accept up to `RefreshInterval` of staleness.

**Test**

Count `Reader` invocations and stats through a test seam. 1000 keyless requests should cause no key-file reads; today every request stats.

### R2-007: Leftover `_pool.json.<guid>.tmp` files keep key material forever

**Where**

`src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:377` (temp name), lines 205–207 and 288–291 (`DeleteQuietly`, which swallows failures), and no sweep anywhere.

**Problem**

A crash between `WriteNew` and `File.Move`, or a failed `DeleteQuietly` (antivirus holding the temp), leaves a file holding:

- the then-current key, as `previousAuthKey`;
- an uncommitted key.

Nothing ever removes it. Long after rotation, expired keys stay on disk, which is exactly why CLAUDE.md rejects keeping a `.bak`.

**Fix**

While holding `_pool.lock` in `Create` and `Rotate`, delete `_pool.json.*.tmp` files older than a minute.

**Test**

Plant `_pool.json.<guid>.tmp` with an old mtime, run `Rotate`, and assert it is gone. Today it remains.

### R2-008: A co-tenant's failures turn a stale-key CSI pod's `invalidKey` into `rateLimited`

**Where**

`src/HyperVolume.Agent/Auth/RequestAuthoriser.cs:98–104` and `AuthFailureTracker.cs:75–79`. The limit is per VM, and while limited every failing reply is `rateLimited`. `ConnectionSession.cs:125–130` closes after 3.

**Problem**

After a rotation's grace ends, the CSI pods of a node whose Secret wasn't updated should get `invalidKey` and raise a clear Kubernetes event. If any other process on that node has caused more than 5 failures in the last minute, they get `rateLimited` instead, which the CSI retries with back-off, and they are disconnected after 3. The misconfiguration stays hidden for as long as the noise continues.

**Fix**

Keep `rateLimited` for `missingKey` failures only and always return `invalidKey` for a wrong key. Or include the underlying reason (`rateLimited` with `cause: invalidKey`). Either way only the log stays throttled.

**Test**

Six keyless requests from VM X, then a request with an expired previous key from VM X. Expect `invalidKey`; today it is `rateLimited`.

### R2-009: The CLI suggests putting the key on a command line, and `show-key` isn't audited

**Where**

`src/HyperVolume.Agent/Auth/AuthCommand.cs:371` (`--from-literal=authKey=<key>`) and `RunShowKey` at lines 161–184, which writes no log entry.

**Problem**

The suggested command puts the key into shell or PSReadLine history and the process list on the admin's workstation. Disclosing a key via `show-key` leaves no trace in the agent log, while rotation does.

**Fix**

- Suggest `--from-file=authKey=<file>` or `kubectl create secret … --from-env-file`, or print the key only.
- Log `show-key` at Information (pool and host, never the key).

**Test**

Assert that the `show-key` output doesn't contain `--from-literal=authKey=`, and that the log has one entry naming the pool.

---

## Info

### R2-010: `ProtocolErrorLog.Prune` never removes VMs with `Suppressed > 0`

`src/HyperVolume.Agent/Handlers/ProtocolErrorLog.cs:52`. An entry that suppressed anything is kept until that VM logs again. The table is bounded by the number of VMs on the host, so there is no real growth. Prune quiet entries by `LastLogged` alone (the next log line would just lose the count).

### R2-011: Notes that are not bugs

- `KeyComparer` reveals the key length (early `false` in `FixedTimeEquals`). All issued keys are 36 characters, so this is harmless.
- The JSON options use `JsonSerializerDefaults.Web`: property names are case-insensitive (`AUTHKEY` works) and duplicate `authKey` properties resolve last-wins. This isn't a bypass, because the sender controls both copies.
- `WindowsPoolKeyAclVerifier.NameOf` calls `SecurityIdentifier.Translate`, which can block on a domain controller lookup. It runs on the request path inside the single-flight load (made worse by R2-002).

---

## Test gaps and test-quality issues

- **`ConcurrentRequests_ShareOneKeyFileLoad`** (`AuthTests.cs:166`) uses an async gate reader. It proves one read is shared, but not that callers don't block or that cancellation works (R2-002).
- **Vacuous reserved-file tests.**
  - `KeyFile_IsIgnored_ByListingAndQuotaUsage` (`AuthTests.cs:219`) and `LeftoverTempAndLockFiles_AreNeitherVolumesNorKeys` (`:279`) pass without `IsReservedFile`. Listing and capacity enumerate `*.vhdx` only.
  - `VolumeReconcilerTests.PoolKeyFile_IsIgnored_ByScanUsageAndOrphanHandling` also passes without it: `VolumeFiles.Parse("_pool.json")` is `Other` and is ignored anyway.
  - None of them would catch a regression in `IsReservedFile`. To be meaningful, a test needs a reserved name that `Parse` would otherwise accept, or must assert that the filter is applied.
- **`UnreadableKeyFile_…` asserts `Assert.False(_f.Tracker.IsRateLimited(vm))`** (`AuthTests.cs:122`). After only 3 requests that can never be true. To test that `poolKeyUnavailable` isn't counted, send 6 or more.
- **`Rotate_WhileAnotherHandleHoldsTheFileExclusively_IsBusy`** (`:293`) exercises the read under the lock, not the replace retry loop. There's no test for the `File.Move` failure path or its error mapping (R2-003).
- **`ExistingKeyFile_HasItsAclCheckedOnFirstLoad_AndAgainWhenItChanges`** (`:135`). Its comment says "or whose ACL changed later", but it only covers a content change via rotation. An ACL-only change isn't tested, and isn't detected (R2-004).
- **`KeyChangedByAnotherHost_IsPickedUpWithoutRestart`** (`:480`) rewrites the file in place with `File.WriteAllText`, not through the temp-plus-rename path a real rotation uses. Add a variant using `PoolKeyFiles.Rotate` and a second `PoolKeyStore`.
- **No tests** for connection exhaustion, per-VM fairness, or the lifetime of keyless connections (R2-001).
- **No test** that a too-open or foreign-owned key file is refused, or that the folder ACL is checked (R2-004).
- **No test** for the cost of keyless or rate-limited requests (R2-006), or for stale temp file cleanup (R2-007).

## Verify on a real host (Windows, Hyper-V, CSV)

1. Whether `_pool.lock` with `FileShare.None` really excludes across CSV nodes, including in redirected I/O mode and during coordinator failover.
2. Whether `File.Move(temp, _pool.json, overwrite: true)` is atomic on a CSV, and which Win32 error it returns while another node or process has `_pool.json` open without `FILE_SHARE_DELETE` (R2-003).
3. Whether `File.Move(..., overwrite: false)` fails when the destination exists on a CSV (the second guard against replacing a key).
4. How quickly a rotation on node A appears in node B's `LastWriteTimeUtc` and length (metadata caching); the 30 s refresh bounds it either way.
5. What ACL hand-made pool folders and new `_pool.json` files actually get under `C:\ClusterStorage\VolumeN\<root>`: inherited ACEs, `CREATOR OWNER`, and the owner of files the service creates (R2-004).
6. How much CSV coordinator load a keyless request loop generates from a non-coordinator node (R2-006).
7. Whether `SecurityIdentifier.Translate` can block for long when the domain controller is unreachable (R2-011).
8. How the listener behaves when 128 connections are held: the accept backlog, and whether guests see a refusal or a hang (R2-001).
