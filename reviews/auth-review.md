# Per-pool authorisation review (`auth-review-fixes`, a2ad697 vs ad53d64)

Independent review of the per-pool key authorisation: `src/HyperVolume.Agent/Auth/*`, the protocol changes, the integration points (dispatcher, handlers, session, pool folders, CLI) and the new tests. Every finding below was checked against the code. Findings marked **(probe-confirmed)** were reproduced with throwaway code in the session scratchpad. Anything that depends on Windows, NTFS or CSV behaviour is marked **verify on a real host**.

Build: `dotnet build -p:EnableWindowsTargeting=true` is clean. `dotnet test --no-build` fails only on the known Linux baseline failures plus `PoolKeyAclWindowsTests.*`. No new test failures.

## Summary and risk assessment

The core design holds. The pool comes only from the socket VM ID and the inventory. The key is compared against that pool's file only, with `CryptographicOperations.FixedTimeEquals` on UTF-8 bytes. Keys come from a CSPRNG (v4 GUIDs, 122 bits). The cache is keyed by the pool's path. A key from pool A is never compared against pool B. Requests and `PoolKey` redact keys in `ToString`, and no request object is logged.

These were checked and are fine:
- A duplicate `authKey`, or one with different casing (`AUTHKEY`), resolves last-wins to a single value that is then compared.
- A non-string `authKey` is `invalidMessage`, and `null` is `missingKey`.
- A request type that doesn't implement `IAuthenticatedRequest` gets a null key, so it fails closed.
- A duplicate `type` picks one record type, and the dispatcher branches on that same object, so it can't be used to confuse the dispatcher.

The main problems:

1. **Availability (High).** The lockout is per VM and also refuses requests that carry the **valid** key. Any unprivileged pod can therefore lock its node's CSI out of storage for as long as it likes, with no key at all (AUTH-002).
2. **Bypass (Medium).** `CallerContext.IsAuthorisedFor` passes when no pool was authorised (fails open). The dispatcher's "refused" path then calls the handshake handler with exactly such a context. If the inventory flips from refused to assigned between the two reads, a handshake with **no key** returns the full handshake: pool name, folder path, quota and usage, attached disks, host FQDN and cluster-config hash (AUTH-001, probe-confirmed).
3. **Robustness (Medium).** `_pool.json` is created and rotated by writing in place. A crash or failover mid-write leaves an empty or truncated file. That is a permanent `poolKeyUnavailable` for the whole cluster, and the CLI refuses to repair it (AUTH-003).

The rest are Low or Info hardening items.

Overall risk: **Medium-High** until AUTH-002 and AUTH-001 are fixed. Neither leaks a key or allows a cross-pool action, but AUTH-002 is a trivial denial of service from inside the threat model the feature was built for: hostile pods.

| Severity | Count |
|---|---|
| Critical | 0 |
| High | 1 |
| Medium | 2 |
| Low | 6 |
| Info | 4 |

---

## Findings

### AUTH-002 (High): Per-VM lockout lets any pod deny its node's CSI all storage operations, even with the valid key

**Where:**
- `src/HyperVolume.Agent/Auth/RequestAuthoriser.cs:35-39`: the rate limit is checked first and refuses everything, including the correct key.
- `src/HyperVolume.Agent/Auth/RequestAuthoriser.cs:79-82`: `missingKey` counts as a failure.
- `src/HyperVolume.Agent/Auth/AuthFailureTracker.cs:72-77`: lockout of the whole VM.
- `src/HyperVolume.Agent/Sockets/ConnectionSession.cs:62-67`: the connection is closed after 3 `rateLimited` replies.

**What's wrong:** Failures are counted per caller VM ID, and the VM ID is shared by every process on the node VM. That is the exact premise of this feature: vsock isn't namespaced. Once a VM has more than 5 failures in a minute, every request from that VM is refused for a minute **before** its key is looked at. The CSI node plugin presenting the correct key is refused too. `ConnectionSessionTests.RateLimitedConnection_IsClosedAfterThreeRateLimitedReplies…` sends a handshake with the valid key and asserts that it is refused, so the tests lock this behaviour in.

**Failure scenario:** An unprivileged pod on node VM N (no Secret, no privileges, just `AF_VSOCK`) sends 6 × `{"type":"handshake"}` every 60 s. N is rate-limited essentially all the time. `NodeStage`/attach, detach, resize and delete from N's CSI pods all get `unauthorized/rateLimited`. Volumes can't be attached or detached on N, and stateful pods can't start or move off it. A misconfigured monitoring sidecar doing the same by accident has the same effect.

**Recommended fix:** Rate limiting should throttle *failing* requests, not lock out the VM. Brute force is not a real threat against a 122-bit key; the limiter mainly exists for log noise and cost. Options:
- (a) Always evaluate the key. Accept a matching key even while the VM is limited, and return `rateLimited` only for requests that would otherwise fail. Note: this does make the lockout no barrier to guessing, but a guessing attack is infeasible at 2^122 anyway.
- (b) Apply the limit per connection: close a connection after N failures and add a short delay before replying to a failure. Keep a per-VM counter only for throttling the logs.
- (c) Don't count `missingKey` towards the lockout. That helps a little, but an attacker can simply send a wrong key instead.

Update CLAUDE.md's "Abuse handling" to match.

**Test that fails before and passes after:** VM X sends 6 × `capacity` with `"wrong"`, then `capacity` with the correct key. Assert that the reply is `CapacityResponse`, not `unauthorized/rateLimited`. Also assert that a further `"wrong"` attempt is still `rateLimited` (or that the connection closes).

---

### AUTH-001 (Medium): Handshake bypass with no key when the inventory flips from refused to assigned (fail-open `IsAuthorisedFor`) (probe-confirmed)

**Where:**
- `src/HyperVolume.Agent/Handlers/CallerContext.cs:12`: `IsAuthorisedFor` returns `true` when `AuthorisedPool is null`.
- `src/HyperVolume.Agent/Handlers/RequestDispatcher.cs:38-42`: a refused VM's handshake goes to `handshake.Handle(refusedHandshake, caller)` with the unauthorised `caller` (`AuthorisedPool == null`).
- `src/HyperVolume.Agent/Handlers/HandshakeHandler.cs:26-31, 46-51` (approx.): the handler reads the inventory again. Its `IsAuthorisedFor` guard passes for a null pool, and the `vm is null` branch also returns a full `HandshakeResponse`.
- `src/HyperVolume.Agent/Handlers/CallerPools.cs:29` has the same fail-open pattern. It is reached only through authorised paths today.

**What's wrong:** The defence-in-depth check fails open, and one production path hands handlers an unauthorised context. The authoriser and the handshake handler each read `inventory.Current` separately. If the reconciler publishes a snapshot between the two reads in which the VM is now `PoolAssigned`, the handler returns the full assigned handshake. Requests from refused VMs are neither counted nor rate-limited, so a pod can make thousands of handshake attempts per second to hit the window.

**Failure scenario:** Node VM N is refused, for example with `NoPool` or `ConflictingTags` while an admin is fixing its Notes tag, or because the allow-list is being edited. A pod on N loops on `{"type":"handshake"}` with no key. On the reconcile cycle that assigns N to pool `prod`, a request that went down the refused branch gets back a `handshake` response containing:
- `pool.name`, `pool.path`, `quotaGB` and usage
- the attached disks with their host paths
- `hostFqdn`, `storageId`
- `clusterConfig.hash`
- sync warnings that name other hosts

All without a key. It also triggers `poolFolders.Ensure`. In the variant where the VM disappears from the inventory between the two reads, the `inventoryReady:false` response still carries `hostFqdn`, `storageId` and the cluster-config status.

Probe: an `IVolumeInventory` that returns refused on its first read and assigned afterwards. Through the dispatcher, `{"type":"handshake"}` returned `HandshakeResponse` with `"pool":{"name":"secret-pool",…,"quotaGB":50}`.

**Recommended fix:**
- Make `IsAuthorisedFor` fail closed: `AuthorisedPool is not null && string.Equals(...)`.
- In the dispatcher's `PoolRefused` branch, build the `HandshakeRefusedResponse` directly from the `refused` value the authoriser returned (add a `HandshakeHandler.Refused(PoolRefused, CallerContext)` helper). Never call `Handle` with an unauthorised context.
- Optionally, pass the authoriser's snapshot or assignment into the handlers so that each request uses a single inventory read.

**Test that fails before and passes after:** Use a flipping `IVolumeInventory` (first read refused, then assigned). Send `{"type":"handshake"}` with no key and assert that the reply is `HandshakeRefusedResponse` or `unauthorized`, never `HandshakeResponse`. Also test that `new CallerContext(vm).IsAuthorisedFor("x")` is `false`, and that `CallerPools.Resolve(new CallerContext(vm))` returns an error.

---

### AUTH-003 (Medium): `_pool.json` is written in place, so a crash mid-write permanently disables the pool

**Where:**
- `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:116-119`: create is `CreateNew` followed by `Write`.
- `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:154-165`, with `Write` at `250-257`: rotate does `SetLength(0)`, then `Write`, then `Flush`.
- `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:68-72, 156-158`: an empty file is reported unreadable.
- `src/HyperVolume.Agent/Auth/AuthCommand.cs:138-140, 193-194`: the CLI refuses to repair it.

**What's wrong:** Neither create nor rotate is atomic. Two cases:
- **Create:** a crash, power loss or CSV owner failover after `CreateNew` but before the data is durable leaves a 0-byte file. If the crash happens mid-write, the file holds partial JSON.
- **Rotate:** truncating and then rewriting the only copy means that a crash between `SetLength(0)` and the flush loses **both** the old key and the new one. The new key was never printed.

In either case every request for that pool gets `poolKeyUnavailable` from then on. Both `auth init` and `auth rotate-key` refuse the file. The only recovery is to delete it by hand, which makes the agent mint a fresh key that then has to be pushed to every node's Secret. The design says a crash should give a retryable error and never a permanent one, but here it is permanent.

**Failure scenario:** An admin runs `auth rotate-key --confirm` on host A. A cluster failover or reboot happens during the write (a 4 KB write-through on a CSV that is in redirected I/O can take a while). `_pool.json` is left empty. All of cluster `prod`'s CSI requests on every host get `poolKeyUnavailable`. With a write-through `CreateNew`, the empty-file case is also realistic when a CSV pauses during first-use creation. Probe: an empty `_pool.json` gives `poolKeyUnavailable`, and `PoolKeyFiles.Create` returns `PoolKeyUnreadable("… is empty")`, so it never recovers. **Verify on a real host** how CSV failover affects write-through truncate-and-write.

**Recommended fix:**
- **Create:** write the full content to a unique temp file in the pool folder (flush to disk), then call `File.Move(temp, path, overwrite: false)`. The loser of a race gets an `IOException` and reads the winner's file. This is the same pattern the agent already uses to seed `cluster.json`. Readers never see an empty file.
- **Rotate:** keep the `FileShare.None` handle as the lock, write the new content to a temp file, then call `File.Replace(temp, path, backup)` or `MoveFileEx(REPLACE_EXISTING | WRITE_THROUGH)`. Alternatively, take a sibling lock file such as `_pool.lock` (`FileShare.None` + `DeleteOnClose`, like `_quota.lock`) and do temp + replace under it. Keep `_pool.json.bak` (with the same ACL) so a human can recover.

**Test that fails before and passes after:** Add a write hook to `PoolKeyFiles` (for example an injectable `Stream` wrapper that throws after `SetLength(0)`). Run `Rotate` with it and assert that `Read` still returns the old key (`PoolKeyFound`). For create, simulate a throw after the file is opened and assert that no `_pool.json` exists, so the next `Create` succeeds.

---

### AUTH-004 (Low): A duplicate property in `_pool.json` escapes as `ArgumentException`, giving `internalError`, an Error log per request, and CLI crashes (probe-confirmed)

**Where:** `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:198-203` (only `JsonException` is caught) and `238-248` (`obj[name]` is what throws).

**What's wrong:** `JsonNode.Parse` builds the `JsonObject` lazily. A duplicate key such as `"authKey"` twice throws `ArgumentException` ("An item with the same key has already been added") on the first indexer access, which is outside the `try`. The consequences:
- `PoolKeyStore.Get` → `RequestAuthoriser` → the dispatcher's catch-all returns `internalError` instead of the retryable `poolKeyUnavailable`. The client sees a non-retryable code.
- The exception is logged at **Error with a stack trace on every request**, instead of once per version of the file, and nothing is cached.
- `auth rotate-key` and `auth show-key` die with an unhandled exception.
- `auth list` aborts on the first such pool and hides every pool after it.

**Failure scenario:** An admin hand-edits `_pool.json`, for example pasting a key on a new line, and leaves a duplicate `"authKey"`. The probe showed 3 requests giving 3 × `internalError`, 3 dispatcher Error entries, 0 key-store entries, and `Rotate` throwing `ArgumentException`.

**Recommended fix:** Parse with `JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false })`, or catch `ArgumentException`/`InvalidOperationException` as well and map them to `PoolKeyUnreadable("duplicate property")`. Wrap the per-pool work in `RunList` so that one bad pool doesn't abort the listing.

**Test that fails before and passes after:** Add a `{"authKey":"a…","authKey":"b…","authKeyCreatedUtc":"…"}` theory row to `UnreadableKeyFile_GivesPoolKeyUnavailable_IsLoggedOnce_AndIsNeverOverwritten`. Also add an `AuthCommandTests` case where `auth list`, with one such pool and one good pool, exits 0 and lists both.

---

### AUTH-005 (Low): Malformed and unknown messages skip the failure tracker, are logged unthrottled, and echo part of the presented `authKey`

**Where:** `src/HyperVolume.Agent/Handlers/RequestDispatcher.cs:20, 75-78`, with the messages coming from `src/HyperVolume.Protocol/ProtocolCodec.cs:49, 95`.

**What's wrong:**
- **Log flooding:** every message that can't be decoded (invalid JSON, unknown `type`, wrong field types) is logged at **Warning** with no rate limit. It doesn't count as an auth failure, never produces `rateLimited`, and so never triggers the 3-strikes connection close. Any pod can write Warning lines as fast as it can send. Serilog's `FileSizeLimitMB`/`RetainedFileCount` then rotates out the real auth-failure audit trail. The feature's "failures logged at most once per minute per VM" guarantee is easy to sidestep.
- **Key fragments in errors:** `Utf8JsonReader` error text quotes the offending character and byte position. A probe of `{"type":"capacity","authKey":"abcdefgh\q"}` gave `'q' is an invalid escapable character … BytePositionInLine: 39`. That puts one character of the presented key, and its position, into the agent log and into the reply. The invariant is "never log any part of a key". Here the key is the client's own, but a buggy legitimate client can leak real key characters this way. The test `NoKey_EverAppearsInTheLogs` only looks for 8-character substrings, so it can't catch this.

**Failure scenario:** A pod sends `not json\n` in a loop. With `FileSizeLimitMB=50, RetainedFileCount=14`, the log volume fills in minutes and the earlier `invalidKey`/rate-limit Warnings are deleted.

**Recommended fix:**
- Count decode failures from a VM in the same tracker, or a sibling one, and throttle their logs once per minute per VM with a suppressed count, the same way auth failures are handled.
- Close the connection after N protocol errors.
- Log only the `ErrorCode` and a generic description at Warning, never the raw `JsonException.Message`. Keep the detailed message for Debug only, or drop it.

**Test that fails before and passes after:**
- Send 100 × `not json` from one VM and assert at most 1–2 Warning entries in `DispatcherLog`.
- Send `{"type":"capacity","authKey":"<key with \q at position 9>"}` and assert that no character of the key at that position (or a 2-character window around it) appears in any log message.

---

### AUTH-006 (Low): The ACL check looks only at read rights, and only when the file is created

**Where:** `src/HyperVolume.Agent/Auth/PoolKeyAcl.cs:31, 43-47`; `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:63-66` (checked only on `Created: true`); `src/HyperVolume.Agent/Pools/PoolFolders.cs:63-69` (a key created in an existing folder inherits whatever ACL that folder has).

**What's wrong:**
- `ReadRights` covers only `ReadData | GENERIC_READ | GENERIC_ALL`. A principal granted `WriteData`/`AppendData`, `ChangePermissions` (WRITE_DAC), `TakeOwnership` or `GENERIC_WRITE` without read access is not reported. With write access you can replace the key with one you know and so act as the pool. With WRITE_DAC or WRITE_OWNER you can grant yourself read.
- Existing key files, and pool folders whose ACL changes later, are never re-checked.

This matters for local principals on the host, not for guests, so the severity is Low.

**Failure scenario:** A pool folder that someone made by hand or with a script has `BUILTIN\Users: Write` (create files/write data) but no read. The agent creates `_pool.json` there and reports `PoolKeyAclRestricted`. A local non-admin overwrites the file with `{"authKey":"attacker-chosen",…}`. Within one request the cache picks up the new key, and any VM in that pool that presents the attacker's key is authorised. **Verify on a real host** that `Users: Write` is inherited by the file as described.

**Recommended fix:** Treat any Allow ACE for a principal other than SYSTEM or Administrators that grants read, write, append, delete, WRITE_DAC, WRITE_OWNER or any GENERIC right as "too open". Also check the owner SID. Re-check when `PoolKeyStore` loads a new version of the file, with the log throttled per version. Report `auth list` results with an ACL column.

**Test that fails before and passes after:** In `PoolKeyAclWindowsTests` (Windows only), add an ACE that grants `Users` `WriteData` only and assert `PoolKeyAclTooOpen`. Add a `PoolKeyStore` test with a fake verifier returning `TooOpen` for an *existing* file, and assert that the Error is logged on first load.

---

### AUTH-007 (Low): Rotating again within the grace period silently drops the still-valid previous key

**Where:** `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:163` and `src/HyperVolume.Agent/Auth/AuthCommand.cs:175-189`.

**What's wrong:** `Rotate` always sets `previous = current`. If the previous key from the last rotation is still in grace, it is discarded at once, with no warning or confirmation.

**Failure scenario:** An admin rotates (K1→K2, 60 min grace), finds a typo in the Secret, and rotates again 10 minutes later (K2→K3). Nodes still on K1, because the Secret hadn't propagated yet, are refused immediately with `invalidKey`. Because of AUTH-002, they are then locked out.

**Recommended fix:** Refuse to rotate while `PreviousInGrace(now)` unless `--force` is given, and say until when the previous key is in grace. Alternatively, print a prominent warning naming the expiry that is being cut short.

**Test that fails before and passes after:** Run `auth rotate-key --confirm` twice within the grace period. Assert that the second exits 2 (or 1) and leaves the file unchanged, and that adding `--force` performs the rotation.

---

### AUTH-008 (Low): `--pool _default` / `--pool default` address an ordinary pool, not the default pool

**Where:** `src/HyperVolume.Agent/Auth/AuthCommand.cs:88` (`PoolNames.Normalise` strips leading `_`); `src/HyperVolume.Agent/Pools/PoolNames.cs:19`.

**What's wrong:** The default pool lives in `_default` and the CLI reaches it only when `--pool` is omitted. An admin who types `--pool _default`, which is the folder name they can see on disk, or `--pool default`, gets the ordinary pool `default`. `auth init --pool default` creates a stray `default` folder with its own key. `show-key --pool _default` prints that key or reports "no key yet".

**Failure scenario:** An admin runs `auth init --pool _default` and then `auth show-key --pool _default`, and puts the printed key into the default cluster's Secret. Every node in the default pool gets `invalidKey`, then `rateLimited` (see AUTH-002).

**Recommended fix:** When the input starts with `_`, or normalises to `default`, refuse with exit 2 and explain: "the default pool is selected by omitting --pool; 'default' is a separate pool. Use --pool default --allow-ordinary-default to mean it." Alternatively, print which folder will be used before acting.

**Test that fails before and passes after:** `Auth("show-key", "--pool", "_default")` returns `ExitUsage`, and its error text mentions omitting `--pool`. `Auth("init", "--pool", "default")` doesn't create a `default` folder without the explicit flag.

---

### AUTH-009 (Low): The lockout uses the wall clock

**Where:** `src/HyperVolume.Agent/Auth/AuthFailureTracker.cs:34-48, 54-77`, which uses `timeProvider.GetUtcNow()`.

**What's wrong:** `LimitedUntil` and the failure window use wall-clock time. If the host clock steps backwards (an NTP/domain-time correction, or a VM-host clock fix), `now < until` stays true for the size of the step plus a minute. A forward step ends the lockout early. Combined with AUTH-002, a backward step of an hour locks a node out for an hour.

**Failure scenario:** A node is rate-limited at 10:00:30 (`until` = 10:01:30). Time sync then steps the host clock back to 09:00:30, and the node is refused until 10:01:30 on the new clock, which is 61 minutes.

**Recommended fix:** Use `timeProvider.GetTimestamp()` / `GetElapsedTime` (monotonic) for the window and the lockout. `ManualTimeProvider` presumably advances both, so the existing tests keep working.

**Test that fails before and passes after:** This needs a `TimeProvider` fake whose `GetUtcNow` can step backwards while `GetTimestamp` keeps advancing. Lock a VM out, step `UtcNow` back one hour, advance the monotonic clock 60 s, and assert that the VM is no longer limited.

---

### AUTH-010 (Info): Key redaction depends only on `ToString`

**Where:** `src/HyperVolume.Protocol/Auth.cs:11-14`; `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:12-24`.

**What's wrong:** No current log call leaks a key (checked: no `{@…}` destructuring, and no request objects are logged). Still, the protection is only `ToString`. Any of these would emit `AuthKey.Value` / `PoolKey.AuthKey` in full:
- Serilog structured destructuring (`{@Request}`)
- `ProtocolCodec.Encode(request)` in a debug log
- an exception `Data` dump
- `JsonSerializer.Serialize(poolKey)`

**Scenario:** A future debugging change such as `logger.LogDebug("Request {@Request}", request)` writes keys to disk.

**Recommended fix:** Register a Serilog destructuring policy for `AuthKey` and `PoolKey` that emits `[redacted]`. Add an architecture test that greps `src/` for `{@` and for `Encode(` inside log calls. Consider holding the value in a non-public field with an explicit `Reveal()` accessor.

**Suggested test:** Build the real Serilog logger with an in-memory sink. Log `"{@R}"` with a `CreateVolumeRequest` carrying a key, and assert that the key is absent. This fails today and passes once the policy is added.

---

### AUTH-011 (Info): Synchronous `Thread.Sleep` retries on the request path, with no single-flight

**Where:** `src/HyperVolume.Agent/Auth/PoolKeyFiles.cs:63-98, 271`; `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:28-34`.

**What's wrong:** While a key file is busy (another host is rotating it) or empty, every concurrent request for that pool re-reads it with up to 5 `Thread.Sleep` back-offs (about 0.1–0.8 s each), blocking thread-pool threads inside the async dispatcher. The probe measured 520 ms for the first request against an empty file. Busy results are not cached, so N concurrent requests produce N sleeping threads.

**Recommended fix:** Make the read async (`Task.Delay`). Collapse concurrent reloads of the same path (single-flight `Lazy<Task>` per path and version). Briefly cache `Busy` (for about 1 s).

**Suggested test:** With a `FileShare.None` handle held on `_pool.json`, fire 50 concurrent `capacity` requests and assert they complete in less than 50 × the back-off time. This needs a time-bounded assertion.

---

### AUTH-012 (Info): The cache validator is last-write time + length, and every rotated file has the same length

**Where:** `src/HyperVolume.Agent/Auth/PoolKeyStore.cs:22-34`.

**What's wrong:** Rotated files are always the same length: a GUID key, a GUID previous key, and fixed-width `o` timestamps. Change detection therefore rests entirely on `LastWriteTimeUtc`. NTFS has 100 ns resolution, so this is fine locally. Two things are less certain:
- **CSV:** how quickly a rotation done on the coordinator or another node becomes visible in `FileInfo.LastWriteTimeUtc` (metadata caching, redirected I/O). **Verify on a real host.**
- **Restores:** copying or restoring a file (`copy`, `robocopy /COPY:T`) preserves the source's mtime, so restoring a backup whose mtime and length happen to match a cached entry would go unnoticed.

The test `KeyChangedByAnotherHost_IsPickedUpWithoutRestart` hides this by pushing the mtime 5 s ahead.

**Recommended fix:** Add the file's creation time and file ID (`GetFileInformationByHandle`) to the validator, or simply re-read the file at most every N seconds. It is under 300 bytes, so a periodic re-read is cheap.

**Suggested test:** Rewrite the file with a different key but the same length, then reset `LastWriteTimeUtc` to the cached value. Assert that the new key is used (with a file-ID/creation-time validator or a TTL). This fails today.

---

### AUTH-013 (Info): Unauthenticated callers learn some host and pool state

**Where:**
- `src/HyperVolume.Agent/Auth/RequestAuthoriser.cs:41-77`: `notReady`, `poolRefused`/`handshakeRefused`, `vhdRootUnavailable` and `poolKeyUnavailable` are all returned **before** the key is checked.
- `src/HyperVolume.Agent/Handlers/HandshakeHandler.cs:36-44`: `handshakeRefused` includes `hostName`.

**What's wrong:** This follows the documented design: retryable errors are never turned into `unauthorized`. Still, a keyless pod can find out whether its VM is in the inventory, the refusal reason and message, the Hyper-V host name, whether the root is up, and whether its pool's key file is broken. This is low-value information, but it is more than "ping".

**Recommended fix:** Decide deliberately. Either keep it and document it, or return a generic `unauthorized` to keyless requests whenever the key file *is* readable, and drop `hostName` from `handshakeRefused`.

**Suggested test:** Pin the chosen behaviour with a test that sends a keyless handshake from a refused VM and asserts exactly which fields come back.

---

## Test gaps

1. **No test for the fail-open path (AUTH-001).** `PoolChangedAfterAuthorisation_IsNotReady` only passes explicit non-null `AuthorisedPool` values. Nothing covers `AuthorisedPool == null`, the dispatcher's refused→handshake branch, or an inventory that flips between the authoriser's and the handler's reads.
2. **The log-leak test is weaker than the invariant.**
   - `NoKey_EverAppearsInTheLogs` checks only 8-character substrings ("not even partially" is the stated rule).
   - `ListLogger` throws away the `Exception` (`TestSupport.cs:340-345`), so exception messages and stack traces are never checked.
   - The `PoolFolders` logger isn't captured, and Serilog (the production sink) isn't exercised.
3. **The rate-limit DoS is asserted as correct behaviour.** `ConnectionSessionTests.RateLimitedConnection…` and `SixFailuresInAMinute…` assert that the valid key is refused during a lockout (see AUTH-002). Nothing checks a co-tenant scenario.
4. **No crash or partial-write tests** for create or rotate (AUTH-003). There are no tests for duplicate properties, a >64 KB file, or a BOM-only file either. `auth list` with one broken pool isn't tested (AUTH-004).
5. **The cache test hides granularity** (AUTH-012) by pushing the mtime 5 s ahead. No test rewrites the file with the same length and the same timestamp.
6. **The acceptance assertion is weak.** In `EveryOtherRequest_IsRejectedWithoutTheKey_AndAcceptedWithIt`, any `ErrorResponse` other than `poolKeyUnavailable`/`poolRefused`, for example `internalError` or `notReady`, counts as "accepted".
7. **Cross-host behaviour is only emulated in one process.** `RacingAgents_EndUpWithExactlyOneKey` and `Rotate_WhileAnotherHandleHoldsTheFileExclusively_IsBusy` run in one process on Linux's advisory-lock emulation of `FileShare`. Cross-host `CreateNew` and `FileShare.None` semantics on a CSV are untested: **verify on a real host**, for example with a two-node manual test plan.
8. **CLI argument coverage.** There are no tests for:
   - `--pool ..\x` / `--pool a/b` (the path-traversal guard comes from `PoolNames.Normalise`, which is untested here)
   - `--pool _default` / `default` (AUTH-008)
   - `--grace-minutes 10081` (over the maximum)
   - `--grace-minutes 0` through the CLI
   - repeated `--confirm`
   - rotating again within the grace period (AUTH-007)
9. **No ACL test for write, WRITE_DAC or owner rights** (AUTH-006). The only ACL test is Windows-only and checks a read ACE.
10. **No test for protocol-error flooding or throttling** (AUTH-005), and none for a refused VM spamming handshakes.
11. **Noise:** `PoolChangedAfterAuthorisation_IsNotReady` is `async` with only `await Task.CompletedTask`.
