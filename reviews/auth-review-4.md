# Auth review 4: per-pool authorisation and connection handling

Branch `auth-review-fixes` @ `1b330c3`. This is an independent review: I did not read earlier reviews, and I did not take any comment or commit message as proof that something was fixed. Scope: `Auth/`, `Sockets/`, `Handlers/` (dispatcher, caller context and pools, handshake, throttles), `Pools/PoolFolders.cs`, `Hosting/`, settings validation, logging and redaction, `Program.cs`, reserved files, the auth-related types in `HyperVolume.Protocol`, and their tests.

## Summary and risk assessment

**I found no fail-open path in the key check.** Every way a `PoolKeyFound` can reach `RequestAuthoriser` passes through `Vet`:
- a fresh read (the ACL comes from the reading handle)
- the cache, which holds only vetted results
- a key the agent created itself (checked by path)
- a key another agent created (re-read with the handle check)

Every result case added in the last three rounds (`PoolKeyUntrusted`, `PoolKeyFolderUnavailable`, `KeyFileStatFailed`, `PoolKeyBusy`, and the default arms) ends up as `poolKeyUnavailable`, `vhdRootUnavailable` or `internalError`, never as `Authorised`. Handlers re-check the authorised pool by name (`CallerContext.IsAuthorisedFor`), so if the inventory changes between authorisation and the handler, the request gets `notReady`. Keys are redacted in `ToString` and in Serilog destructuring, and parser messages are not logged. Two-factor confidentiality and integrity look sound.

**The remaining risk is availability.** Two problems in the connection layer still let a pod deny service, and the R3-001 eviction design does not fully meet its own goal ("a keyless pod must never lock its node's CSI pods out"):
- A keyless pod that keeps opening connections, instead of holding idle ones, evicts the node's CSI request while its key check is still running (R4-001).
- The accept loop treats any accept error as "cannot listen". It tears the listener down for 30 s on every host, for all VMs (R4-002, verify on a real host).

Three smaller problems:
- One pool's key holders can occupy every host slot with authorised connections. A ping keeps them alive indefinitely, and they survive a key revocation (R4-003).
- Whenever a pool's key file is in a non-`Found` state, the R2-006 "failing requests cost no I/O" protection does not apply (R4-004).
- Some cache and staleness edges (R4-005, R4-006) and one key-loss heuristic (R4-007) should be tightened.

Overall: **0 Critical, 0 High, 4 Medium, 3 Low, 1 Info.** R4-001 and R4-002 could be High depending on real-host behaviour (connection rate and accept errors over AF_HYPERV).

All four probes below pass against the current code; each one asserts the buggy behaviour. They ran in a scratch copy of the repo: `/tmp/claude-1000/-home-oliver-dickins-source-repos/fa0d8f22-8dfa-4281-a5fe-e0502efa113f/scratchpad/probe-r4/repo/tests/HyperVolume.Agent.Tests/ProbeR4Tests.cs`. Each test listed under "Test that fails before the fix" is the matching probe with its assertion inverted. In that copy the existing auth, connection and listener tests pass, except the 9 `PoolKeyAclWindowsTests` that can only run on Windows.

---

## Findings

### R4-001 (Medium; High if the guest connect rate allows): a keyless connect flood evicts the CSI's in-flight request that carries the right key

- **Where:**
  - `src/HyperVolume.Agent/Sockets/ConnectionAdmission.cs:103-107` (per-VM victim = oldest never-authorised connection) and `:118-131`
  - `src/HyperVolume.Agent/Handlers/RequestDispatcher.cs:48-53` (a connection becomes non-evictable only after `AuthoriseAsync` completes)
  - `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:46,117`
- **Problem:** Eviction is FIFO over never-authorised connections, and a new connection costs the caller nothing. A pod on the node that only calls `connect()` in a loop, sending no bytes, closes the oldest unauthorised connection of its VM on every connect beyond the limit. The node's CSI connection is unauthorised from `accept` until its key check finishes. That covers the session start, the line read, and the shared key load: `Directory.Exists` plus stat (plus a read and an ACL check every 30 s) on the CSV, and up to 10 s when storage is slow. If 16 (`MaxConnectionsPerVm`) more connections arrive from that VM in that window, the CSI connection is evicted. The eviction cancels its request and closes the connection **without any reply**. R3-001 handles a pod that *holds* idle slots; it does not handle a pod that keeps *churning* them. The R3-004 path makes this worse: a CSI connection that gets three cause-less `rateLimited` replies after a rotation is closed (`ConnectionSession.cs` `MaxRateLimitedResponses`), and its reconnect lands back in the churn.
- **Scenario:** an unprivileged pod on node VM N runs a tight vsock `connect` loop to port 54810. Every new CSI connection on N (handshake, attach after a pod reschedule) must reach "authorised" before 16 more attacker connects arrive. With a cold or slow key load, or during a CSV pause (key load up to `DefaultLoadTimeout` = 10 s), almost every CSI request fails with a closed socket. Volume operations on that node stall. Other VMs are not affected: the host-limit victim is the busiest VM.
- **Probe:** `Probe1_CorrectKeyRequestInFlight_IsEvictedByKeylessConnectChurn`. The CSI handshake carries the right key and is held inside the key load. 16 connect-only clients from the same VM arrive, and the CSI connection is closed with no reply.
- **Fix:**
  1. Never evict a connection with a request in flight. Mark it busy when a line is dispatched and clear the mark when the reply is sent. An attacker's wrong-key requests finish in microseconds through the cached or rate-limited path, so they cannot use this to pin slots.
  2. Prefer victims that have already failed authorisation, or that have sent nothing for longer than a short grace (for example 1-2 s), over fresh ones.
  3. Optionally, keep a separate small cap on *unauthorised* connections per VM.

  Separately, document for the CSI design (not yet implemented) that it should keep one long-lived authorised connection with a ping every 20-25 s, so a reconnect is the only time it is exposed.
- **Test that fails before the fix:** Probe1 inverted. The CSI must get a `handshake` reply while 16 or more keyless connects from its VM arrive during its key load. Add a variant with a continuous churn loop running during an `attachVolume`.
- **Verify on a real host:** the guest→host AF_VSOCK/AF_HYPERV connect rate per second from one VM (each connection is a VMBus channel), and how a guest sees an evicted connection.

### R4-002 (Medium; High if a guest can trigger an accept error): any accept failure takes the listener down for 30 s on the whole host

- **Where:** `src/HyperVolume.Agent/Sockets/HyperVSocketListener.cs:109-116` (`AcceptLoopAsync`: any exception from `AcceptAsync` or `Accept` leaves the loop), `:80-103` (logged as "Cannot listen…", listener disposed, `Task.Delay(30 s)`, then rebind), and `:24-37` and `:128-154` (`Accept` is documented as "Never throws", but `RemoteVmId` catches only `SocketException`).
- **Problem:** The loop treats a single bad `accept` as a fatal listener error. On Windows, `AcceptAsync` can fail for one connection while the listener is still healthy. Examples: a peer that resets while queued in the backlog (`ConnectionReset`/`ERROR_NETNAME_DELETED`; Kestrel has retried exactly this for years), or `NoBufferSpaceAvailable` under a connection flood. Each such failure means **no connections for any VM or pool on the host for 30 s**, and connections queued in the backlog are dropped when the listener is disposed. This is old code, but it now matters more. Before the auth work, the remote endpoint was read inside `ServeAsync`'s try, where errors affected one connection. Since R3-005 it is read on the accept loop (`Accept` → `client.RemoteVmId`). Any non-`SocketException` from building the endpoint (`HyperVolumeSocketEndPoint.Create` throws `ArgumentException` for a malformed address) now kills the loop too.
- **Scenario:** a pod on any node VM opens and immediately aborts connections in a loop. If AF_HYPERV reports the reset through `AcceptAsync`, as TCP does, every reset costs the whole host 30 s of service, and one reset every 30 s keeps every cluster on the host offline.
- **Fix:** In `AcceptLoopAsync`, catch per-accept `SocketException` (and any exception from `Accept`), log it throttled, and `continue`. Leave the loop only on cancellation, `ObjectDisposedException`/`InvalidOperationException`, or a run of consecutive failures (then back off briefly, for example 1 s, not 30 s). Make `Accept` genuinely non-throwing: wrap the whole body, dispose the client and release the slot on error.
- **Test that fails before the fix:** make `AcceptLoopAsync` testable with an accept function (for example `Func<CancellationToken, ValueTask<IAcceptedClient>>`). The first call throws `SocketException(ConnectionReset)` and the second returns a `FakeClient` with a valid handshake. Assert that the second client gets a reply within 1 s. Today the loop exits and the second accept happens 30 s later. Also add a `FakeClient` whose `RemoteVmId` throws `ArgumentException`, and assert that `Accept` does not throw.
- **Verify on a real host:** whether a guest abort or reset of an AF_VSOCK connection surfaces as an `AcceptAsync` exception on the host, and which errors appear under a connection flood.

### R4-003 (Medium): authorised connections are never evicted and never lapse, so one pool's key holders can lock every other pool off the host, even after their key is revoked

- **Where:**
  - `src/HyperVolume.Agent/Sockets/ConnectionAdmission.cs:108-111` and `:69` (at the host limit only never-authorised connections are victims; otherwise the new connection is refused)
  - `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:120-121` (`authorised` is permanent; any line, `ping` included, resets the idle timer)
  - `src/HyperVolume.Agent/Configuration/SettingsValidator.cs` (`MaxConnectionsPerVm` up to 128)
  - The current behaviour is pinned by `tests/HyperVolume.Agent.Tests/ConnectionAdmissionTests.cs:122` (`FullHost_WhoseConnectionsAreAllAuthorised_RefusesTheNewOne`).
- **Problem:**
  - A connection that has passed one authorised request stays non-evictable and exempt from the 30 s unauthenticated lifetime for as long as it sends a keyless `ping` every <30 s.
  - With the default per-VM limit of 16, holders of pool A's key on 8 or more of pool A's node VMs can hold all 128 host slots. On 1 VM, `MaxConnectionsPerVm = 128` (a valid setting) is enough. Every new connection from pool B's VMs is then refused.
  - The privilege is never re-checked. A key rotation with `--grace-minutes 0` (the documented response to a leaked or planted key), a pool reassignment, or an ACL change that makes the key untrusted does not demote connections that are already authorised.
  - A pool is the trust boundary. A compromised node in cluster A (CSI node pods are privileged, and anyone who can read the Secret also has the key) should not be able to deny service to cluster B.
- **Scenario:** an attacker gets pool A's key through a compromised node or a Secret read. They open 16 connections from each of 8 A-nodes on host H, handshake once on each, then ping each one every 25 s. Pool B's CSI on H is refused. Admins rotate A's key with no grace. B is still refused, because the slots stay authorised.
- **Probe:** `Probe2_AuthorisedConnectionsOfOnePool_LockOutAnotherPool_EvenAfterRevocation`. 8 VMs × 16 authorised connections fill the host; A's key is rotated with no grace; B's CSI connection is closed with no reply, and all 128 A connections stay open.
- **Fix (any of):**
  1. Let authorised status lapse. A connection counts as authorised only while it has had an authorised request within the last N seconds (for example the 30 s idle timeout). A `ping` does not refresh it, so a lapsed connection is evictable and subject to a lifetime again.
  2. At the host limit, when no unauthorised victim exists, evict the longest-idle authorised connection that has no request in flight, from the pool (or VM) holding more than its fair share, rather than refusing a pool that holds few or none.
  3. Add a per-pool cap on host slots.

  Option 1 alone also closes the "survives revocation" part.
- **Test that fails before the fix:** Probe2 inverted (pool B's CSI is admitted and answered). Also: one authorised connection that only pings for 5 minutes on a `ManualTimeProvider` with `ControlsTimers` is evictable by a keyless connect at the per-VM limit.

### R4-004 (Medium): R2-006's "failing requests cost no I/O" applies only when the key file is `Found`; otherwise any key string triggers fresh file-system work, unthrottled

- **Where:**
  - `src/HyperVolume.Agent/Auth/RequestAuthoriser.cs:71-84` (the throttled cached path needs `PoolKeyFound`) and `:94-102` (every other result becomes `poolKeyUnavailable`/`vhdRootUnavailable`, never recorded as an authorisation failure)
  - `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:231-232` (`NotFound` → cache dropped → `Ensure`: two stats plus a folder listing), `:288` (`StatFailed` with nothing cached is not cached), `:316` (`Busy` is not cached), and `:356` → `PoolKeyFiles.Create` (`WriteFailed` retries the lock-file create, temp sweep, temp write and move on every load)
  - `src/HyperVolume.Agent/Sockets/ConnectionSession.cs` (these replies count towards neither `MaxRateLimitedResponses` nor `MaxProtocolErrors`, so one connection can loop forever)
- **Problem:** In each of the following states, every request with a non-empty `authKey` (garbage is enough) does `Directory.Exists`, a stat, and, depending on the state, a folder enumeration, a lock-file open/create, or a temp-file write and delete on the CSV:
  - key file missing in a pool in use (the normal state right after upgrading from a pre-auth agent, until `auth init` runs)
  - untrusted
  - unreadable
  - busy
  - stat failing
  - write failing
  - folder can't be created

  The VM is never rate-limited, and the connection is never closed. Single-flight only merges requests that run at the same time. These are exactly the states in which the CSV is already unhealthy.
- **Scenario:** after the upgrade, pool P's folder holds VHDXs but no `_pool.json`. A pod on a P node loops `{"type":"capacity","authKey":"x"}` over 16 connections. Each reply is `poolKeyUnavailable` and each request does 2 stats and a directory enumeration on the shared CSV. The traffic keeps going until an admin runs `auth init`.
- **Probe:** `Probe3_WrongKeyLoop_AgainstABrokenKeyFile_IsUnthrottledIo`. 1,000 garbage-key requests against a pool in use with no key file: at least 2,000 stats, and the VM is not rate-limited.
- **Fix:**
  1. Cache every load outcome, negative results included (`Missing`, `Untrusted`, `Busy`, `StatFailed`, `WriteFailed`, `FolderUnavailable`), for a short TTL, for example 2-5 s. Join it without I/O, as the fresh positive cache does.
  2. Let `poolKeyUnavailable` replies count towards the per-connection close limit.

  A single "result age < TTL → no stat" rule in `RefreshAsync` would also make the rate-limited special path unnecessary (see Complexity).
- **Test that fails before the fix:** Probe3 inverted: stats stay at or below ⌈elapsed / TTL⌉·k over 1,000 requests. Add one case each for `Untrusted`, `StatFailed` and `WriteFailed` (a folder made read-only).

### R4-005 (Low): a persistently failing stat keeps a cached key valid indefinitely, including a key revoked on another host

- **Where:** `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:226-229` and `:280-288` (`StatFailed` returns the cached result whatever its age); pinned by `AuthTests.cs:94` (`TransientStatFailure_KeepsTheCachedKey…`).
- **Problem:** R3-008 rightly stops a stat hiccup from dropping a key or creating a new one. But nothing limits how stale the cached result can get: a cached `Found` stays valid until a stat succeeds again. If a key is rotated with no grace on another host (the leak response) while this host's stat of `_pool.json` keeps failing, the revoked key keeps authorising requests here. Handlers may still work through other paths and other files on the CSV.
- **Probe:** `Probe4_PersistentStatFailure_KeepsARevokedKeyValidIndefinitely`. The key is rotated with zero grace, every later stat fails, and the old key is still `Authorised` 6 h later.
- **Fix:** keep serving the cached result only up to a maximum age (for example 5 minutes, or 10 × `RefreshInterval`). After that, return `PoolKeyBusy` (fail closed, retryable) and log at Error.
- **Test that fails before the fix:** Probe4 inverted: after the maximum age, `poolKeyUnavailable`.
- **Verify on a real host:** which errors `File.GetAttributes` returns on a CSV during redirected I/O or failover, and how long they last.

### R4-006 (Low): a slow or busy load ignores a fresh cached key, so a 10 s storage pause or a backup handle causes an outage the cache could have covered

- **Where:**
  - `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:130-147`: on timeout the request gets `PoolKeyBusy` even when a result loaded less than `RefreshInterval` ago exists (`TryGetFresh` is used only for rate-limited rejections).
  - `:247-248` and `:316`: a read that returns `Busy` (a reader without `FileShare.ReadWrite`, such as backup or antivirus software, or another host) gives `poolKeyUnavailable` even with a cached key a few seconds old.
- **Problem:** The handling is inconsistent with R3-008, where a *failed* stat keeps the cache. A slow stat or a busy read does not. Every request of the pool fails for the whole pause, and the CSI stays unauthorised (and evictable, see R4-001) for up to 10 s.
- **Fix:** on timeout or `Busy`, return the cached `Found` result if it is younger than a bound (the same bound as R4-005), and only otherwise return `PoolKeyBusy`.
- **Test that fails before the fix:** load the key, `Advance(RefreshInterval)`, gate the reader (`BlockingStore`), and expect the request with the right key to be `Authorised` from the cache. Today it gets `PoolKeyBusy`.

### R4-007 (Low): proof that a key existed (`_pool.lock`) is ignored, so a lost key in a pool without volumes is silently replaced

- **Where:** `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:397-405` (`InUse` skips every reserved file, `_pool.lock` included). `PoolKeyFiles.cs:490` creates `_pool.lock` on every create and rotate and never deletes it. Pinned by `AuthTests.cs:174` (`MissingKeyFile_InAFolderWithOnlyReservedOrTempFiles_IsCreated`).
- **Problem:** R2-005 auto-creates a key only in "new" folders, to handle pool folders from a pre-auth agent. Those folders never contain `_pool.lock`, and every key the agent or CLI ever wrote left one, so `_pool.lock` reliably means a key existed here. A cluster whose Secret is deployed but has no volumes yet (or whose volumes were all deleted), and which loses `_pool.json` (restore, accidental delete, or a principal with folder delete rights, see the R2-004 folder decision), gets a new key with only an Information log. All its nodes then get `invalidKey`, and nothing tells the admin why. The same applies to a leftover `_pool.json.*.tmp` (proof of a crash during a create or rotate), which `InUse` also ignores.
- **Fix:** in `InUse`, treat `_pool.lock` (and stale `_pool.json.*.tmp`) as evidence: return `PoolKeyMissing` and log the existing Error telling the admin to restore the file or run `auth init` and update the Secret. Folders from a pre-auth agent still get keys automatically.
- **Test that fails before the fix:** the test at `AuthTests.cs:174`, changed to expect `poolKeyUnavailable`, no new `_pool.json`, and one Error when `_pool.lock` is present.

### R4-008 (Info): `MarkAuthorised` after eviction is silently ignored, and the handler still runs

- **Where:** `src/HyperVolume.Agent/Sockets/ConnectionAdmission.cs:165-172` (returns without effect if already released) and `src/HyperVolume.Agent/Handlers/RequestDispatcher.cs:53` (`onAuthorised` is an `Action`; the result is not consulted).
- **Problem:** If eviction lands between the key check completing and `MarkAuthorised`, the handler still runs with an already-cancelled token, and the client gets no reply. Today handlers take locks with the token first (`VolumeRequestHandler.cs:72-73`), so they abort early. The only real work done is `CallerPools.Resolve` (a folder stat or create). This is harmless now but fragile if a handler ever does synchronous mutating work first.
- **Fix:** make `MarkAuthorised` return `bool` (false if evicted). The dispatcher then returns without running the handler, or the admission does `TryMarkAuthorised` under its lock before the handler starts.

---

## Test gaps

- **No test interleaves churn with an in-flight request.** `KeylessFlood_ThroughConnectionAdmission_DoesNotDenyTheNodesCsiPods` (`ConnectionAdmissionTests.cs:258`) floods before the CSI connects and after it is authorised, never during its key check (R4-001). The test passes because the flood is not concurrent with the CSI's request, not because eviction protects it.
- **The accept loop is untested.** Nothing covers accept-loop resilience or `Accept`'s "never throws" contract (R4-002): `AcceptLoopAsync` takes a real `Socket` and isn't exercised.
- **Authorised status is never tested over time.** No test checks it after a rotation, a reassignment or an untrusted ACL, and none covers an authorised connection kept alive only by pings (R4-003).
- **I/O cost is measured only in the `Found` state.** "No I/O" is checked for keyless requests and for rate-limited requests with a `Found` cache, not for `Missing`, `Untrusted`, `StatFailed`, `Busy` or `WriteFailed` (R4-004).
- **Three tests pin today's behaviour as intended.** `TransientStatFailure_KeepsTheCachedKey…` pins unbounded staleness (R4-005), `MissingKeyFile_InAFolderWithOnlyReservedOrTempFiles_IsCreated` pins ignoring `_pool.lock` (R4-007), and `FullHost_WhoseConnectionsAreAllAuthorised_RefusesTheNewOne` pins cross-pool refusal (R4-003).
- **ACL classification is tested only on Windows.** `WindowsPoolKeyAclVerifier`'s classification (`ClassifyFile`, `ForeignOwner`, inherit-only) runs only in `PoolKeyAclWindowsTests`, which fail on Linux. On Linux CI every trust decision goes through `FakeAclVerifier`, so a regression in the real classifier can't fail the Linux CI run. Consider extracting the classification over a list of (SID, rights, flags, owner) so it runs on every platform.
- **The "never log a key" scan misses some loggers.** `NoKey_EverAppearsInTheLogs` scans only the fixture's loggers. Tests that build their own `PoolKeyStore`/`PoolFolders` with inline `ListLogger`s are not scanned, and neither is the CLI's Serilog logger, so `AuthCommand` log calls are outside the key-leak scan. This is a small gap: those calls look correct on inspection.
- **The rotation test fakes the timestamp.** `RateLimitedVm_RightAfterARotation…` pushes the file's last-write time 5 s ahead so the stat sees the rotation. That is fine locally; on a CSV it depends on how quickly `LastWriteTimeUtc` propagates (real-host item).

## Verify on a real host

1. Guest AF_VSOCK connect rate from one VM, and whether a guest-side abort or reset surfaces as an `AcceptAsync` exception on the host (R4-001, R4-002).
2. Which errors and how long `File.GetAttributes`/stat return on a CSV during redirected I/O or failover (R4-005, R4-006).
3. Whether `GetAccessControl` on the read handle (`FileShare.ReadWrite | Delete`) returns the owner and DACL on NTFS and CSV, including redirected I/O. This is what the same-handle check depends on.
4. How a guest sees an evicted or refused connection (reset vs hang), and the backlog behaviour under a reconnect loop.
5. How long `SecurityIdentifier.Translate` blocks with the domain controller unreachable (it runs inside the shared key load; one blocked SID lookup ties up the pool's load for up to 10 s, giving `poolKeyUnavailable` for all of that pool's requests).
6. Whether `File.Move(overwrite: true)` is atomic on a CSV during failover, and which Win32 error a replace returns while another node holds the file.

## Is the complexity proportionate?

Mostly yes for the file and ACL side, but not on the request path. The same-handle ACL check, the lock-serialised create and rotate, and the temp-file writes each prevent a concrete attack or failure and are well contained in `PoolKeyFiles`. The request-path key store has grown five interacting mechanisms:
- the positive cache with a 30 s refresh
- single-flight with timeout
- stat-failure reuse of the cache
- the rate-limited fast path (`TryGetFresh`)
- the throttled background refresh, with its own cause-less `rateLimited` reply

Their edges disagree: a failed stat uses the cache, a slow stat does not, and negative results are never cached. R4-004, R4-005 and R4-006 all come from those differences.

**Simplification without losing a protection:**
- **One rule for every result.** Cache every load result, positive and negative. Join it without any I/O while it is younger than a short TTL (2-5 s). Re-stat after that, re-read when the file changed or every 30 s. On timeout, `Busy` or a failed stat, fall back to a cached `Found` up to a maximum age, then fail closed.
- **What it removes.** That single rule removes `TryGetFresh`, `RefreshInBackground`, `_backgroundRefreshed`, the R3-004 cause-less `rateLimited` special case and its tests. It bounds failing-request I/O in every state, and the right key is then judged only against a load that is at most TTL old.
- **Rate limiter.** `AuthFailureTracker` can then shrink to a log throttle plus "close the connection after N failures": its only remaining effects are reply codes and log volume.
- **Connection admission.** The admission layer needs a different rule rather than more mechanism. Keep a small separate budget for unauthorised connections per VM, with in-flight requests exempt from eviction (R4-001). Let authorised status lapse when no authorised request has been made within the idle timeout (R4-003). Make the accept loop resilient (R4-002). That would be about the same amount of code as today's eviction machinery, but would actually keep the CSI pods served.
