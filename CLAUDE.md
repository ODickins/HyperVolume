# HyperVolume

## What this is
Open-source Kubernetes CSI driver for Hyper-V. Each PVC is a VHDX on a Cluster Shared Volume, hot-attached to the k8s node VM's SCSI controller. A Windows service on each Hyper-V host (the Agent) performs disk operations. The CSI node plugin inside each Linux VM talks to its own host's Agent over Hyper-V sockets (AF_VSOCK in the guest, AF_HYPERV in the host): no network, no WinRM, no credentials. The host learns the caller's VM ID from the socket itself, so a VM can only ever request disks for itself.

## Architecture
| Project | Target | Contains |
|---|---|---|
| `src/HyperVolume.Agent` | `net11.0-windows` | Windows Service on each Hyper-V host. Listens on AF_HYPERV, performs VHDX create/attach/detach/delete via Hyper-V WMI (`root\virtualization\v2`). |
| `src/HyperVolume.Csi` | `net11.0`, Linux | CSI gRPC services (Identity, Controller, Node). Runs in the k8s node VM; formats and mounts disks. |
| `src/HyperVolume.Protocol` | `net11.0` | Message contracts between Csi and Agent (requests, responses, result/error unions, serialization). No I/O. |
| `src/HyperVolume.Transport` | `net11.0` | Hyper-V socket / vsock endpoints: client (guest, AF_VSOCK) and listener (host, AF_HYPERV), framing. |
| `tests/*.Tests` | `net11.0` | xUnit tests for Protocol and Transport. |

References: Agent → Protocol, Transport. Csi → Protocol, Transport. Protocol and Transport reference nothing in-repo.

Data flow:
PVC → CSI `NodeStage` → vsock to CID 2 (host) → Agent → Hyper-V WMI `root\virtualization\v2` → VHDX created/attached to the calling VM's SCSI controller → node plugin finds the disk, formats (if new) and mounts.

The CSIDriver uses `attachRequired: false`: there is no ControllerPublish; attach happens in `NodeStage` via the local host's Agent.

## Security invariants (never violate)
- The Agent only acts on the caller VM ID taken from the socket, never on an ID sent in a message.
- The Agent only creates, attaches or deletes VHDX files under a configured root folder.
- The Agent only touches VMs on a configured allow-list.
- All Agent operations are idempotent and safe to retry (VMs can live-migrate mid-operation).

## Platform rules
- Agent is Windows-only. Csi is Linux-only (assembly marked `[SupportedOSPlatform("linux")]`).
- Protocol and Transport must stay cross-platform. In Transport, branch with `OperatingSystem.IsWindows()` / `OperatingSystem.IsLinux()`: AF_HYPERV = 34 (Windows host), AF_VSOCK = 40 (Linux guest).

## Coding conventions
- C# on .NET 11, `LangVersion` latest (set in `Directory.Build.props`; unions work without preview).
- Use union types for operation results and errors; exceptions only for truly unexpected failures.
- File-scoped namespaces; async all the way; no static mutable state; small focused types.
- Shared build properties live in `Directory.Build.props`; package versions live in `Directory.Packages.props` (central package management). Don't repeat either in csproj files.
- Warnings are errors.

## Commands
From the repo root (PowerShell on Windows; bash for anything Linux-only):
```
dotnet build
dotnet test
```

## Hyper-V socket notes
- Linux vsock port N maps to Hyper-V service GUID `{N:x8}-facb-11e6-bd58-64006a7986d3`.
- Service GUIDs must be registered on the host under `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices`.
- Default port: 5000 (GUID `00001388-facb-11e6-bd58-64006a7986d3`).
- From the guest, the host is CID 2.
