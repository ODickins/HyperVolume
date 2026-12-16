[← Back to README](../README.md)

# Architecture

This guide is for contributors. It explains how HyperVolume's pieces fit together, where each one lives in the repository, and the rules the code must never break. For using HyperVolume, start with [Installing and getting started](getting-started.md).

<br>

## The big picture

Each persistent volume is a dynamic VHDX file on the Hyper-V host's storage, hot-attached to the SCSI controller of the Kubernetes node VM that needs it.

Two programs do the work:

- **The agent**, a Windows service on every Hyper-V host. It is the only thing that touches Hyper-V and the VHDX files.
- **The CSI driver**, running on every Kubernetes node. It asks its own host's agent for disks, then finds, formats and mounts them inside the VM.

They talk over a **Hyper-V socket** (AF_VSOCK in the guest, AF_HYPERV on the host): no network, no WinRM, no credentials. The host learns the calling VM's ID from the socket itself, so a VM can only ever ask for disks for itself.

```
PVC → CSI NodeStage → vsock to the host (CID 2), port 54810 → agent
    → Hyper-V WMI (root\virtualization\v2) → VHDX created or attached to the calling VM
    → driver finds the disk, formats it if new, and mounts it
```

The CSIDriver uses `attachRequired: false`: there is no ControllerPublish. Attaching happens in `NodeStage`, through the local host's agent.

## Repository layout

| Path | Target | What it is |
|---|---|---|
| `src/HyperVolume.Agent` | `net11.0-windows` | The agent: Windows service and admin command line |
| `src/HyperVolume.Csi` | `net11.0`, Linux, Native AOT in the image | The CSI driver (gRPC over a Unix socket) |
| `src/HyperVolume.Protocol` | `net11.0` | Wire messages, codec and JSON contexts. No I/O |
| `src/HyperVolume.Transport` | `net11.0` | Hyper-V socket and vsock endpoints, socket helpers, newline-delimited JSON reader/writer |
| `installer/HyperVolume.Installer` | WiX | The agent MSI |
| `charts/hypervolume-csi` | Helm | The chart (source of truth for the Kubernetes objects) |
| `deploy/kubernetes` | YAML | Plain manifests, kept equal to the chart's default render |
| `tests/*` | | xUnit tests, a fake agent for the driver's tests, and a host for csi-sanity |

References run one way: Agent → Protocol, Transport; Csi → Protocol, Transport. Protocol and Transport reference nothing in the repository and stay cross-platform.

## The agent

The agent runs as the `HyperVolumeAgent` service. Its main parts:

- **Listener and sessions** (`HyperVSocketListener`, `ConnectionSession`, `ConnectionAdmission`): accept Hyper-V socket connections, build each caller's identity from the socket, and enforce per-host and per-VM connection limits.
- **Authorisation** (`RequestAuthoriser`, `Auth/`): every request except `ping` needs the caller VM's pool and that pool's key.
- **Request handlers** (`VolumeRequestHandler`, `PoolRequestHandler`, `HandshakeHandler`): create, attach, detach, resize, delete, get, list and capacity.
- **Hyper-V access** (`IHyperVHost`, `CimHyperVHost`): CIM/MI against `root\virtualization\v2`. Everything else goes through this interface, so tests use fakes.
- **Leases** (`LeaseStore`): a `<name>.lease` file beside each disk records which VM holds it. Leases are how hosts that share storage stay coordinated.
- **Reconciler** (`VolumeReconciler`): every few seconds it reads the host's VMs, renews leases for running VMs, detaches disks from VMs that are off, cleans up expired leases, and publishes an inventory snapshot.
- **Configuration** (`Cluster/`, `Configuration/`): per-host `agent.json` plus a shared `cluster.json` on the storage, polled and applied live.
- **Command line** (`Cli/` and each area's `*Command`): `configure`, `config`, `storage`, `defender`, `pool`, `auth`, `volume`, `logs`, `support`, and `shell` (the interactive console).

### The storage is the database

There is no separate database. Everything lives under the VHDX root:

```
<VHDX root>\
  .hypervolume              marker with the storage ID
  _config\cluster.json      shared settings
  _hosts\<host>.json        each host's status and applied config
  _keys\<pool>.json         pool keys (SYSTEM and Administrators only)
  _support\                 support snapshots
  _default\                 the default pool
  <pool>\<name>.vhdx        a volume
  <pool>\<name>.lease       its lease
```

Folders and files starting with `_` belong to HyperVolume. The volume's ID is its name, and names only need to be unique within a pool.

## The CSI driver

One image runs in two modes:

- **`node`** (DaemonSet): Identity, Controller and Node services. It holds the pool key and talks to the agent. Provisioning is distributed: the external-provisioner on each node calls `CreateVolume` against its own host's storage.
- **`resizer`** (Deployment beside external-resizer): no key and no vsock, just enough for online expansion.

Its main parts:

- **Agent client** (`Agent/`): a small pool of long-lived connections, key read from the Secret on every request, keep-alives and back-off.
- **Rules** (`Rules/`): every safety decision as a pure function with no I/O, tested with tables. Change a rule and its table together.
- **Devices** (`Devices/`): finding the disk in sysfs by VMBus controller ID and LUN, inspecting it, mkfs, mount and per-volume locks.
- **Staging** (`Staging/`): NodeStage, NodeUnstage, publish, expand, stats, the orphan check, readiness, metrics and Node events.
- **Provisioning** (`Provisioning/`): CreateVolume, DeleteVolume, ValidateVolumeCapabilities, GetCapacity.

The volume ID is `<storage ID>/<name>`, and the node's topology key `csi.hypervolume.io/storage` is the storage ID, so volumes only schedule where their storage is reachable.

## The wire protocol

One UTF-8 JSON object per line, one reply per request, at most 64 KB per line. Every message has a `type`, and every reply has a `protocolVersion`. Requests and replies are C# union types in `HyperVolume.Protocol`, encoded by `ProtocolCodec` with source-generated JSON. To add a message, add its record, a union case, a codec arm, a converter arm, a `[JsonSerializable]` entry and tests.

Until v0.1.0 final the protocol changes freely at version 1: no back-compat code.

## Rules that must never be broken

- The agent acts only on the VM ID taken from the socket, never on an ID in a message.
- The agent only touches VHDX files under its configured root, and only VMs on the allow-list, on its own host.
- Every agent operation is idempotent and safe to retry: VMs can live-migrate mid-operation.
- A `.vhdx` is deleted only by an explicit delete request, and only when no lease holds it and no VM has it attached.
- Checkpoint differencing disks (`.avhdx`) are never removed, merged, deleted or detached.
- A pool is the trust boundary. No operation crosses pools.
- Every request except `ping` needs both the VM's identity and its pool's key. A key, or any part of it, is never logged.
- Replies to a VM never include host paths, the host's full name, other pools' or hosts' details (apart from the short names of the VM and host holding a volume in the caller's own pool), or raw Hyper-V error text.
- Nothing is created under the root while the root is unavailable.
- Volume names are validated, never sanitised.

The project's `CLAUDE.md` describes each of these and the behaviour around them in full.

## Conventions

- C# on .NET 11, latest language version, file-scoped namespaces, async all the way, no static mutable state, small focused types.
- Union types for results and errors; exceptions only for the truly unexpected.
- Warnings are errors. The CSI driver is Native AOT, so every dependency and API it uses must be AOT-compatible (source-generated JSON only).
- One product version in `Directory.Build.props`, used by the assemblies, the MSI, the image and the chart. Package versions live in `Directory.Packages.props`.

## Building and testing

```powershell
dotnet build
dotnet test
./build.ps1                    # tests, agent publish and MSI (elevated)
./build-csi.ps1                # the CSI driver image
```

Linux-only checks, in bash:

```bash
tools/run-root-tests.sh                   # tests that need real loop devices, in a privileged container
test/sanity/run-sanity-in-container.sh    # csi-sanity against the real driver
test/chart/check-chart.sh                 # chart lint, render and equivalence checks
```

## Further reading

- [CSI driver design](reference/csi-design.md)
- [Runbook](reference/runbook.md)
- [Pinned versions and requirements](reference/requirements.md)
- [Releasing](reference/releasing.md)
- [Test progress](testing/test-progress.md) and [evidence](testing/evidence.md)
