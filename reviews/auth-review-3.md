# Auth review 3: per-pool authorisation and connection handling

Branch `auth-review-fixes` @ `4996e79`. This is an independent review: I did not read the earlier reviews. Scope: `Auth/`, `Sockets/`, `Handlers/` (dispatcher, caller context, handshake, protocol-error throttling, pool/volume handler use of the authorised context), `Pools/PoolFolders.cs`, `Hosting/` (logging, redaction), `Program.cs`, settings validation, reserved files, the protocol auth types and codec, and the tests for all of these.

## Summary and risk assessment

The core check is sound. Every request except `ping` goes through `RequestAuthoriser`. The pool comes only from the socket's VM ID. Keys are compared with `FixedTimeEquals`. Handlers re-check the authorised pool (`CallerContext.IsAuthorisedFor` in `CallerPools.Resolve` and `HandshakeHandler.Handle`), so a key from one pool can't be used in another. I found no fail-open path in the dispatcher or the authoriser. Exceptions in the shared key load fail closed (`internalError`, not authorised). Keys are redacted in `ToString` and in Serilog destructuring, and no log call I read takes a key. Create and rotate write to a temp file and then move it into place under `_pool.lock`, and they handle crashes correctly.

The remaining problems sit where features meet:

- **Connection admission vs. "a keyless pod must never lock out its node's CSI pods" (High).** The per-VM connection cap is shared by every process on the VM. One keyless pod that holds 16 idle connections (each lives 30 s, then it reconnects) denies the node's own CSI pods. Eight such VMs fill the 128-connection host cap and deny every pool on the host.
- **ACL fail-closed vs. rotation/grace (Medium).** The agent's remediation advice for an unsafe or too-open key file is "restrict the ACL, then rotate". Following it makes a planted or exposed key valid: first at once, then for the 60-minute default grace period as `previousAuthKey`.
- **ACL check vs. async load/cache (Medium, verify on a real host).** The key is read through one open, and the ACL is checked through separate path-based opens afterwards. Someone with create/delete rights on the pool folder can swap files in between. The agent only logs that folder condition as an Error and keeps serving the pool. The planted key is then trusted and cached.
- Smaller issues: the rate-limited fast path rejects a correct post-rotation key; a pre-existing listener race leaks completed connection tasks; the folder stat runs synchronously on the request thread before the key check; and some tests are weak.

Overall risk: **moderate**. Nothing lets a keyless caller act in a pool. The High finding is an availability bug that any pod on a node can trigger. The two Medium findings need a host-local, non-admin principal with misconfigured rights, combined with a foothold in a node VM.

All four main findings were reproduced with throwaway xUnit probes. They were built against the real agent assembly, reused the repo's `AuthTestFixture`/`TestSupport`, and ran in the scratchpad (deleted afterwards). All four probes passed, which confirms the behaviour described. The full test suite on Linux shows only the expected failures (the baseline 22, `PoolKeyAclWindowsTests.*`, and `LeaseStoreTests.ConcurrentAcquirers_ExactlyOneWins`).

| Severity | Count |
|---|---|
| Critical | 0 |
| High | 1 |
| Medium | 2 |
| Low | 3 |
| Info | 2 |

## Findings

### High

#### R3-001: A keyless pod can take every connection slot of its own VM (and with 8 VMs, the host)
- **Where:** `src/HyperVolume.Agent/Sockets/ConnectionAdmission.cs:36-49` (one counter per VM ID, shared by authenticated and unauthenticated connections); `src/HyperVolume.Agent/Sockets/HyperVSocketListener.cs:91` (admission happens before anything is read); `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:25` (an unauthenticated connection lives 30 s); `src/HyperVolume.Agent/Configuration/SettingsValidator.cs:35` (per-VM limit can be as high as 128).
- **Problem:** The per-VM limit (default 16) counts every connection with that VM ID. The VM ID is shared by every process on the node VM, which is the stated premise of the design. A connection that never authenticates keeps its slot for `UnauthenticatedLifetime` (30 s) without sending anything. When the slot is released, the attacker reconnects. This contradicts the rule that `AuthFailureTracker` is built around: "a keyless pod must never be able to lock its node's CSI pods out". The host-wide limit is also reachable: 128 / 16 = 8 VMs. That defeats R2-001's stated goal ("deny service to other VMs and pools on the host") as soon as an attacker has pods on 8 node VMs on one host (for example a DaemonSet), or on fewer VMs if an admin raises `MaxConnectionsPerVm`.
- **Scenario:** An unprivileged pod on `node-1` loops: open 16 `AF_VSOCK` connections to port 54810, send nothing, reopen each one as soon as it is closed. The CSI node pod on `node-1` gets refused connections (`ConnectionRefused`) for almost every attempt, because the attacker's reconnects are already queued in the accept backlog when a slot frees. NodeStage/attach/detach on that node fail, and pods using HyperVolume volumes stay in ContainerCreating or can't drain. With 8 such nodes on a host, every VM in every pool on that host is refused.
- **Reproduced:** probe `P1`. 16 `ConnectionSession.RunAsync` instances on hanging streams for VM X are all still open after 200 ms. `TryAdmit(X)` for the CSI then returns `ConnectionRefused`. After 7 more VMs × 16 connections, `TryAdmit` for any new VM is refused.
- **Fix:** Admit by evicting, not by refusing. When a per-VM or host-wide limit is hit, close that VM's oldest **unauthenticated** connection (or the oldest unauthenticated connection on the host) and admit the new one. A connection that has passed authorisation is never evicted by an unauthenticated one. Implementation: `ConnectionAdmission` keeps a per-connection handle (a CTS that `ConnectionSession` links), and the session reports "authorised" back. Alternatively, cap unauthenticated connections per VM separately and low (for example 4), and don't count authorised connections against it. Eviction is still needed, because 4 idle sockets would block the CSI the same way. Also cap the per-VM setting well below 128 so one VM can never fill the host.
- **Test that fails today:** Fill VM X with 16 unauthenticated sessions. Open a 17th connection for X that sends a handshake with the right key. Assert that it gets a `handshake` response and that one unauthenticated session was closed. Variant: 8 VMs × 16 idle connections, then a 9th VM with the right key gets served.

### Medium

#### R3-002: The agent's own remediation ("restrict, then rotate") makes a planted or exposed key valid, and rotation keeps it valid for the grace period
- **Where:** `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:270` and `:280` (log text: "Restrict ... then rotate the key ('...auth rotate-key')"); `src/HyperVolume.Agent/Auth/AuthCommand.cs:313`, `:318` (the same advice in the CLI); `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:255-266` (`Rotate` puts `current.AuthKey` into `previousAuthKey` without regard to the file's trust); `AuthCommand.DefaultGraceMinutes = 60`.
- **Problem:** `PoolKeyUntrusted` exists because "someone could have planted a key they know". The agent refuses that key only while the ACL stays unsafe. Once the admin restricts the ACL as advised, the next refresh (no more than 30 s later) trusts whatever key is in the file, including a planted one. The advised `auth rotate-key --confirm` then keeps that key as `previousAuthKey` until now + 60 min. The same applies to `PoolKeyAclTooOpen`: a key that other principals could read stays valid for the full grace period after the rotation meant to retire it. Nothing in the CLI or the log tells the admin to use `--grace-minutes 0`. `rotate-key` also doesn't check the ACL of the file it is rotating.
- **Scenario:** A host-local non-admin who was given write access to `_pool.json` writes a key they know. The agent logs `PoolKeyAclUnsafe` and refuses the pool (correctly). The admin restricts the ACL and runs `auth rotate-key --confirm`. From the refresh after the ACL fix until 60 minutes after the rotation, a pod on any node of that cluster that knows the planted key can create, attach, resize or delete volumes in the pool.
- **Reproduced:** probe `P2`. The planted key with an unsafe ACL gets `poolKeyUnavailable`. After the fake ACL becomes restricted (+30 s), the same key gets a `capacity` response. After `PoolKeyFiles.Rotate(..., 60 min)` (+30 s), it still gets a `capacity` response.
- **Fix:**
  - Change the advice (log and CLI) to "rotate with `--grace-minutes 0` (`--force` if a previous key is in grace), then put the new key into the Secret". Rotation writes a fresh file that inherits the folder ACL, so it also clears an unsafe explicit ACE on the old file.
  - In `rotate-key`, run `context.Acl.Verify` on the current file. If it is `Unsafe`, `Unknown` or `TooOpen`, refuse any non-zero grace unless the admin explicitly overrides, or force grace to 0 and say so.
  - Optionally have `Rotate` take a `distrustCurrent` flag that drops the current key completely instead of keeping it as previous.
- **Test that fails today:** Set the file ACL result to `PoolKeyAclUnsafe` and run `AuthCommand.Run(["rotate-key","--confirm"], ctx)`. Assert that it refuses (exit 2) or writes a file with no `previousAuthKey`, and that the old key then gets `invalidKey`.

#### R3-003: The key is read through one open, then the ACL is checked through separate path opens, so a swap in between gets a planted key trusted and cached (verify on a real host)
- **Where:** `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:118-132` (stat, then read via `Reader`), `:142` (`Vet` afterwards), `:250` and `:266` (`VerifyFolder(folder)` and then `Verify(path)`, each opening the path again); `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:131` (the read allows `FileShare.Delete`, so the file can be renamed while it is open); `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:250-256` (a folder that others can create/delete files in is only an Error, never a refusal).
- **Problem:** The fail-closed design assumes that "anyone who can replace `_pool.json` would own the replacement, so `Verify` catches it". That holds only if the file `Verify` inspects is the file that was read. Here they are different opens of a path. A principal with `CreateFiles` + `DeleteChild` on the pool folder (logged as `FOLDER ACL TOO OPEN`, while requests are still served) can do the following:
  1. Rename the admin-owned `_pool.json` aside.
  2. Drop in their own file (same length, last-write time set to the original's, which an owner may do).
  3. Wait for the agent's open. On Windows an oplock on their own file signals it exactly.
  4. Rename the original back.

  `Vet` runs `VerifyFolder` first (more time for the attacker), then `Verify` sees the restored admin-owned file → `Restricted`. The planted key is cached with the planted file's (last-write, length). The restored file has the same values, so the cache keeps serving the planted key for the full `RefreshInterval`. The attacker repeats this every 30 s.
- **Scenario:** A misconfigured pool folder (for example a hand-made folder under a CSV root whose inherited ACL gives `Users` create/delete) plus a pod in that cluster. The pod gets every request in the pool authorised with the attacker's key. The admin sees only a folder-ACL Error and a healthy key-file verdict.
- **Reproduced (logic):** probe `P3`. A fake verifier swaps the original back inside `VerifyFolder` and reports `Unsafe` for any file containing the planted key. `AuthoriseAsync(planted)` returns `Authorised`, and keeps doing so after the restore and 29 s later. Real oplock and rename timing on NTFS/CSV is not tested here.
- **Fix:**
  - Check the ACL on the **same handle** that is read. In `ReadOnce`, call `stream.GetAccessControl()` (`FileSystemAclExtensions.GetAccessControl(FileStream)`) and return the owner and DACL with the content. Then classify that security descriptor, not the path.
  - Alternatively, open with `FileShare.Read` only while reading, so the file can't be renamed mid-read. Rotate already retries a busy replace.
  - Treat a folder that others can create or delete files in as `PoolKeyUntrusted` too, or at least refuse when both the folder is too open and the file's identity (file ID from the handle) changed between the stat and the read.
- **Test that fails today:** `P3` as written. Inject a verifier that swaps the file between the read and the ACL check, and assert `poolKeyUnavailable`. After the fix, the verdict comes from the handle, so the swap has no effect.

### Low

#### R3-004: The rate-limited fast path rejects the correct new key after a rotation even with a normal grace period, and labels it `cause: invalidKey`
- **Where:** `src/HyperVolume.Agent/Auth/RequestAuthoriser.cs:68-76`; `PoolKeyStore.TryGetFresh` (`PoolKeyStore.cs:107-110`).
- **Problem:** CLAUDE.md says the 30-s window only matters "after a rotation **with no grace period** (a normal grace period covers this)". That is wrong. The cached copy is the pre-rotation file, which doesn't contain the new key at all. The CSI pod re-reads the Secret and switches to the new key, so grace for the old key doesn't help it. While its VM is rate-limited (another process on the node failing ≥6 times a minute), the CSI pod's new key gets `rateLimited` with `cause: invalidKey`. The CSI is specified to surface that as an "invalid key" Kubernetes event, which is misleading. The connection is closed after 3 such replies. The window lasts up to 30 s, or until a non-rate-limited request in the same pool reloads the file.
- **Reproduced:** probe `P4`. After 6 wrong keys and `Rotate(..., 60 min)`, the new key gets `RateLimited` with `Cause = InvalidKey`.
- **Fix:** When the fast path rejects a key, start a background `GetAsync` for that pool if the cached entry is older than a few seconds. The load is single-flight, costs one stat, and isn't awaited. Alternatively, leave `Cause` empty on fast-path answers, since they come from a cache and not from the file. Also correct the CLAUDE.md trade-off text.
- **Test:** `P4` with the expectation inverted: the new key is accepted (or at least has no `Cause = InvalidKey`) within one request after the rotation.

#### R3-005: Listener race leaks completed connection tasks (pre-existing, made more reachable by fast-closing connections)
- **Where:** `src/HyperVolume.Agent/Sockets/HyperVSocketListener.cs:98` vs `:131`.
- **Problem:** `_connections[id] = Task.Run(...)` runs after the task has been queued. If `ServeAsync` finishes first (the client closed already, so the read hits EOF at once), its `finally` `TryRemove(id)` runs before the add. The completed task (and its closure) is then stored and never removed. A connect-and-close loop from any pod hits this under thread-pool contention, so memory grows without bound over a long uptime. Admission counters are not affected, because `Release` is in the same `finally`.
- **Fix:** Add the entry before starting the work. For example, create a `TaskCompletionSource` or a non-started `Task`, put it into `_connections`, then start it. Or make `ServeAsync` remove its own entry after an `await Task.Yield()`, once the add is known to have happened.
- **Test:** Inject a session that returns synchronously, accept 10 000 fake clients, and assert that `_connections` is empty. This needs a seam for the accept loop, because `AF_HYPERV` isn't available on Linux.

#### R3-006: The pool-folder stat runs synchronously on the request thread before the key check, so R2-002's "one thread per pool" bound doesn't hold (verify on a real host)
- **Where:** `src/HyperVolume.Agent/Auth/RequestAuthoriser.cs:79` → `src/HyperVolume.Agent/Pools/PoolFolders.cs:86` (`Directory.Exists`), and again in `CallerPools.Resolve` and `HandshakeHandler.Handle`; also `PoolFolders.cs:104` (on a folder's first creation, the key is created synchronously with `Thread.Sleep` back-off inside `PoolKeyFiles.TryLock`/`Read`).
- **Problem:** Any request with a non-empty key, including a wrong one, does a blocking CSV stat on a thread-pool thread before any rate limiting can avoid it. Once the rate-limit cache is older than 30 s, rate-limited requests do it too. On a hung CSV, before `VhdRootMonitor` flips to unavailable (up to one poll interval plus its 10 s probe timeout), each request blocks a thread. With 16 connections per VM and 128 per host, that is up to 128 blocked threads, and the 10-s key-load timeout itself depends on the thread pool. The documented R2-002 guarantee applies only to the key-file load.
- **Fix:** Move the `Directory.Exists`/create step into the same single-flight off-thread load as the key, so the stat and the key read happen together. Or treat a folder that is already known to exist (cached for `RefreshInterval`) as ready without a stat.
- **Test:** Inject a `PoolFolders` whose existence check blocks on a gate, send N concurrent wrong-key requests, and assert that at most one thread is blocked and all N get `poolKeyUnavailable` within the timeout. This needs a seam in `PoolFolders`.

### Info

#### R3-007: `auth show-key` prints a key the agent doesn't trust, without a warning
`src/HyperVolume.Agent/Auth/AuthCommand.cs:170-182` prints the key when `PoolKeyFiles.Read` succeeds, even if `Acl.Verify` would report `Unsafe` or `Unknown`. The admin may put a possibly planted key into the Secret, and the agent will refuse it anyway. Run `CheckAcl` (or `DescribeAcl`) in `show-key` and print a prominent warning or refuse.

#### R3-008: A transient stat error is treated as a missing key file
`FileInfo.Exists` returns false on any error. `PoolKeyStore.RefreshAsync` (`PoolKeyStore.cs:118-123`) then drops the cached key and calls `Ensure`. In a pool that is in use, that logs a one-time Error saying the file is **missing** and to run `auth init`. This is safe: on Windows the no-overwrite move refuses to replace an existing file, and `auth init` finds the existing key. But the advice is misleading during a CSV hiccup, and the throttle (`_reportedMissing`) then suppresses the real message if the file later really goes missing. Distinguish "stat failed" (for example `File.GetAttributes` throwing) from "not found", and keep the cache on the former.

## Test gaps and weak tests
- **No connection-level DoS test (R3-001).** `AuthTests.KeylessFlood_DoesNotDenyTheNodesCsiPods_...` (`tests/HyperVolume.Agent.Tests/AuthTests.cs:1017`) sends requests one at a time through the dispatcher and never goes through `ConnectionAdmission`. Its name claims more than it tests. `ConnectionAdmissionTests` only checks that one VM can't starve another, never that unauthenticated connections on the same VM can't starve the CSI.
- **No test of the remediation path (R3-002)** or of ACL/content coherence (R3-003). All store tests use `FakeAclVerifier` with a fixed result, so a check made through a different open than the read is invisible.
- **`ConnectionSessionTests` lifetime tests can pass on a crash.** `BlankLines_DontResetTheIdleTimer`, `KeylessPings_CantHoldAConnectionPastItsUnauthenticatedLifetime` and `FailingRequests_DontExtendTheUnauthenticatedLifetime_Either` assert `Assert.Same(run, await Task.WhenAny(run, ...))` but never `await run`. A faulted `run`, such as a `NotSupportedException` from `TrickleStream`, passes. Add `await run;` and assert the close reason via `SessionLog` ("no authorised request within" vs "idle").
- **Timing-dependent tests.** The same tests and `AfterAnAuthorisedRequest_OnlyTheIdleTimeoutApplies` use real `Task.Delay` windows (50 ms trickle, 200 to 1000 ms limits). They are fine on an idle machine but can flake on a loaded CI agent. `ConnectionSession` uses `Stopwatch` rather than `TimeProvider`, so they can't be made deterministic without a seam.
- **`NoKey_EverAppearsInTheLogs` misses some loggers.** It covers only the key store, tracker, authoriser, dispatcher and session loggers (`AuthTestFixture.AllLogMessages`). The `PoolFolders`, `VolumeRequestHandler`, `PoolRequestHandler`, `LeaseStore` and `PoolQuotaLock` loggers in the fixture are separate `ListLogger`s that it never checks.
- **R3-004.** `RateLimitedVm_IsCheckedAgainstTheCachedKey_WithoutRereadingTheFile` checks only that a stale cache never *accepts* a key. Nothing covers the opposite, a stale cache rejecting the new key.

## Real-host items (verify on Windows / CSV / Hyper-V)
- R3-001: how a guest sees an admission refusal (RST vs. hang) and the accept backlog under a reconnect loop. This decides how completely the CSI is starved.
- R3-003: whether an unprivileged owner's oplock on a planted `_pool.json` plus rename-back reliably wins the read→`Vet` window on NTFS and CSV (including redirected I/O). Also, what ACL a hand-made pool folder gets under a CSV root, which decides whether the precondition (folder create/delete for non-admins) occurs in practice.
- R3-006: how long `Directory.Exists` blocks on a hung or paused CSV, compared with the `VhdRootMonitor` poll interval plus its 10-s probe.
- That `_pool.lock` (`FileShare.None`) really excludes across CSV nodes, and that `File.Move(..., overwrite: true)` is atomic during failover. Both are already noted in CLAUDE.md and are still unverified.
