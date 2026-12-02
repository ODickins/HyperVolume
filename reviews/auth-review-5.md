# Auth review 5: per-pool authorisation and connection handling

Branch `auth-review-fixes` at `f61e1da`. Independent review of `Auth/`, `Sockets/`, `Handlers/`, `Pools/PoolFolders.cs`, `Hosting/`, settings validation and the auth parts of `HyperVolume.Protocol`, with their tests. Earlier reviews under `reviews/` were not read. Every finding was checked against the code, and the first four were reproduced with throwaway tests (described under each finding; they were deleted afterwards).

Build: clean, with no warnings. Tests: 763 Agent tests, of which the 31 failures are the 22 known Linux-only baseline failures plus the 9 `PoolKeyAclWindowsTests`. There are no new failures. All Protocol and Transport tests pass.

## Summary and risk assessment

The key store rewrite (`PoolKeyStore`) is sound. Every load result is cached for 5 s. The single-flight reload runs off-thread with a timeout. The fallback is bounded by 2 min, and an untrusted, unreadable or missing answer is never covered by it. A timed-out caller does not overwrite the reload's cached result, and every exit path of `LoadAsync` caches its result. I found no way for a fallback to accept a key the file *rejects* (untrusted ACL, unreadable or missing). The one weak spot is a narrow revocation delay (R5-004).

`rateLimited` and `cause` are completely removed. The only remaining references are tests asserting their absence.

The weak part is still **connection admission**. The new rule "a connection with a request in flight is never evicted" counts the time spent *writing the reply*. A guest that never reads its socket controls how long that write takes. So a keyless pod can make its connections unevictable and lock its node's CSI out of new connections (R5-001, reproduced). Separately, a freshly opened CSI connection is evictable until its first request line has been read, so four quick connects can evict it (R5-002). A connection-churn loop also produces one unthrottled Warning with a stack trace per connection (R5-003).

Counts: Critical 0, High 1, Medium 2, Low 2, Info 3.

## Findings

### High

#### R5-001: A keyless pod pins its VM's unauthorised slots by not reading replies, so the node's CSI is refused
- **Where:** `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:128-141` (`RequestStarted` … `SendAsync` … `RequestEnded`), `:177-182` (`SendAsync` timeout = `IdleTimeout`, 30 s); `src/HyperVolume.Agent/Sockets/ConnectionAdmission.cs:102-107`, `:215` (`InFlight == 0` is required for a victim).
- **Problem:** A request counts as in flight until its reply has been **written**. A peer that sends requests but never reads fills the socket's send buffer, and from then on `SendAsync` blocks. While it blocks, the connection cannot be evicted. Its own idle and lifetime deadlines do not apply either, because they are only checked around `ReadLineAsync`. The only bound is the 30 s send timeout. `ping` needs no key, does not count as a failure, and gets a reply, so it is the ideal filler.
- **Scenario:** A keyless pod on node VM X opens 4 connections (`MaxUnauthorisedPerVm`). On each it writes about 1,000 `{"type":"ping"}` lines and never reads. Every connection soon sits in `SendAsync` with `InFlight = 1`. When the node's CSI connects (pod restart, agent restart, or a reconnect after 3 failed requests), `TryAdmit` counts 4 unauthorised connections, finds no idle victim and **refuses** it. After each 30 s send timeout the pod reconnects within milliseconds, so the CSI wins a slot only by luck. Result: no volume operations on that node.
  Holding 4 slots on each of 32 VMs (128 / 4) does the same host-wide, for every pool, through the host-limit branch. That needs keyless pods on 32 VMs of the host, possibly in different clusters.
  If `NetworkStream.WriteAsync` cancellation is not honoured on AF_HYPERV, the pin is **permanent** (verify on a real host).
- **Reproduced:** 4 clients whose `WriteAsync` blocks and whose input is 1,000 pings were accepted through `HyperVSocketListener.Accept`. A CSI `FakeClient` with the right key was then closed without any reply, an admission "Refused" Warning was logged, and all 4 pinning clients stayed open.
- **Fix:**
  - Count a request as in flight only while it is being **dispatched**. Call `RequestEnded()` before `SendAsync`, or at least before sending a reply to a request that was not authorised. Replies to authorised requests are protected anyway, because the connection is authorised by then. Losing a `pong` or `unauthorized` reply to an eviction is harmless.
  - Bound the send for a never-authorised or lapsed connection by its remaining lifetime, not by a fresh 30 s.
  - Consider not reading further pipelined lines while a previous reply is still unsent (backpressure without holding a protected slot).
- **Test that fails today:** the probe above, as a real test: `KeylessPod_ThatNeverReadsItsReplies_CantPinSlots_AgainstTheNodesCsi`. 4 connections with blocking writes and pings, then the CSI's connection must be admitted and served.

### Medium

#### R5-002: A CSI connection is evictable until its first request line has been read
- **Where:** `src/HyperVolume.Agent/Sockets/ConnectionAdmission.cs:101-107`, `:213-219` (never-authorised connections are evicted first, oldest first, with no minimum age); `ConnectionSession.cs:128` (`RequestStarted` only once a full line has been read).
- **Problem:** Between admission and the session reading its first line, the CSI's new connection is a never-authorised idle connection, exactly like an attacker's. Once a VM holds 4 never-authorised connections, every new one evicts the oldest. Four connects by a keyless pod are enough to push out a CSI connection that was opened just before them.
- **Scenario:** A keyless pod connects in a tight loop. The CSI connects and writes its `handshake` at once. The accept loop is serial and cheap, so it can accept and admit the next 4 queued attacker connections before the CSI's session task has been scheduled and has read its line. The CSI's connection is then the oldest never-authorised one and is evicted. The CSI retries with backoff and the race repeats. A larger backlog (64) and a busy thread pool, both of which a flood produces, make the race easier to win.
  The same applies if the CSI's first request fails without authorising (`notReady`, `poolKeyUnavailable`): that connection stays evictable.
- **Reproduced:** at admission level, `TryAdmit(vm)` for the CSI followed by 4 more `TryAdmit(vm)` calls gives `csi.IsEvicted == true`. The existing tests (`KeylessFlood_ThroughConnectionAdmission_DoesNotDenyTheNodesCsiPods`, `KeylessPodHoldingEverySlotItCanOnItsVm_CantLockOutTheNodesCsiPod`) await the CSI's handshake reply before flooding again, so they never exercise this window.
- **Fix:** Give a new connection a short protection period (for example 2 s) before it can be evicted. If every never-authorised connection is younger than that, refuse the newcomer instead of evicting.
  Together with R5-001, this reverses the race. The attacker can only keep slots unevictable by cycling them, which frees slots. Once the CSI gets a slot, it is protected long enough to authorise, and the attacker's later connects are refused or evict the attacker's own older connections.
  Optionally, evict connections that have already failed a request before ones that have sent nothing.
- **Test that fails today:** `FreshConnection_IsNotEvicted_ByTheNextFewConnects_BeforeItCanSendItsFirstRequest`. Admit A, then admit 4 more from the same VM at the same clock time: A must not be evicted (the newcomer is refused). After advancing the clock past the protection period, the oldest is evicted.

#### R5-003: Per-connection failures log an unthrottled Warning with a stack trace (connect/reset churn floods the log)
- **Where:** `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:167-170` (`IOException`/`SocketException`/`ObjectDisposedException`/`OperationCanceledException` → `LogWarning(ex, …)` for every connection); `src/HyperVolume.Agent/Sockets/HyperVSocketListener.cs:227-230` (same in `ServeAsync`).
- **Problem:** Accept failures, refusals, evictions, auth failures and protocol errors are all throttled to once a minute per VM, but a connection that dies with an I/O error is not. Admission does not bound the churn rate either: a VM's new connection simply evicts its own idle older one. So a guest can produce one Warning with an exception stack per connection at whatever rate it can connect. That includes the 30 s send timeouts from R5-001, which surface as `OperationCanceledException` from `SendAsync` and are caught here.
- **Scenario:** A pod loops "connect, then reset". This assumes a reset reaches the host as an `IOException` on read (verify on a real host how a guest RST, or a close with unread data, looks on AF_HYPERV). Each iteration writes a multi-line Warning to the Serilog file and sink, possibly thousands per second.
- **Reproduced:** 200 accepted connections whose stream throws `IOException("connection reset by peer")` on read produced exactly 200 Warning entries in the session log.
- **Fix:** Log these at Debug, or through a `VmLogThrottle` keyed by VM (once a minute with a suppressed count), like every other per-connection event. Do the same for the `ServeAsync` catch.
- **Test that fails today:** `ConnectResetChurn_LogsAtMostOneWarningPerMinutePerVm`. Accept 200 resetting connections from one VM; at most 1 Warning.

### Low

#### R5-004: A revoked key keeps working for up to 2 min when the stat shows the file changed but the read is busy or slow
- **Where:** `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:192-203` (stat finds a **different** version → read → `PoolKeyBusy` → `Fallback`), `:131-134` (timeout → `Fallback`), `:294-310` (the fallback only checks how long ago the *old* version was confirmed).
- **Problem:** The fallback is meant for reloads that can't tell. Here the stat **can** tell: the file is no longer the version the cached key came from. Even so, the old key is served for the rest of its 2-minute `MaxFallbackAge`, and the *new* key gets `invalidKey`.
- **Scenario:** The admin runs `auth rotate-key --grace-minutes 0 --force`, which CLAUDE.md prescribes after an exposed or planted key (R3-002). On another host, the first read of the new file hits a sharing violation, for example from antivirus or a backup scanning the freshly moved file (plausible exactly at that moment), or the read hangs on CSV redirected I/O. The leaked key is accepted for up to about 2 min. CSI pods already on the new Secret get `invalidKey`, accumulate failures and have their connections closed.
- **Reproduced:** `PoolKeyCacheTests`-style probe. Authorise with key K, rotate with grace 0, make reads return `PoolKeyBusy`, then advance 5 s: K → `Authorised`, the new key → `Unauthorized`. After a further 100 s, K is still `Authorised`.
- **Fix:** In `LoadAsync`, when the stat found a version different from `previous.Version` and the read is busy (or the load times out after such a stat), don't fall back: return a retryable `PoolKeyBusy` (fail closed). Keep the fallback for stat failures and for busy reads of an *unchanged* version (R4-006). For the timeout path, record the stat's version before the read so `Fallback` can see it.
- **Test that fails today:** `ARotatedFile_ThatCantBeReadYet_DoesNotKeepTheOldKeyAlive`. The probe above, asserting `PoolKeyUnavailable` for K after the rotation.

#### R5-005: The admission lapse is measured from the key check, the session lapse from the reply
- **Where:** `src/HyperVolume.Agent/Sockets/ConnectionAdmission.cs:182` (`LastAuthorisedAt` set in `MarkAuthorised`, before the handler runs) vs `ConnectionSession.cs:134-135` (`lastAuthorised` set after dispatch).
- **Problem:** For a slow authorised request (attach or create on a busy host can take tens of seconds), admission considers the connection lapsed up to one handler duration earlier than the session does. Within that gap the CSI's only connection counts toward the 4-connection unauthorised budget and, once idle, is evictable. That happens if the CSI schedules its keep-alive 30 s after the *reply*: for example, a 40 s attach, then the next handshake at about 70 s after the key check, which is more than the 60 s lapse.
- **Fix:** In `RequestEnded`, refresh `LastAuthorisedAt` when the finished request was authorised (pass the outcome in), so both sides measure from the same point. Alternatively, have the session reuse the admission's timestamp.
- **Test that fails today:** `ALongAuthorisedRequest_KeepsTheConnectionAuthorised_ForTheFullLapseAfterItsReply`. Mark authorised, hold in flight for 50 s, end, advance 20 s: the connection must still count as authorised (not a victim).

### Info

- **R5-006: Keep-alive cadence equals the idle timeout.** `ConnectionLimits.Default` `IdleTimeout` is 30 s (`ConnectionSession.cs:21`), and CLAUDE.md's future-CSI section says to send an authorised request "at least every 30 s". A CSI that keeps exactly 30 s, measured from its own send, races the idle timer, which starts after the previous reply. Document 20 s (or anything clearly under 30 s) for the CSI.
- **R5-007: Exceptions from a key load are not cached and are logged per request.** If `LoadAsync` throws (`PoolKeyStore.cs:168-172`), nothing is remembered. The next request starts a new reload (no 5 s window, so R4-004 does not hold for this state), the dispatcher logs an unthrottled Error per request (`RequestDispatcher.cs:94-97`), and `internalError` is not counted as a connection failure. I found no realistic throw: `Stat`, the reader, the ACL checks and `Ensure` all catch broadly. For robustness, catch in `StartOrJoin`'s task, `Remember` a `PoolKeyBusy` for the fresh window, and throttle that Error.
- **R5-008: The listener-level error set triggers a 30 s outage for all VMs.** In `HyperVSocketListener.cs:131-132` and `:101-103`, `OperationAborted`, `Interrupted`, `NotSocket`, `InvalidArgument` and `Shutdown` leave the accept loop, and rebinding waits `RetryDelay` (30 s). A non-`SocketException` from `AcceptAsync` does the same, for example if .NET builds the remote endpoint eagerly and `HyperVolumeSocketEndPoint.Create` throws `ArgumentException`. If a guest can ever cause one of these per connection, every VM on the host loses the agent for 30 s per occurrence. **Verify on a real host.** Consider rebinding at once on the first listener-level error and only backing off on repeated ones.

Smaller observations, not findings:
- The per-connection failure counter never resets after a success, so a long-lived CSI connection is closed after its third failure in total, however far apart (for example 3 rotations days apart). That is cheap (one reconnect), but worth a sentence in CLAUDE.md.
- An ACL-only change is seen within about 35 s, not 30: the unchanged-version shortcut runs until 30 s after the read, and its answer is then served for a further 5 s.

## Test gaps

- `FakeClient` writes never block, so no test can see in-flight pinning (R5-001). Add a client whose writes block until cancelled.
- The flood tests await the CSI's handshake reply before flooding, so the admit-to-first-read window (R5-002) is never tested.
- There is no test that per-connection session errors are throttled (R5-003). `NoKey_EverAppearsInTheLogs` checks content, not volume.
- There is no test for "stat shows a new version, then the read is busy or times out" (R5-004). `ADefiniteAnswerFromTheFile_…` only sets busy *after* a successful re-read.
- There is no test that a slow authorised handler keeps admission and session lapse consistent (R5-005).
- There is no session-level test that the send timeout (not only the read deadlines) is bounded for unauthorised connections.

## Verify on a real host

- AF_HYPERV send-buffer size, and whether `NetworkStream.WriteAsync` on a blocked Hyper-V socket honours cancellation (CancelIoEx). If not, R5-001 pins slots permanently.
- How a guest reset, or a close with unread data, surfaces on the host (`IOException` on read vs EOF) (R5-003).
- Which `SocketError`s AF_HYPERV `AcceptAsync` reports per connection under connect/reset floods, and whether any are in the listener-level set (R5-008).
- How long after a CSV-side rotation the new `_pool.json` is held by antivirus or other scanners, which makes R5-004's busy read more or less likely.
- Items already listed in CLAUDE.md: same-handle `GetAccessControl` on CSV, `Translate` blocking, `GetAttributes` during redirected I/O, and the atomic replace on CSV.

## Is the subsystem proportionate, and ready to stop reviewing?

The authorisation path is now proportionate. It is two factors, constant-time comparison, one cache rule and a bounded fallback, and I found nothing that lets a wrong or untrusted key through beyond the narrow, documented-style delay in R5-004.

Connection admission is still where the risk is. R5-001 (in-flight includes the reply write) and R5-002 (no protection for a brand-new connection) each let a keyless pod deny its own node's CSI, which is the property the last rewrite was meant to guarantee. Both fixes are small and local: end the in-flight mark before sending, bound the send, and add a minimum age before eviction. R5-003 is a one-line throttle.

After those three, plus the R5-004 fail-closed tweak, with tests, I would stop reviewing this subsystem and move to the real-host verification list. Further desk review is unlikely to pay for itself.
