# HyperVolume

## What this is
Open-source Kubernetes CSI driver for Hyper-V. Each PVC is a VHDX on a Cluster Shared Volume, hot-attached to the k8s node VM's SCSI controller. A Windows service on each Hyper-V host (the Agent) performs disk operations. The CSI node plugin inside each Linux VM talks to its own host's Agent over Hyper-V sockets (AF_VSOCK in the guest, AF_HYPERV in the host): no network, no WinRM, no credentials. The host learns the caller's VM ID from the socket itself, so a VM can only ever request disks for itself.

## Architecture
| Project | Target | Contains |
|---|---|---|
| `src/HyperVolume.Agent` | `net11.0-windows` | Windows Service on each Hyper-V host. `configure` / `config validate` / `storage` commands, bootstrap settings + shared cluster settings (polling manager, custom config provider, last-known-good), host status files, Serilog logging, VHDX root monitor + storage ID, AF_HYPERV listener, request handlers, per-pool authorisation (`Auth/`: pool keys, `auth` commands, rate limiting), pools (names, assignment, folders, quota), lease store, Hyper-V CIM access (`IHyperVHost`), volume reconciler + inventory, volume requests (create/attach/detach/resize/delete), checkpoint chain detection. |
| `src/HyperVolume.Csi` | `net11.0`, Linux | CSI gRPC services (Identity, Controller, Node). Runs in the k8s node VM; formats and mounts disks. |
| `src/HyperVolume.Protocol` | `net11.0` | Wire messages (records + union types), `ProtocolCodec`, STJ source-gen context and union converters. No I/O. |
| `src/HyperVolume.Transport` | `net11.0` | `HyperVServiceId` (port↔GUID), `HyperVolumeSocketEndPoint` (SOCKADDR_HV), `HyperVSockets` (socket factory, constants), NDJSON line reader/writer. |
| `installer/HyperVolume.Installer` | WiX (`WixToolset.Sdk`) | MSI for the agent. Not in the .slnx; built by `build.ps1`. |
| `tests/*.Tests` | `net11.0` / `net11.0-windows` | xUnit tests for Protocol, Transport and Agent. |

References: Agent → Protocol, Transport. Csi → Protocol, Transport. Protocol and Transport reference nothing in-repo.

Data flow:
PVC → CSI `NodeStage` → vsock to CID 2 (host), port 54810 → Agent → Hyper-V WMI `root\virtualization\v2` → VHDX created/attached to the calling VM's SCSI controller → node plugin finds the disk, formats (if new) and mounts.

The CSIDriver uses `attachRequired: false`: there is no ControllerPublish; attach happens in `NodeStage` via the local host's Agent.

## Security invariants (never violate)
- The Agent only acts on the caller VM ID taken from the socket, never on an ID sent in a message. (`CallerContext` is built only from the accepted socket's `RemoteEndPoint` in `HyperVSocketListener`.)
- The Agent only creates, attaches or deletes VHDX files under a configured root folder.
- The Agent only touches VMs on a configured allow-list.
- All Agent operations are idempotent and safe to retry (VMs can live-migrate mid-operation).
- agent.json defines the VHDX root, so `configure` restricts `%ProgramData%\HyperVolume` to SYSTEM + Administrators (Users read-only).
- A `.vhdx` is deleted **only** by an explicit `deleteVolume` request (`VolumeRequestHandler.DeleteAsync`), and only when nothing holds it: no live or unreadable-unexpired lease (the caller's own included: detach first) and no VM on this host has it attached, in any state. Detach is `RemoveResourceSettings` only; the reconciler never deletes a `.vhdx`.
- The agent **never removes, merges, deletes or modifies a checkpoint differencing disk** (`.avhdx`/`.avhd`), and never detaches one from a VM: that would lose the data written since the checkpoint. A human resolves chains (see **Checkpoints**). `CimHyperVHost.RemoveDiskAsync` refuses `.avhdx`/`.avhd` paths as a last guard.
- An Agent only ever touches VMs on its own host. Cross-host coordination happens only through lease files.
- Hyper-V's exclusive VHDX open lock is the last safety net against double attach. Never rely on it on purpose, and never try to work around it.
- **A pool is the trust boundary.** One pool = one Kubernetes cluster. A VM belongs to exactly one pool, and every operation for that VM is confined to its pool's folder. Within a pool, a compromised node can reach other volumes in the same pool; this matches Kubernetes' own threat model, where a compromised node can already reach any volume the scheduler could place on it. Never let an operation cross pools.
- Nothing is ever created under VhdRoot (pool folders included) while the root monitor reports it unavailable: with a CSV offline, a path under `C:\ClusterStorage` can resolve to the system drive.
- Volume names are validated, never sanitised: two different names must never map to the same file.
- Cluster settings are validated in full before they're applied; invalid or partial content never replaces a working configuration. With no cluster settings at all the agent changes nothing (mutating requests refused, reconciler idle).
- **Every request except `ping` needs two factors:** VM identity (socket) → pool, **and** that pool's key in `authKey`. A key never authorises anything outside its own pool. **Never log a key**, any part of it, or its hash (see **Per-pool authorisation**).
- The storage ID is generated once and never overwritten automatically (an unreadable marker makes the root unavailable instead); only `storage regenerate-id --confirm` changes it.

## Platform rules
- Agent is Windows-only. Csi is Linux-only (assembly marked `[SupportedOSPlatform("linux")]`).
- Protocol and Transport must stay cross-platform. In Transport, branch with `OperatingSystem.IsWindows()` / `OperatingSystem.IsLinux()`: AF_HYPERV = 34 (Windows host), AF_VSOCK = 40 (Linux guest).

## Coding conventions
- C# on .NET 11, `LangVersion` latest (set in `Directory.Build.props`; unions work without preview).
- Use union types for operation results and errors; exceptions only for truly unexpected failures.
- File-scoped namespaces; async all the way; no static mutable state; small focused types.
- Shared build properties live in `Directory.Build.props` (including the single product `Version`, used by assemblies, the handshake and the MSI); package versions live in `Directory.Packages.props` (central package management). Don't repeat either in csproj files.
- Warnings are errors.
- **Pre-release protocol rule:** until the first tagged release, `protocolVersion` stays at its current value (**1**) and the wire protocol changes freely: rename, add or remove fields and messages as needed, with no version bumps and no back-compat code. Versioning starts with the first tagged release.

## Commands
From the repo root (PowerShell on Windows; bash for anything Linux-only):
```
dotnet build
dotnet test
./build.ps1                  # test, publish agent (self-contained single-file win-x64), build MSI
./build.ps1 -SkipInstaller   # test + publish only
```
Outputs: `artifacts/publish/agent/HyperVolume.Agent.exe`, `artifacts/msi/HyperVolume.Agent-<version>.msi`.

Local debugging: run the agent exe from a console (it detects it isn't a service). Set `HYPERVOLUME_AGENT_SETTINGS` to use a settings file other than the ProgramData one.

## Agent settings: per-host bootstrap + shared cluster file
Settings are split so every agent in a Hyper-V cluster runs the same configuration:

| File | Where | Holds | Changes need |
|---|---|---|---|
| `agent.json` (bootstrap) | `%ProgramData%\HyperVolume\` on each host | `Agent` (VhdRoot, Port, RootPollIntervalSeconds, ClusterConfigPollSeconds) and `Logging` | an agent restart |
| `cluster.json` (shared) | `<VhdRoot>\_config\` on the CSV | `schemaVersion`, `Pools`, `Leases`, `Reconciler`, `Capacity` | nothing: picked up within `ClusterConfigPollSeconds` |
| `cluster.lastgood.json` | beside `agent.json` | last successfully applied `cluster.json`, byte for byte | (written by the agent) |

Bootstrap (`agent.json`, loaded with Microsoft.Extensions.Configuration, validated by `SettingsValidator.Validate(AgentSettings)`):
```json
{
  "Agent": {
    "VhdRoot": "C:\\ClusterStorage\\Volume1\\hypervolume",
    "Port": 54810,
    "RootPollIntervalSeconds": 15,
    "ClusterConfigPollSeconds": 30,
    "MaxConnectionsPerVm": 16
  },
  "Logging": {
    "Directory": "C:\\ProgramData\\HyperVolume\\logs",
    "MinimumLevel": "Information",
    "RollingInterval": "Day",
    "FileSizeLimitMB": 50,
    "RetainedFileCount": 14
  }
}
```
Cluster (`<VhdRoot>\_config\cluster.json`, `ClusterSettingsLoader`, validated by `SettingsValidator.Validate(ClusterSettings)` incl. `PoolsOptionsValidator`):
```json
{
  "schemaVersion": 1,
  "Leases": { "TtlSeconds": 120, "RenewIntervalSeconds": 30 },
  "Reconciler": { "IntervalSeconds": 10, "AllowedVmNamePatterns": [ "*" ] },
  "Pools": {
    "Default": { "Enabled": true, "QuotaGB": null },
    "AllowImplicit": true,
    "Overrides": [ { "Name": "prod-k3s", "QuotaGB": 2000, "VmNamePatterns": [ "prod-k3s-*" ] } ]
  },
  "Capacity": { "ReservePercent": 10 }
}
```
- `Agent:ClusterConfigPollSeconds` 1–3600, default 30.
- `Agent:MaxConnectionsPerVm` 1–128 (the host-wide connection limit), default 16: see **Wire protocol** (connection limits).
- `schemaVersion` is **required** (int ≥ 1; missing, `{}`, garbage → invalid). Higher than `ClusterSettings.CurrentSchemaVersion` (1) → Warning, known keys still applied. Unknown keys → ignored, Debug log (a reflection walk over the option types finds them).
- `Capacity:ReservePercent` (whole percent, 0–50, default 10): the share of the VHDX root's volume (the CSV) HyperVolume never allocates into, so it can't fill the volume the VMs' own disks live on.
- Validation: `TtlSeconds` 30–3600; `RenewIntervalSeconds` ≥ 1 and ≤ TTL/3; `Reconciler:IntervalSeconds` 1..`RenewIntervalSeconds`; patterns non-empty strings. Patterns use `*`/`?` wildcards, are case-insensitive and must match the whole VM name. Missing key → `["*"]`; explicit `[]` → no VM allowed (`ClusterSettingsLoader.FixEmptyPatterns`, also run as a `PostConfigure`, because the binder drops empty arrays).
- Pools validation (`PoolsOptionsValidator`): every `Pools:Overrides[].Name` goes through `PoolNames.Normalise`. An **invalid** name (missing/null, `con`, `___`, `a_b`, `-bad`, 64+ chars, …) and **duplicate** names after normalisation (`Prod-K3s` + `_prod-k3s`) make the file invalid. All overrides are checked and **every** problem is reported together, each naming the entry's index, its original value and the reason (e.g. `Pools:Overrides[1]:Name 'con' is not a valid pool name: 'con' is a reserved Windows device name.`). `QuotaGB` is null (unlimited) or 1–1048576. Also registered as `IValidateOptions<PoolsOptions>` (defence in depth; the manager never applies invalid data).

**Loading and hot reload (`Cluster/ClusterConfigManager`, `Configuration/ClusterConfigurationProvider`):**
- `ClusterConfigurationProvider` is a custom `ConfigurationProvider` behind its own `IConfiguration`; `AddClusterOptions` binds `Pools`/`Leases`/`Reconciler`/`Capacity` from it with `services.Configure<T>(section)`. The manager validates a file in full, then calls `provider.Apply(data)`: it swaps the provider's `Data` and calls `OnReload()`, which fires the configuration reload token; the options infrastructure (`IOptionsMonitor<T>`) clears its cache, rebinds and raises `OnChange`. Consumers read `CurrentValue` at use: `LeaseStore` (TTL), `PoolCapacity` (reserve), `VolumeRequestHandler`, `PoolCatalog` (rebuilds its snapshot when the options instance changes), `VolumeReconciler` (allow-list, lease timings, and its `PeriodicTimer.Period` for `IntervalSeconds`).
- **Polling only** (no `FileSystemWatcher`: unreliable for edits made from another node of a CSV). Every `ClusterConfigPollSeconds` the file is read and SHA-256 hashed (lowercase hex of the bytes); same hash as applied → nothing. The hash, not the last-write time, decides (a timestamp misses an edit within its resolution or a copy that preserves it; the file is tiny). A changed hash is validated in full; valid → applied; invalid → current config kept, **one** Error listing every problem (the rejected hash is remembered, so it isn't repeated until the content changes again), retried next poll. A torn or partial read fails validation and is simply retried. Never applies partial or invalid data.
- Every apply logs Information with old → new hash and the changed sections; updates `ClusterConfigStatus(Source, Hash, SchemaVersion, AppliedAtUtc)` (`IClusterConfigState`); raises `Applied`; when the source is the shared file, writes `cluster.lastgood.json` atomically (temp + `File.Move(overwrite: true)`).
- **Startup order:** (1) `agent.json`: invalid → Fatal, exit 1 (the only fatal config error); (2) shared `cluster.json` if the root is available and the file valid (seeded first if missing); (3) else `cluster.lastgood.json` with a Warning; (4) else **no config**: no inventory is published, so every request except `ping` gets `notReady` (the authoriser can't resolve the caller's pool); every mutating request (create/attach/detach/resize/delete) returns retryable `clusterConfigUnavailable`, the reconciler takes no actions and publishes no inventory (so capacity/listVolumes are `notReady`). Polling continues; the first valid shared file is applied. On LKG, the shared file replaces it as soon as it's valid (same hash → just switches the source to shared).
- **Seeding:** while the root is available, its marker exists and `cluster.json` is missing, the agent creates it **exclusively**: written to a temp file in `_config`, then `File.Move(overwrite: false)`; the loser of a race gets an IOException and reads the winner's file. Seed = the legacy cluster sections still in the local `agent.json` (pre-split layout; pools and quotas preserved), else built-in defaults (`ClusterSettingsLoader.DefaultDocument()`). Invalid legacy sections → Error and **no** seeding (seeding defaults would silently drop the pools).
- Once `cluster.json` exists, cluster sections in a local `agent.json` are ignored with **one** Warning naming them. The agent never edits `agent.json`.
- **Hot reload scope:** `Pools`, `Capacity`, `Reconciler` (allow-list, interval) and `Leases` (TTL applies on the next acquire/renew) are live. A VM whose pool changes while it has disks attached keeps them: nothing is moved or detached; the reconciler's cross-pool rule (Error, change nothing) applies. Removing a pool never deletes its folder. Bootstrap settings still need a restart.
- `HyperVolume.Agent.exe configure [--vhd-root <path>] [--create-vhd-root] [--port n] [--root-poll-interval s] [--cluster-config-poll s] [--log-directory p] [--log-level l]`: creates `agent.json` (Agent + Logging only) with defaults if missing, otherwise changes only the keys passed (comments, unknown keys and any legacy cluster sections are kept untouched; it never writes an invalid file). Writes the legacy `.hypervolume` marker into VhdRoot if missing; never touches the storage ID or `cluster.json`. `--create-vhd-root` creates the root folder if missing, but only its last segment: the parent (the CSV mount point) must exist. Exit codes: 0 ok, 1 failure, 2 usage.
- `HyperVolume.Agent.exe config validate <path>`: validates with exactly the agent's rules and prints every problem. A file with `schemaVersion` (or without `Agent`/`Logging`) is checked as `cluster.json`, else as a local `agent.json`. Exit 0 valid, 1 invalid/unreadable, 2 usage.
- Missing `agent.json` → agent runs with defaults (root unconfigured) and logs a warning. The default MSI install yields the `_default` pool enabled, no overrides: every VM in `_default` with no further configuration.
- Logging: Serilog rolling file (`agent-YYYYMMDD.log`, rolls by interval and by size, `RetainedFileCount` caps total files). Windows Event Log (source "HyperVolume Agent") gets only start/stop (`AgentLifecycle` category) and Fatal.

## Host status and sync check (`Cluster/HostStatusService`)
- Each agent writes `<VhdRoot>\_hosts\<hostname>.json` atomically (temp + move): `hostName`, `agentVersion`, `appliedConfigHash`, `appliedAtUtc`, `lastHeartbeatUtc`, `storageId`. Written on every apply (and storage ID change) and at least every 5 minutes; only while the root is available and the marker exists.
- Every `ClusterConfigPollSeconds` it reads the other hosts' files. Heartbeat older than 15 minutes → stale, ignored. Unreadable → skipped (Debug).
- Different `appliedConfigHash` on a live host → `ConfigOutOfSync`: Warning at most every 10 minutes, and handshake warning `configOutOfSync` listing hosts and hashes.
- Different `storageId` on a live host → `StorageIdMismatch`: Error at most every 10 minutes, and handshake warning `storageIdMismatch`.

## VHDX root monitor and storage ID
`VhdRootMonitor` (exposed as `IVhdRootState`) checks VhdRoot at startup and every `RootPollIntervalSeconds`. Available = folder exists + contains `.hypervolume` + the marker has (or is given) a storage ID + a probe file can be created. Probes time out after 10 s (hung storage). Logs one startup line, then only transitions. Every volume request calls `IVhdRootState.RequireAvailable()` first and, on `VhdRootUnavailable`, returns its `ToProtocolError()` (`vhdRootUnavailable`). `IVhdRootState.StorageId` is the current ID (null while unavailable).

**Storage ID (`Storage/StorageIds`).** The marker `<VhdRoot>\.hypervolume` is JSON `{storageId, createdUtc, createdByHost, note}`: a UUID generated once, naming this copy of the data.
- **Why it lives with the data, not in config:** the ID identifies the *storage*, so it must travel with it. Every host that mounts the CSV reads the same marker and gets the same ID without coordination; a restored or replicated copy of the root carries its ID with it (so a copy is detectable as a duplicate); and it can't drift through a config edit or a per-host typo. It is never in `cluster.json` or `agent.json`.
- A missing marker is **never** created by the agent (its absence means the root isn't the real, online folder); `configure` writes it.
- Marker present without a `storageId` (legacy empty/plain-text marker, or JSON without the key): the agent upgrades it in place under an exclusive open (`FileShare.None`, `WriteThrough`, re-read after opening, sharing violations retried with jitter), so racing hosts agree on one ID. Logged at Information when assigned, Warning if a running agent sees it change.
- Marker present but **unreadable** (bad JSON, non-UUID `storageId`) → root unavailable with an Error ("needs attention"); never overwritten automatically.
- Handshake `storageId` (null while the root is unavailable). The `_hosts` comparison gives `StorageIdMismatch` (see above).
- `HyperVolume.Agent.exe storage show`: prints ID, created time and creating host (root from `agent.json`). `storage regenerate-id --confirm`: new UUID in the marker (refused without `--confirm`, exit 2; refused on an unreadable or missing marker), logged at Warning in the agent log, and prints that PVs bound to the old ID won't schedule. Only for an intentional copy of a root.

## Volumes: the VHDX root is the database
- **Layout:** `VhdRoot\<poolFolder>\<name>.vhdx` and `<name>.lease` beside it. `<name>` is the CSI volume name; with the default external-provisioner that's `pvc-<uid>`, the same as the Kubernetes PV name, so files on disk match `kubectl get pv`. **The volume ID is the volume name**; names only need to be unique within a pool. Internally a volume is `VolumeKey(Pool, Name)` (logged as `pool/name`).
- Files directly in VhdRoot are not managed (a `.vhdx`/`.lease` there gets one warning per file). Folders that aren't pool folders, subfolders of pool folders and invalid names are ignored (logged once).
- **Reserved prefix:** folders and files starting with `_` belong to HyperVolume. `_default` is the only `_` pool folder. Inside a pool folder, `_pool.json` (the pool's key), `_pool.lock` (key rotation lock) and `_quota.lock` are reserved files (`VolumeFiles.ReservedFiles` / `IsReservedFile`): skipped explicitly by the reconciler scan (so never volumes, leases or orphans), quota usage, listing and checkpoint scans. `_config` (`cluster.json`) and `_hosts` (host status files) are reserved folders (`VolumeFiles.ReservedFolders`): never pools, never scanned for volumes or leases, never listed, never warned about. They are created only while the root is available and its marker exists, with the same SYSTEM + Administrators-only ACL as pool folders (`IPoolFolderCreator`). User pool names have all leading `_` stripped, so they can never reach a reserved folder; volume names starting with `_` are invalid.
- **Volume names** (`VolumeNames.Validate`, validate, never sanitise): 1–128 chars of `[a-z0-9.-]`, starting and ending with `[a-z0-9]`, no `..`, not a Windows device name once any extension is removed (`con`, `con.x`, `nul`, `com3`, `lpt1.tar.gz`). Uppercase is invalid. On disk a name must be valid exactly as written; extensions match case-insensitively. Hyper-V-reported paths have ASCII case folded first (NTFS is case-insensitive).
- `VolumeFiles` owns naming and the "managed disk" test: the disk's parent folder is a pool folder directly under VhdRoot and its file is `<valid name>.vhdx`. Paths are compared case-insensitively after normalising (`\\?\`, `\??\` prefixes stripped, `GetFullPath`, trailing separator trimmed).
- Path length: at startup the reconciler warns if VhdRoot + longest possible pool folder (63 with implicit pools, else the longest configured) + 128 + `.lease` exceeds 240 characters. The MSI default root (37 chars) fits.

## Volume requests (`VolumeRequestHandler`)
- Before any handler runs, `RequestDispatcher` authorises the request (see **Per-pool authorisation**) and sets `CallerContext.AuthorisedPool`; `CallerPools` and the handshake answer `notReady` if the VM's pool changed since. `IsAuthorisedFor` **fails closed** (a context with no `AuthorisedPool` is authorised for nothing, and `HandshakeHandler.Handle` refuses it), and a refused VM's `handshakeRefused` is built from the authoriser's own result (`HandshakeHandler.Refused`): a handler is never called with an unauthorised context, so a reconcile landing between two inventory reads can't leak pool details. Tests that call handlers directly use `TestCallers.Authorised`.
- Prelude for every request: name valid (`invalidArgument`) → cluster settings loaded (`clusterConfigUnavailable`, retry; see Agent settings) → caller's pool from the inventory, by socket VM ID only (`notReady` if unknown, `poolRefused`) → root available (`vhdRootUnavailable`) → pool folder ensured. The path is always `VhdRoot\<caller's pool>\<name>.vhdx`, so a VM can only ever see its own pool's volumes (another pool's volume is `notFound`).
- Each request holds the volume's `VolumeLocks` lock throughout (same lock as the reconciler). Attach/detach/delete also `MarkChangedOnExit`: the reconciler skips a volume changed since its cycle started (its VM listing would be stale and could release a just-taken lease).
- **Checkpoint gates** (attach, detach, resize, delete): see **Checkpoints**. A chained volume is refused with `inCheckpointChain`; attach to a VM with checkpoints with `vmHasCheckpoints`.
- **create** `{name, sizeBytes}`: size 1..64 TiB, rounded up to a whole MiB, minimum 3 MiB. Under the pool's `PoolLocks` lock and the cross-host `PoolQuotaLock` (every pool; held until the create finishes): existing file with the same virtual size → success `created:false` (no quota or space check); different → `alreadyExists`; unreadable → `hyperVError` (never replaced). Then the **quota and space rules** (see Capacity) → `quotaExceeded` / `insufficientSpace`. Dynamic VHDX only (no fixed-size option), 1 MiB blocks, 512/4096 sectors.
- **attach** `{name}`: file missing → `notFound`. Fresh VM list. Already attached to the caller → success `alreadyAttached:true` from that fresh listing (lease ensured). Attached to another running VM here → `volumeInUse`; to an Off VM here → `notReady` (the reconciler detaches it). Lease `TryAcquire` for the caller: another VM's live lease or unexpired corrupt lease → `volumeInUse`. Then, under the per-VM `VmLocks` lock, `AttachDiskAsync`; on `noFreeSlot` or `hyperVError` the lease is released if this request took it. On success the response is built by reading back from Hyper-V (see **Attach response contract**).
- **detach** `{name}`: removes the disk from the **caller only**, then releases the caller's lease. Not attached → success `wasAttached:false`. Another VM's attachment or lease is never touched.
- **resize** `{name, sizeBytes}`: grow only (`invalidArgument` to shrink, same size → `resized:false`). Allowed only while the volume has no live lease or the caller holds it, and no other running VM here has it (`volumeInUse`). The quota and space rules apply to the **increase** only (new − current virtual size), under `PoolLocks` + `PoolQuotaLock` like create. Works online on SCSI; the guest then rescans (`echo 1 > /sys/class/block/sdX/device/rescan`) and grows the filesystem.
- **Cross-host quota lock** (`PoolQuotaLock`): an open handle on `VhdRoot\<pool>\_quota.lock` with `FileShare.None` + `DeleteOnClose`, held from the usage sum until the create/resize has finished, so the next host counts the new size. The CSV enforces share modes cluster-wide (as for lease creation), so only one host holds it. No TTL: a crashed agent or host drops the handle and the lock with it; a leftover file without a handle is not a lock. Busy for 5 s (jittered retries) → `notReady`. Every pool takes it (the CSV space check needs it too, not only quotas). Usage is summed fresh under it, never from the inventory snapshot. The `_` prefix and `.lock` extension keep it out of the volume namespace (the reconciler ignores it).
- **delete** `{name}`: missing → success `deleted:false`. Live/unreadable-unexpired lease (the caller's own included) or attached to any VM here (any state) → `volumeInUse`. Then `File.Delete`; a sharing violation (open on another host) → `volumeInUse` (reported, never worked around). An expired lease counts as gone and is removed after the disk.

## Pools
- One pool = one Kubernetes cluster, and the trust boundary (see Security invariants). The pool folder name is the normalised pool name; the **default pool** lives in `_default` and is reachable **only** by having no assignment, so a one-click install needs no pool configuration.
- **Pool name normalisation** (`PoolNames.Normalise`, the single function for tags and config): trim, reject non-ASCII, lowercase, strip **all** leading `_`, then require `[a-z0-9-]`, 1–63 chars, no leading/trailing `-`, not a device name (`con`, `prn`, `aux`, `nul`, `com1`–`com9`, `lpt1`–`lpt9`). Empty after stripping is invalid. So `_default` → `default` (an ordinary pool in folder `default`), `__x` → `x`, `Prod-K3s` → `prod-k3s`.
- **Assignment** (`PoolCatalog.Assign`, computed by the reconciler for every VM each cycle, kept in the inventory), in priority order:
  0. `Reconciler:AllowedVmNamePatterns` gate → otherwise refused `VmNotAllowed`.
  1. **VM Notes tag** `hypervolume:pool=<name>`: a whitespace-delimited token anywhere in the Notes, case-insensitive key. Two or more tags with different (normalised) values → refused `ConflictingTags` (Error log). An invalid value → refused `InvalidPoolName` (Error log); **never** falls through to patterns or default, so a typo can't land a VM in the wrong pool. A valid tag naming an override uses it; otherwise it's an implicit pool (no quota) if `AllowImplicit`, else refused `PoolNotAllowed`.
  2. First override whose `VmNamePatterns` matches the VM name.
  3. The default pool, if `Pools:Default:Enabled`.
  4. Otherwise refused `NoPool`. A refused VM gets `handshakeRefused` and will be denied every future operation.
- Tag a VM from the host: `Set-VM -Name k8s-node-1 -Notes "hypervolume:pool=prod-k3s"` (keeps working alongside other text in Notes).
- **Folders** (`PoolFolders.Ensure`): created on first use (handshake, or a reconcile cycle with a VM assigned to the pool), only while `IVhdRootState` is available **and** the `.hypervolume` marker still exists at that moment. New folders get an explicit ACL: SYSTEM + BUILTIN\Administrators full control, inheritance disabled, owner BUILTIN\Administrators (best effort; `RestrictedPoolFolderCreator`); Hyper-V grants each VM access to the individual VHDX files it attaches. Creation is logged at Information so a typo'd pool name shows up.
- **Quotas** (enforced on create and resize, see Volume requests; reported in the inventory and handshake): pool usage = sum of each VHDX's **virtual** (maximum) size (`Msvm_ImageManagementService.GetVirtualHardDiskSettingData` → `MaxInternalSize`, cached by path + last-write time), plus actual file size reported separately. `QuotaGB` is in GiB (2^30 bytes); null = unlimited. `PoolQuota.CanAllocate(pool, sizeBytes)` returns `AllocationAllowed(remaining)` | `QuotaExceeded` | `QuotaUsageUnknown` (no inventory yet, or a disk's virtual size couldn't be read). Requests use the live-usage check in `VolumeRequestHandler` instead (an unreadable size there → `notReady`).

## Per-pool authorisation (`Auth/`)
**Why:** vsock isn't network-namespaced. Any process on a node VM that can open an `AF_VSOCK` socket (an ordinary pod included) reaches the agent with the node VM's identity. VM identity proves *which VM* is calling, not *which process*. A secret key per pool, held only by that Kubernetes cluster's CSI pods, proves the caller may act within that pool. So every request except `ping` needs VM identity → pool **and** that pool's key.

**Key file** `<VhdRoot>\<poolFolder>\_pool.json` (`_default\_pool.json` for the default pool): `{authKey, authKeyCreatedUtc, previousAuthKey, previousAuthKeyExpiresUtc}` (`PoolKeyFiles`, record `PoolKey` whose `ToString` redacts keys).
- Created whenever the agent creates a pool folder (`PoolFolders.Ensure` → `PoolKeyStore.Ensure`), and on the first request's key load for an existing folder without one (`PoolKeyStore.GetAsync`, not `PoolFolders.Ensure`), only while the root is available. **Never automatically in a pool folder already in use** (R2-005; any file other than the reserved files and leftover `_pool.json.*.tmp`, e.g. a `.vhdx` or `.lease`): a lost key file there would otherwise silently become a new key and lock the whole cluster out. Instead that pool's requests get `poolKeyUnavailable` and one Error tells the admin to restore the file or run `auth init` (which still creates it) and update the Secret. **Never written in place:** the content is written and flushed (`WriteThrough`) to a unique `_pool.json.<guid>.tmp` in the pool folder, then moved into place, so a crash or CSV failover never leaves an empty or partial key file (which would be a permanent `poolKeyUnavailable`). Create and rotate are serialised across hosts by `<pool folder>\_pool.lock` (an exclusive `FileShare.None` handle, busy retried with jitter; the file is **not** deleted on close, since on Linux unlink-on-close lets a waiter lock an orphaned inode; a file without a handle is not a lock). Create = under the lock, re-check, then `File.Move(temp, path, overwrite: false)`: a racing agent that gets the lock second finds the file and reads it (the lock decides, not the move: a no-overwrite move is atomic on NTFS but check-then-rename in .NET on Linux). A leftover `.tmp` (crash, or a delete that failed) is never read and never a volume, but it holds key material (the then-current key as `previousAuthKey`), so every create and rotate deletes `_pool.json.*.tmp` files older than a minute while holding `_pool.lock` (R2-007; `PoolKeyFiles.SweepStaleTemps`). Keys are `Guid.NewGuid()` (v4, CSPRNG) formatted lowercase with dashes.
- Inherits the pool folder's ACL (SYSTEM + Administrators). **ACL check, fail closed** (R2-004; `IPoolKeyAclVerifier`, `WindowsPoolKeyAclVerifier`, `PoolKeyStore.Vet`), on creation and on **every (re)load** of the file, i.e. at least every `RefreshInterval` (30 s), so an ACL-only change (which touches neither content nor last-write time) is seen too:
  - Key file **owned** by anyone other than SYSTEM/Administrators, or any other principal with an Allow entry granting write, append, delete, WRITE_DAC, WRITE_OWNER, GENERIC_WRITE or GENERIC_ALL (`PoolKeyAclUnsafe`: they could plant a key they know, or grant themselves read), or an ACL that **can't be read** (`PoolKeyAclUnknown`) → the key is **not trusted** (`PoolKeyUntrusted`): that pool's requests get retryable `poolKeyUnavailable`, and an Error names the principals (never the key).
  - Read-only exposure of the key file (read data, generic read/execute; `PoolKeyAclTooOpen`) → Error, key still used.
  - **Pool folder** (`VerifyFolder`): a foreign owner, or an Allow entry applying to the folder itself (not inherit-only) granting create-files, delete-children, delete, WRITE_DAC, WRITE_OWNER or generic write/all (they could delete and replace `_pool.json` without any right on it) → Error, shown in `auth list`; requests are **not** refused for the folder alone.
  - Each problem is logged when it first appears, when it changes and once per new version of the file (not every refresh); Information when it clears. `auth list` shows the file verdict (`ACL ok` / `ACL TOO OPEN` / `ACL UNSAFE, key not trusted` / `ACL unknown, key not trusted`) and the folder verdict.
  - New key files (create and rotate) are given owner BUILTIN\Administrators (best effort, Windows): with the default "object creator" owner policy an elevated admin's `auth init`/`rotate-key` would otherwise write a key file owned by the admin's own account, which the check refuses.
  - **Verify on a real host** what ACL hand-made pool folders and new `_pool.json` files get under a CSV root (inherited ACEs, `CREATOR OWNER`, owner of files the service creates): a non-admin owner would now refuse the pool.
- Unreadable or unparseable (bad JSON, a duplicate property, missing/empty/whitespace `authKey`, bad times, previous key without expiry, empty file) → that pool's requests get retryable `poolKeyUnavailable`, one Error per version of the file; **never overwritten** (`auth init` and `rotate-key` refuse it too). Error messages never quote file content. `PoolKeyUnreadable` is only for reading/parsing an existing file.
- **Write failures are not "unreadable"** (R2-003): a temp file that can't be written (disk full, access denied on the folder) or a failed create move → `PoolKeyWriteFailed`; on rotate, a replace that fails with a sharing violation **or access denied** (Windows reports a reader without `FILE_SHARE_DELETE`, e.g. antivirus or backup, as access denied) is retried with jitter, then `PoolKeyBusy`. The CLI then says the key was **not** rotated and the current key file is intact. No CLI message ever tells the admin to remove `_pool.json` (losing it means a new key and a locked-out cluster); for a genuinely unreadable file it says to repair or restore it and not to delete it. **Verify on a real host** which Win32 error a CSV returns for a replace while another node has the file open.
- Never in `cluster.json` or the root marker.
- `PoolKeyStore` caches by path + last-write time + length, so a key rotated on another host is used on the next request without a restart, **and re-reads the file at least every 30 s anyway** (`PoolKeyStore.RefreshInterval`, monotonic clock): every rotated file has the same length, and a restore/copy can keep the old last-write time. Every refresh re-checks the ACLs (see above). **Verify on a real host** how quickly a rotation on another CSV node shows up in `LastWriteTimeUtc` (the refresh bounds it at 30 s either way). On the request path (R2-002) **all** key-file I/O (the stat, the read via `PoolKeyFiles.ReadAsync`, and creating a missing file) runs in one shared task **on the thread pool**, single-flight per path (concurrent requests share it; it isn't tied to any one request's cancellation), never on the caller's thread. A caller waits at most `PoolKeyStore.DefaultLoadTimeout` (10 s, like the root probe), then gets `PoolKeyBusy` → retryable `poolKeyUnavailable` (one Warning per stuck load); the load carries on and later requests join it, so a hung CSV ties up one thread per pool, not one per request. A caller's own cancellation ends its wait at once. The CLI and create/rotate keep the blocking `Read`.

**Commands** (`AuthCommand`; `--pool` optional everywhere, omitted = default pool, else `PoolNames.Normalise`; a value starting with `_` or normalising to `default` (`_default`, `default`, `DEFAULT`) is refused with exit 2 telling the admin to omit `--pool` for the default pool, since it would otherwise address the ordinary pool `default` (which, as a consequence, the CLI can't manage); every verb needs elevation and an available root: configured, exists, marker readable). Exit 0 ok, 1 failure, 2 usage.
- `auth init [--pool <name>]`: creates the pool folder (restricted ACL) and key if missing. Idempotent; never replaces a key.
- `auth show-key [--pool <name>]`: prints the key, its creation time and `kubectl create secret generic hypervolume-auth -n <namespace> --from-literal=authKey=<key>`.
- `auth rotate-key [--pool <name>] --confirm [--grace-minutes 60] [--force]` (0–10080): new key; the old one becomes `previousAuthKey` until now + grace. **Refused (exit 2) while a previous key is still in its grace period**, naming when grace ends (checked under the lock on the re-read file): rotating again would drop it at once and refuse nodes still on it. `--force` rotates anyway, prints that the older key is no longer accepted and logs a second Warning. Under `_pool.lock` (see Key file) the file is re-read, the new content written to a temp file and moved over `_pool.json` (`overwrite: true`), so a crash leaves the old or the new key, never neither. No `.bak` is kept (the move is atomic, and a backup would keep expired keys on disk). **Verify on a real host** that the replace is atomic on a CSV (including during failover / redirected I/O). Refused without `--confirm` (exit 2). Logged at Warning (pool name only). Prints the new key with a `kubectl … --dry-run=client -o yaml | kubectl apply -f -` example.
- `auth list`: every pool folder, its key creation time, whether a previous key is in its grace period, the key file's ACL check (`ACL ok` / `ACL TOO OPEN: …` / `ACL UNSAFE, key not trusted …` / `ACL unknown, key not trusted …`) and the pool folder's (`folder ACL ok` / `FOLDER ACL TOO OPEN …`). Never prints keys.

**Rotation:** during the grace period the current and previous keys are accepted for that pool only; afterwards only the current one. An expired previous key is dropped whenever the file is written (`PoolKey.WithoutExpiredPrevious`; a rotation always replaces it). A request that authenticates with the previous key during grace is logged once at Information per VM per rotation, naming the VM, so admins can see which nodes haven't picked up the new Secret.

**Request checks** (`RequestAuthoriser`, called by `RequestDispatcher` for every request except `ping`), in order:
1. Caller's pool from the inventory by socket VM ID. Unknown → `notReady`. Refused → the existing refusal (`handshakeRefused` for a handshake, `poolRefused` otherwise).
2. Root available (in-memory monitor state; else retryable `vhdRootUnavailable` with a generic message, never `unauthorized`).
3. No key (missing/empty `authKey`) → `missingKey` (or `rateLimited`) **before any file I/O** (R2-006: a keyless loop must not drive CSV metadata traffic; nothing is created either).
4. Pool folder ensured, key file loaded (else retryable `poolKeyUnavailable`, generic message). For a VM that is currently rate-limited, a key the cached copy (loaded less than `RefreshInterval` ago, `PoolKeyStore.TryGetFresh`) rejects is refused without touching the file; a key it accepts still goes through the normal load, so a stale cache never accepts a key the file no longer has. Trade-off: for up to 30 s after a rotation **with no grace period**, a rate-limited VM's new key can get `rateLimited` (a normal grace period covers this).
5. `KeyComparer.Matches`: `CryptographicOperations.FixedTimeEquals` on UTF-8 bytes, against the current key and, during grace, the previous one.
6. Wrong → `invalidKey` (or `rateLimited` while the VM is throttled, see below). The message points at the `hypervolume-auth` Secret; it never names a pool or says which part was wrong. **The right key is always accepted**, even while the VM is throttled.

**What a caller learns before its key is checked** (decision, AUTH-013): some replies necessarily come before the key comparison, because the key can't be checked without the VM's pool and its readable key file. They say no more than necessary: `notReady` (VM not in the inventory yet), `handshakeRefused`/`poolRefused` with the reason code only (generic message, **no host name**, no pool or tag details: the reconciler logs those for the admin), and the retryable `vhdRootUnavailable` / `poolKeyUnavailable` codes (kept: the CSI needs them to back off and retry) with generic messages (no root path, pool name or folder reason). Host name, FQDN, storage ID, cluster-config status, pool and disks are only ever in replies to a request that passed the key check.

**Abuse handling** (`AuthFailureTracker`): failures (`missingKey`/`invalidKey`) per caller VM ID; more than 5 within 1 minute → that VM is rate-limited for 1 minute: its requests that **fail** authorisation get `rateLimited` instead of `missingKey`/`invalidKey`, and don't count towards a new limit (only towards the log's suppressed count). Requests with the right key are accepted throughout, and other VMs are unaffected: the VM ID is shared by every process on the node VM, so a keyless pod must never be able to lock its node's CSI pods out (brute force is no threat to a 122-bit key; the limit exists to cap log noise and cost). `ConnectionSession` closes a connection after 3 `rateLimited` replies (`ConnectionLimits.MaxRateLimitedResponses`). Failures are logged at Warning (VM name, ID, pool, reason; never the key) at most once per minute per VM with a count of the suppressed ones; the start of a rate limit is logged at Warning too. Successful authorisation is not logged per request. The window, the limit and the log intervals use the **monotonic** clock (`TimeProvider.GetTimestamp`), so a wall-clock step from time sync can't stretch or shorten a limit (key grace periods stay on the wall clock: they are compared across hosts). Tests: `ManualTimeProvider.Advance` moves both clocks, `StepWallClock` only the wall clock.

**Never log a key**, any part of it, or its hash: `AuthKey` (wire type) and `PoolKey` redact themselves in `ToString`, so request records can be formatted safely, and Serilog's `KeyRedactionPolicy` (registered in `LoggingSetup.CoreConfiguration`) redacts them when destructured (`{@Request}`); key-file errors never quote content. Still: never use `{@…}` or `ProtocolCodec.Encode(...)` in a log call in `src/` (a source-scan test enforces both). Tests capture every log and assert no 8-character substring of any key appears.

**Future CSI side (NOT yet implemented in `HyperVolume.Csi`):** each cluster's CSI controller and node pods read their pool's key from the Secret `hypervolume-auth` (key `authKey`), mounted as a file and re-read when it changes (so a rotation needs no pod restart), and send it as `authKey` on every request. `invalidKey` is surfaced as a clear Kubernetes event (pointing at the Secret and `auth show-key`) and retried; `rateLimited` and `poolKeyUnavailable` are retried with backoff.

## Leases
- A lease file `<name>.lease` (JSON) sits beside its disk in the same pool folder; leases are matched to disks by name within that folder. Meaning: "this disk is attached to this VM, and that VM is not off". Leases are owned by the agent, not by CSI: the agent renews them whatever the CSI pod's health. All lease rules apply unchanged within each pool folder.
- Fields: `pool` (folder), `volumeId` (= the volume name), `ownerVmId`, `ownerVmName`, `hostName`, `acquiredUtc`, `renewedUtc`, `expiresUtc`, `generation` (+1 on every owner change; reset to 1 when taking over a corrupt file), `agentVersion`.
- `ILeaseStore` (`LeaseStore`): `TryAcquireAsync`, `RenewAsync`, `ReleaseAsync`, `ReadAsync`, all returning unions. Read-modify-write happens under an exclusive handle (`FileShare.Delete` only, so release can delete while still holding it; `WriteThrough`). A new lease uses `CreateNew`, so the race with another host is decided by the file system. Sharing violations are retried with jitter (5 attempts) and then reported as `LeaseContended`. Every call checks `IVhdRootState` first.
- A corrupt lease (bad JSON, wrong `volumeId` or `pool`, empty owner, generation < 1, empty, or > 64 KB) counts as held until last-write-time + TTL, then can be taken over.
- Expiry uses wall clocks across hosts: **host clocks must be in sync** (domain time / NTP); keep skew well under TTL − RenewInterval.
- Uses `TimeProvider` everywhere (tests: `ManualTimeProvider`).

## Hyper-V access (`IHyperVHost`)
- `CimHyperVHost` uses **Microsoft.Management.Infrastructure** (CIM/MI, `root\virtualization\v2`, local session), not System.Management.
- `GetVirtualMachinesAsync`: realized VMs on this host only (no Planned VMs, no host object); ID, name, mapped state, Notes (`Msvm_VirtualSystemSettingData.Notes` of the realized settings, a `string[]` joined with `\n`), SCSI-attached virtual hard disks (path, controller number, location, controller VMBus ID, WMI InstanceIDs). Controller number = index of the SCSI controller in the VM, ordered by `Address` then InstanceID. Controller numbering, drive → controller resolution and the VMBus ID all come from `ScsiControllerResolver` (shared by the listing and attach; see **Host → guest disk mapping**).
- `GetVirtualDiskInfoAsync(path)`: `Msvm_ImageManagementService.GetVirtualHardDiskSettingData(Path)` → embedded `Msvm_VirtualHardDiskSettingData` (CIM-XML) → `Type` (2 fixed, 3 dynamic, 4 differencing), `ParentPath`, `MaxInternalSize`. `GetVirtualDiskSizeAsync` is the size-only view of it. Read-only.
- Checkpoints per VM (`VirtualMachine.Checkpoints`, `VmCheckpoints(Count, Type)`): `Count` = `Msvm_VirtualSystemSettingData` rows with `VirtualSystemType LIKE 'Microsoft:Hyper-V:Snapshot:%'` (standard, production and recovery checkpoints), grouped by `VirtualSystemIdentifier`; `Type` = the realized VSSD's `UserSnapshotType` (2 Disabled, 3 Production, 4 ProductionOnly, 5 Standard, else Unknown).
- State (`VmStateMapper`): EnabledState 2 Running, **3 Off (the only Off)**, 6/32769 Saved, 9/32768 Paused, 4/10/327xx transitional → Transitioning, else Unknown.
- `RemoveDiskAsync`: `Msvm_VirtualSystemManagementService.RemoveResourceSettings` on the disk SASD, then the drive RASD; job return 4096 polled until done (2 min timeout). Never deletes the file. Refuses `.avhdx`/`.avhd` (`HyperVError`).
- `CreateVirtualDiskAsync(path, size)`: `Msvm_ImageManagementService.CreateVirtualHardDisk` with an embedded `Msvm_VirtualHardDiskSettingData` (Type 3 dynamic, Format 3 VHDX, BlockSize 1 MiB, sectors 512/4096). Embedded instances are serialised with MI's `CimSerializer` (UTF-16 DMTF CIM-XML `<INSTANCE>`).
- `AttachDiskAsync(vmId, path)`: picks a slot by the **SCSI slot rules** (below). Clones the `Microsoft:Definition\…\Default` Synthetic Disk Drive RASD (`Parent` = controller object path, `AddressOnParent`) → `AddResourceSettings` on the realized VSSD; then the default Virtual Hard Disk SASD (`Parent` = new drive, `HostResource` = [path]) → `AddResourceSettings`. If the disk step fails, the empty drive is removed. Callers serialise per VM (`VmLocks`).
- `GetVirtualMachinesAsync` also reports each VM's `ScsiSlotUsage(ControllerCount, UsedSlots)` (`FreeSlots` = controllers × 64 − used), from the same occupancy query attach uses.

## SCSI slot rules
- Only the VM's **existing SCSI** controllers, in controller-number order. IDE is never considered, and the agent **never adds a SCSI controller**.
- Pick the **lowest free location** (0–63) on the first controller that has one. A location is used if **any** RASD sits there (`Msvm_ResourceAllocationSettingData` whose controller, via `Parent` or the InstanceID prefix, is one of the VM's SCSI controllers): disk drives with or without media, DVD drives, anything. Disks (SASDs) live inside a drive and aren't counted again.
- No free location → `NoFreeScsiSlot(controllerCount, attachedCount)` → wire `noFreeSlot`, and the lease taken for this attach is released.
- Slot choice and attach run under the per-VM `VmLocks` lock, so two attaches to one VM can't pick the same slot. If Hyper-V still rejects adding the drive (something outside the agent took the slot), the agent re-scans and retries **once**. If Hyper-V accepted the drive but it can't be found, it never adds a second one.
- Handshake: `scsiControllerCount`, `scsiFreeSlots`, `managedAttachedCount` (HyperVolume disks attached to the caller, any pool), `maxManagedVolumes = managedAttachedCount + scsiFreeSlots`. All null until the inventory includes the caller.

## Capacity, quota and space
- `csvTotalBytes` / `csvFreeBytes`: `GetDiskFreeSpaceEx` on the **pool folder path** (`Win32DiskSpaceProbe`; follows CSV mount points, unlike `DriveInfo`; free = bytes available to the agent's account). `reserveBytes = ReservePercent% × csvTotalBytes`.
- `allocatableBytes = max(0, min(quotaBytes − usedVirtualBytes [only if a quota is set], csvFreeBytes − reserveBytes))`.
- **create / resize** (`PoolCapacity.Check`, for resize the increase only): over quota → `quotaExceeded` (message has requested, remaining and quota bytes); `csvFreeBytes − reserveBytes ≤ 0` → `insufficientSpace`. VHDXs are dynamic, so a disk's virtual size is not required to fit in free space (overcommit is allowed while there's any space beyond the reserve). Usage unreadable (quota pools) or free space unreadable → `notReady`.
- `capacity` request: caller's pool only; usage summed live from the pool folder (unreadable virtual size → `notReady`).

## List volumes
- `listVolumes {maxEntries?, startingToken?}` → `volumeList {pool, volumes, nextToken}`. Caller's pool only; valid `<name>.vhdx` files in its folder, sorted by name (ordinal). Leases without a `.vhdx`, `_`-prefixed files and invalid names are skipped.
- Each entry: `name`, `path`, `virtualSizeBytes` (null if unreadable), `fileSizeBytes`, `leaseOwnerVmId`, `leaseOwnerVmName`, `leaseOwnerHostName`, `leaseExpiresUtc` (all null without a lease file), `attached`, `inCheckpointChain`, `checkpointChildCount` (checkpoint files in the pool folder that descend from the volume, confirmed through WMI; see **Checkpoints**).
- **Attachment comes from lease files, not WMI**: this agent only sees its own host's VMs, but lease files on the CSV cover the cluster. `attached` = an unexpired lease exists (an expired one still shows its owner, with `attached:false`; a corrupt one counts as held until last write + TTL, with null owner fields).
- Paging: `maxEntries` null or 0 → 1000; above 1000 → 1000; negative → `invalidArgument`. `nextToken` = base64url(`after:<last returned name>`), null on the last page. A token that doesn't decode to that format with a valid volume name → `invalidToken`. A token naming a since-deleted volume still works (listing resumes after that name).

## Future CSI mapping (NOT yet implemented in `HyperVolume.Csi`)
- `capacity` → CSI `GetCapacity` (`available_capacity = allocatableBytes`).
- `listVolumes` → CSI `ListVolumes` (`published_node_ids` from the lease owners; paging tokens passed through).
- handshake `maxManagedVolumes` → CSI `NodeGetInfo.max_volumes_per_node`.
- `ResizeVirtualDiskAsync(path, size)`: `Msvm_ImageManagementService.ResizeVirtualHardDisk(Path, MaxInternalSize)`.

## Future: CSI topology (storage ID)
Design decision, NOT yet implemented in `HyperVolume.Csi`. The agent side (storage ID in the marker, handshake `storageId`) is done.
- **Problem:** a Kubernetes cluster may span node VMs that can't all reach the same storage: several Hyper-V failover clusters, standalone hosts, or several CSVs. A HyperVolume disk lives under one VHDX root and can only be attached to VMs on hosts that mount that root. Without topology, Kubernetes could schedule a pod onto a node that can never attach its volume.
- **Topology key:** `csi.hypervolume.io/storage` = the VHDX root's **storage ID** from the handshake. No failover-cluster name is needed (and the agent doesn't report one).
- **Rationale:** the storage ID names exactly what matters, "which hosts can reach this data": every host mounting the CSV reads the same marker, so they share a segment automatically; a standalone host's local root gets its own ID, pinning its volumes to it; two roots on one Hyper-V cluster (two CSVs) are two segments, which a cluster name couldn't express. It needs no WMI cluster queries, works the same on standalone hosts, and survives cluster renames. It's stored with the data (see **VHDX root monitor and storage ID**), so it can't drift through configuration.
- **CSI design (when the driver is built):**
  - The plugin declares the `VOLUME_ACCESSIBILITY_CONSTRAINTS` capability.
  - `NodeGetInfo` returns `accessible_topology` `{csi.hypervolume.io/storage: <storageId>}` from the node's handshake (no storage ID → the plugin isn't ready; don't register a node without a segment).
  - `CreateVolume` honours the request's topology requirement (preferred segments first) and returns the volume's `accessible_topology` = the storage ID of the root it was created on.
  - The StorageClass uses `volumeBindingMode: WaitForFirstConsumer`, so the pod is scheduled first and the volume is created where that node can reach it.
  - A controller can only create volumes on its local agent's root. If the requested topology doesn't include its storage ID, return `ResourceExhausted` so the provisioner retries elsewhere. Each storage domain (storage ID) needs a controller replica able to serve it (one controller per segment, or replicas spread across segments).
- **Topology changes:** PV node affinity is immutable once the PV exists. The node plugin re-checks the storage ID through the handshake (periodically and on reconnect) and restarts itself when it changes, so the kubelet re-registers the node with the new `accessible_topology`; volumes bound to the old ID won't schedule on it any more (that is the point of `storage regenerate-id`'s warning).
- **Duplicates:** a copied root (restored backup, storage replication, cloned CSV) carries the same storage ID. If both copies are mounted live, Kubernetes would treat them as one segment and attach "the same" volume from two different copies. Run `HyperVolume.Agent.exe storage regenerate-id --confirm` on the copy before using it, and **never run two live roots with the same storage ID**. Hosts that see a different ID in another live host's `_hosts` file report `StorageIdMismatch`.
- **Why it matters even for single-cluster users:** with one segment it's harmless, and it makes standalone hosts and multi-CSV setups correct without extra configuration.

## Volume reconciler
`VolumeReconciler` (BackgroundService) waits for the first root check and the first cluster-config load, then runs every `Reconciler:IntervalSeconds` (live: the timer period follows a `cluster.json` change), one cycle at a time. With no cluster settings at all (`ClusterConfigSource.None`) a cycle does nothing and publishes no inventory (Warning once, Information when it resumes); each volume is handled under its own `VolumeLocks` semaphore (volume requests take the same lock; volumes changed by a request since the cycle started are skipped until the next cycle). One failing volume never stops the cycle. A cycle:
1. Root unavailable → do nothing, create nothing (logged once).
2. Enumerate pool folders (`_default` plus every immediate subfolder whose name is already a normalised pool name; `_config`/`_hosts` skipped silently; others logged once and ignored), and the `<name>.vhdx` / `<name>.lease` files directly in each.
3. List VMs on this host (Hyper-V error → log, keep the previous snapshot), assign each to a pool (refusals: Error for conflicting/invalid tags, Warning for no pool / pool not allowed), and create missing pool folders for assigned pools.
4. For each managed disk attached to a VM (directly, or through a checkpoint chain; see **Checkpoints**):
   - VM not on the allow-list → Warning, never touched.
   - Transitioning/Unknown → skip (Debug).
   - VM Off with the volume through a **checkpoint chain** → never detach; Error at most every 10 min per volume (`VolumeReconciler.ChainErrorInterval`); keep (acquire/renew) the lease for that VM if it is in the volume's pool.
   - VM Off → detach the disk (whatever pool the VM is in), then release the lease if it is ours or expired; another VM's live lease is left alone.
   - VM not off but the disk is from a **different pool** than the VM's (or the VM is refused) → **Error**, change nothing.
   - VM not off (Running/Paused/Saved) in the disk's pool → ensure the lease is ours: acquire if missing/expired/corrupt-expired; renew only when `renewedUtc + RenewInterval` is due. Live lease held by another VM → **Error** (split-brain), change nothing.
5. Lease owned by a VM on this host that no longer has the disk → release (skipped while that VM is transitioning or not allowed). Leases owned by VMs not on this host are ignored.
6. Orphan `<name>.lease` without `<name>.vhdx` in the same pool folder → deleted once expired, with a Warning.
7. Read virtual sizes (cached) and publish an immutable `VolumeInventorySnapshot` via `IVolumeInventory`: volumes (pool, name, path, file size, virtual size, attachments, lease), per-pool `PoolUsage` totals, and each VM's pool assignment.
- Actions are audit-logged at Information (renewals at Debug); repeating conditions are logged once until they clear (`RepeatSuppressor`).

## Checkpoints (`Checkpoints/`)
**The problem.** A Hyper-V checkpoint of a node VM (standard, production, or a backup product's temporary *recovery* checkpoint, e.g. Hornetsecurity VM Backup, which merges it afterwards) creates `<name>_<GUID>.avhdx` beside each of its disks in the pool folder and re-points the VM at it. The VM then writes to the `.avhdx`; `<name>.vhdx` becomes a stale, read-only parent. So:
- Matching attached paths against `<name>.vhdx` no longer finds the volume.
- Detaching and re-attaching the `.vhdx` elsewhere loses everything written since the checkpoint.
- Deleting or resizing the `.vhdx` breaks the chain.
- Removing the `.avhdx` from the VM loses the data in it. **The agent never does this.**

**Detection** (`CheckpointInspector`, `DiskChainResolver`, `CheckpointFiles`; read-only):
- **Attached disks:** a disk whose path is `<valid name>.vhdx` in a pool folder is direct. Any `.avhdx`/`.avhd` (anywhere), or any other disk file under VhdRoot, is walked through `GetVirtualDiskInfoAsync` → `ParentPath` (relative parents resolved against the child's folder) to the root: max 16 levels (`MaxDepth`), cycles detected on normalised paths. If the root is a managed volume, the disk belongs to it **through a chain** (`ManagedDisk.Chain`: attached file first, `.vhdx` last). A root outside the pools → not managed.
- **Broken walk** (unreadable file, loop, too deep): if any file seen is a managed volume, or the attached file's name is `<name>_<GUID>.avhd(x)` with `<name>.vhdx` in the same pool folder, treat that volume as chained (refusing is safe; guessing "not ours" isn't).
- **Children:** every `.avhdx`/`.avhd` directly in a pool folder, chain confirmed through WMI (unconfirmed → by name, Warning). A volume with any descendant file is in a chain even if nothing is attached. These files are never "ignored silently".
- **VM checkpoints:** count (any type, recovery included) and configured type, from the VM listing.
- `DiskChainResolver` caches each file's `VirtualDiskInfo` by path + last-write time; the reconciler trims the cache to the files it saw each cycle.

**Behaviour:**

| Situation | Agent does |
|---|---|
| `attachVolume`, volume chained (any VM here, or a child file) | `inCheckpointChain` (retry) |
| `attachVolume`, calling VM has any checkpoint (also on an idempotent re-attach) | `vmHasCheckpoints` (retry) |
| `detachVolume`, the caller has the volume through a chain | `inCheckpointChain`; nothing removed, lease kept |
| `resizeVolume` / `deleteVolume`, volume chained or any child file | `inCheckpointChain` (checked before the lease/attachment checks) |
| Running/Paused/Saved VM has the volume through a chain | lease acquired/renewed for that VM (normal lease rules); Warning when the chain first appears |
| Off VM has the volume through a chain | **not removed**; Error ≤ once per 10 min per volume naming VM, volume and chain ("manual intervention needed"); lease kept for that VM if in the volume's pool |
| Child file(s), no local VM has the volume through a chain | Error ≤ once per 10 min, unless another host's VM holds a live lease (that host reports it); files untouched; orphan-lease cleanup skipped |
| Chain gone (merged/deleted) | Information "no longer in a checkpoint chain"; normal handling (e.g. off VM → detach) resumes |
| VM with HyperVolume disks and checkpoint type ≠ Disabled | Warning once while it lasts (`Set-VM -CheckpointType Disabled`) |

- Inventory: `VolumeAttachment.Path` is the attached file, `Chain` set when chained; `VolumeSnapshot.Children`, `InCheckpointChain`; `VmSnapshot.Checkpoints`.
- Errors are agent unions `InCheckpointChain(Volume, AttachedPath, ChainPaths, VmName)` and `VmHasCheckpoints(VmName, CheckpointCount)` → `ToProtocolError()`.

## Wire protocol
- Newline-delimited JSON: one UTF-8 JSON object per line, `\n` (or `\r\n`) terminated, max 64 KB per line. One response line per request line.
- Every message has a `type` discriminator; every response has `protocolVersion` (currently **1**).
- Every request except `ping` carries a top-level `authKey` (the caller's pool key; see **Per-pool authorisation**). `ping` → `pong {protocolVersion, agentVersion, authRequired: true}` and nothing else, no key needed. Missing/wrong key → `{"type":"unauthorized","protocolVersion":1,"reason":"missingKey|invalidKey|rateLimited","message":"…"}`.
- Requests: `AgentRequest` union (`ping`, `handshake`, `createVolume`, `attachVolume`, `detachVolume`, `resizeVolume`, `deleteVolume`, `capacity`, `listVolumes {maxEntries?, startingToken?}`; no request ever carries a VM ID). Extra responses: `capacity {pool,csvTotalBytes,csvFreeBytes,reserveBytes,quotaBytes,usedVirtualBytes,usedFileBytes,allocatableBytes}` and `volumeList {pool,volumes,nextToken}`. Responses: `AgentResponse` union (`handshake` | `handshakeRefused` | `volume {pool,name,path,sizeBytes,created?|resized?}` | `volumeAttached {pool,name,path,controllerNumber,controllerLocation,controllerVmbusId,virtualSizeBytes,alreadyAttached}` | `volumeDetached {pool,name,wasAttached}` | `volumeDeleted {pool,name,deleted}` | `pong` | `unauthorized` | `error`). In the guest, LUN = `controllerLocation` on the VMBus device `controllerVmbusId`.
- Error codes: `invalidJson`, `missingType`, `unknownType`, `invalidMessage`, `messageTooLarge`, `internalError`, `vhdRootUnavailable`, `invalidArgument`, `notFound`, `alreadyExists`, `volumeInUse`, `quotaExceeded`, `notReady` (retry), `poolRefused`, `noFreeSlot`, `hyperVError`, `controllerUnresolved` (attached, but the controller's VMBus ID couldn't be read; disk stays attached, lease held), `insufficientSpace` (no CSV space beyond the reserve), `invalidToken` (`listVolumes`), `inCheckpointChain` (retry; volume chained by a checkpoint), `vmHasCheckpoints` (retry; attach to a VM with checkpoints), `clusterConfigUnavailable` (retry; no valid cluster settings, see Agent settings), `poolKeyUnavailable` (retry; the caller's `_pool.json` can't be read). Retryable codes: `notReady`, `vhdRootUnavailable`, `inCheckpointChain`, `vmHasCheckpoints`, `clusterConfigUnavailable`, `poolKeyUnavailable`. Add a new message by adding a record with `TypeName`, a union case, a `ProtocolCodec` dispatch arm, a converter `Write` arm, a `[JsonSerializable]` entry, and tests.
- Unknown type / bad JSON → `{"type":"error","protocolVersion":1,"code":"unknownType|invalidJson|missingType|invalidMessage|...","message":"..."}`; the connection stays open, but is closed after 10 such replies (`ConnectionLimits.MaxProtocolErrors`). They are logged at Warning with the code only (never the parser's message, which can quote characters of an `authKey`), at most once per minute per VM with a suppressed count (`ProtocolErrorLog`); they don't count as auth failures. An oversized line gets `messageTooLarge` and the connection closes.
- **Connection limits** (R2-001: a keyless pod must not be able to hold every connection and deny service to other VMs and pools on the host). `ConnectionAdmission` admits each accepted socket before anything is read: at most 128 open connections per host (`ConnectionAdmission.MaxConcurrentConnections`) **and** at most `Agent:MaxConnectionsPerVm` (default 16) per caller VM ID; anything over is closed at once. Refusals are logged at Warning at most once a minute per VM with a suppressed count (`VmLogThrottle`, shared with `ProtocolErrorLog`). In `ConnectionSession`: a connection closes after 30 s without a request (`ConnectionLimits.IdleTimeout`; **blank lines are not requests and don't reset it**), and a connection that hasn't sent a request that passed authorisation (`DispatchResult.Authorised`: only `ping`s, blank lines, malformed or failing requests) closes 30 s after it opened whatever it sends (`ConnectionLimits.UnauthenticatedLifetime`). `ping` still works on a fresh connection. **Verify on a real host** how guests see a refused connection (immediate reset vs. hang) and the accept backlog under load.
- `handshake` request: `{"type":"handshake","authKey":"<key>"}` (needs the key like every request but `ping`; an unknown VM gets `notReady` because its pool, and so its key, isn't known yet). Response (`type: "handshake"`) fields: `protocolVersion`, `agentVersion`, `hostName`, `hostFqdn`, `callerVmId` (from the socket), `vhdRootAvailable`, `inventoryReady` (false until the inventory includes the calling VM: first cycle not done, or a brand-new VM; retry), `pool` (`{name, path, isDefault, quotaGB, usedVirtualGB, usedFileGB}`, null when not ready; `name` is the folder name, `_default` for the default pool; usage in GiB, 2 decimals), `attachedDisks` (`[{pool, name, path, controllerNumber, controllerLocation, controllerVmbusId, attachedPath, inCheckpointChain}]`, `path` = the volume's `.vhdx`, `attachedPath` = the file Hyper-V has attached (an `.avhdx` when `inCheckpointChain`), `controllerVmbusId` null if unresolvable: managed disks from the caller's own pool attached to the *caller* VM per the latest inventory, ordered by controller then location), `scsiControllerCount`, `scsiFreeSlots`, `managedAttachedCount`, `maxManagedVolumes` (see SCSI slot rules; null until ready), `warnings` (`[{code, message}]`: `checkpointsEnabled` when the caller's checkpoint type isn't Disabled, `hasCheckpoints` when it has any (both empty until ready); `configOutOfSync` (another live host applied a different cluster.json hash; lists hosts and hashes) and `storageIdMismatch` (another live host reports a different storage ID), reported whether or not the inventory is ready), `storageId` (the VHDX root's storage ID, null while the root is unavailable), `clusterConfig` (`{source: shared|lastKnownGood|none, hash, schemaVersion, appliedAtUtc}`, always present). The handshake also creates the pool folder on first use (only while the root is available).
- A refused VM gets `{"type":"handshakeRefused","protocolVersion":1,"agentVersion":…,"callerVmId":…,"reason":"noPool|conflictingTags|invalidPoolName|poolNotAllowed|vmNotAllowed","message":"…"}` (no `hostName`; a fixed generic `message`, `HandshakeHandler.RefusalMessage`: see **What a caller learns before its key is checked**).
- From a Linux guest: `echo '{"type":"ping"}' | socat -t 60 - VSOCK-CONNECT:2:54810` (no key), or `echo '{"type":"handshake","authKey":"<key>"}' | socat …` (same for `{"type":"createVolume","authKey":"<key>","name":"pvc-x","sizeBytes":1073741824}` etc.). Keep `-t 60`: socat's default waits only 0.5 s for the reply after stdin closes, which silently drops the reply to slow requests like create.

## Host → guest disk mapping (verified)
Verified on a real host with VM `K3S` (ID `9fb76e3e-96b6-475b-b29f-fc92db5d87a1`) and `pvc-test-1.vhdx` on SCSI controller 0, location 2:
- Disk drive RASD InstanceID: `Microsoft:9FB76E3E-96B6-475B-B29F-FC92DB5D87A1\160A801E-3AAD-4A5A-91A2-854B1EDE8044\0\2\D`.
- Its controller is the RASD with ResourceSubType `Microsoft:Hyper-V:Synthetic SCSI Controller` and InstanceID `Microsoft:9FB76E3E-96B6-475B-B29F-FC92DB5D87A1\160A801E-3AAD-4A5A-91A2-854B1EDE8044\0`: the drive's InstanceID without its last two segments (`\<location>\D`).
- The controller's `VirtualSystemIdentifiers` = `{39163581-238B-4DDC-BFF0-8769639443FE}`.
- In the guest, `/sys/bus/vmbus/devices/39163581-238b-4ddc-bff0-8769639443fe` exists with `class_id` `{ba6163d9-04a1-4d29-b605-72e2ffb1dc7f}` (Hyper-V synthetic SCSI), and the disk is SCSI address `0:0:0:2`.
- **So:** the controller's `VirtualSystemIdentifiers` is the guest's VMBus device GUID, and controller location = SCSI LUN.
- The GUID inside the drive InstanceID (`160A801E-…`) is **not** guest-visible: never use it for guest matching. `/dev/disk/by-path` names and SCSI host numbers (`hostN`, the first field of `H:C:T:L`) depend on probe order: never rely on them.
- `ScsiControllerResolver` is the single implementation, used by both the VM listing (inventory, handshake) and attach: drive → controller via `Parent` when it names a known SCSI controller, else the InstanceID prefix; VMBus ID = first entry of `VirtualSystemIdentifiers`, braces stripped, parsed as a GUID (serialised lowercase). Missing/empty/malformed → null with one Warning per controller (repeated only after it was fixed and broke again). A disk on such a controller is still listed (inventory, handshake) with `controllerVmbusId: null`. Drives not on a SCSI controller (IDE) aren't listed.

## Attach response contract
- `volumeAttached` fields: `pool`, `name`, `path`, `controllerNumber`, `controllerLocation`, `controllerVmbusId` (never null), `virtualSizeBytes`, `alreadyAttached`.
- After a successful `AttachDiskAsync` the handler **re-queries the VMs** (`GetVirtualMachinesAsync`, the same path as the inventory) and takes the placement from the caller's disk in that listing; the attach call's own return value is never reported. Virtual size is read fresh (`GetVirtualDiskSizeAsync`).
- Already attached to the caller → the same fields from the fresh listing taken at the start of the request, with `alreadyAttached: true`.
- Disk attached but its controller's VMBus ID unresolvable → `controllerUnresolved` error, never success with a null ID. Disk not in the read-back listing or virtual size unreadable → `hyperVError`. In all three cases the disk stays attached and the lease held (retry attach, or detach).

## Guest disk lookup (documented, NOT yet implemented in `HyperVolume.Csi`)
1. Call `attachVolume` and use `controllerVmbusId`, `controllerLocation` and `virtualSizeBytes` from its response. Use the handshake's `attachedDisks` only for recovery (e.g. after a node-plugin restart).
2. `/sys/bus/vmbus/devices/<controllerVmbusId>/` must exist with `class_id` `{ba6163d9-04a1-4d29-b605-72e2ffb1dc7f}` (compare case-insensitively, without braces).
3. Find the single `hostN` directory under it.
4. The device is `/sys/class/scsi_device/N:0:0:<controllerLocation>/device/block/<dev>`.
5. Poll for ~30 s; if still missing, `echo "- - -" > /sys/class/scsi_host/hostN/scan` once, then keep waiting.
6. Verify the device size equals `virtualSizeBytes` and the device isn't mounted or held (holders, partitions in use). Any mismatch is a hard error: never format or mount it.
7. Only then format if blank (`blkid -p`) and mount.
- Never identify the disk by `/dev/disk/by-path`, host number, `sdX` name or "the newest disk".

## Hyper-V socket notes
- Linux vsock port N maps to Hyper-V service GUID `{N:x8}-facb-11e6-bd58-64006a7986d3` (`HyperVServiceId.FromPort`).
- Agent port: **54810** → service GUID **`0000d61a-facb-11e6-bd58-64006a7986d3`**. Changing `Agent:Port` needs a matching registration.
- Service GUIDs must be registered on the host under `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\<guid>` (`ElementName` string value). The MSI does this for 54810.
- The agent binds VmId = `Guid.Empty` (HV_GUID_WILDCARD). From the guest, the host is CID 2. For a host-local test, connect to VmId `e0e16197-dd56-4a10-9195-5ee7a155a838` (HV_GUID_LOOPBACK).

## Installer
- Per-machine, `Program Files\HyperVolume\Agent`, fixed UpgradeCode + MajorUpgrade. Service `HyperVolumeAgent` ("HyperVolume Agent"), auto start, restart on failure ×3 after 10 s.
- `VHDROOT` property: dialog with browse, or `msiexec /i HyperVolume.Agent-<version>.msi VHDROOT="C:\ClusterStorage\Volume1\hypervolume" /qn`. Fresh install with no VHDROOT defaults to `<system drive>\ClusterStorage\Volume1\HyperVolume`. A deferred, non-impersonated custom action runs `HyperVolume.Agent.exe configure --vhd-root "[VHDROOT]" --create-vhd-root` before the service starts. On upgrade without VHDROOT nothing is written.
- Uninstall removes program files, service, event source and the GuestCommunicationServices key. It never touches VhdRoot (marker, `_config`, `_hosts`), agent.json, `cluster.lastgood.json` or logs.
- The MSI only writes the bootstrap `agent.json` (via `configure`) and the legacy marker. On first start the agent gives the marker its storage ID and seeds `<VhdRoot>\_config\cluster.json` from defaults (or from cluster sections left in an older `agent.json`), so a fresh default install works with no further steps.
- **TODO:** the service runs as LocalSystem for v0.1. Move to a virtual account (`NT SERVICE\HyperVolumeAgent`) in Hyper-V Administrators once we've confirmed what Hyper-V socket binding (and WMI disk operations) need.
