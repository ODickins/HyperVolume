# HyperVolume

## What this is
Open-source Kubernetes CSI driver for Hyper-V. Each PVC is a VHDX on a Cluster Shared Volume, hot-attached to the k8s node VM's SCSI controller. A Windows service on each Hyper-V host (the Agent) performs disk operations. The CSI node plugin inside each Linux VM talks to its own host's Agent over Hyper-V sockets (AF_VSOCK in the guest, AF_HYPERV in the host): no network, no WinRM, no credentials. The host learns the caller's VM ID from the socket itself, so a VM can only ever request disks for itself.

## Architecture
| Project | Target | Contains |
|---|---|---|
| `src/HyperVolume.Agent` | `net11.0-windows` | Windows Service on each Hyper-V host. `configure` command, settings, Serilog logging, VHDX root monitor, AF_HYPERV listener, request handlers. Later: VHDX create/attach/detach/delete via Hyper-V WMI (`root\virtualization\v2`). |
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

## Platform rules
- Agent is Windows-only. Csi is Linux-only (assembly marked `[SupportedOSPlatform("linux")]`).
- Protocol and Transport must stay cross-platform. In Transport, branch with `OperatingSystem.IsWindows()` / `OperatingSystem.IsLinux()`: AF_HYPERV = 34 (Windows host), AF_VSOCK = 40 (Linux guest).

## Coding conventions
- C# on .NET 11, `LangVersion` latest (set in `Directory.Build.props`; unions work without preview).
- Use union types for operation results and errors; exceptions only for truly unexpected failures.
- File-scoped namespaces; async all the way; no static mutable state; small focused types.
- Shared build properties live in `Directory.Build.props` (including the single product `Version`, used by assemblies, the handshake and the MSI); package versions live in `Directory.Packages.props` (central package management). Don't repeat either in csproj files.
- Warnings are errors.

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

## Agent settings
`%ProgramData%\HyperVolume\agent.json`, loaded with Microsoft.Extensions.Configuration (JSON) and validated (`SettingsValidator`). More sections will be added; unknown keys are ignored.
```json
{
  "Agent": {
    "VhdRoot": "C:\\ClusterStorage\\Volume1\\hypervolume",
    "Port": 54810,
    "RootPollIntervalSeconds": 15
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
- `HyperVolume.Agent.exe configure [--vhd-root <path>] [--create-vhd-root] [--port n] [--root-poll-interval s] [--log-directory p] [--log-level l]`: creates the file with defaults if missing, otherwise changes only the keys passed (comments and unknown keys elsewhere are kept; it never writes an invalid file). Writes the `.hypervolume` marker into VhdRoot. `--create-vhd-root` creates the root folder if missing, but only its last segment: the parent (the CSV mount point) must exist. Exit codes: 0 ok, 1 failure, 2 usage.
- Missing file → agent runs with defaults (root unconfigured) and logs a warning. Invalid or unreadable file → agent logs Fatal (file + Event Log) and exits 1. That is the only reason it exits; every other config or environment problem is logged and retried.
- Logging: Serilog rolling file (`agent-YYYYMMDD.log`, rolls by interval and by size, `RetainedFileCount` caps total files). Windows Event Log (source "HyperVolume Agent") gets only start/stop (`AgentLifecycle` category) and Fatal.

## VHDX root monitor
`VhdRootMonitor` (exposed as `IVhdRootState`) checks VhdRoot at startup and every `RootPollIntervalSeconds`. Available = folder exists + contains `.hypervolume` + a probe file can be created. Probes time out after 10 s (hung storage). Logs one startup line, then only transitions. Every future create/attach/delete must call `IVhdRootState.RequireAvailable()` first and, on `VhdRootUnavailable`, return its `ToProtocolError()` (`vhdRootUnavailable`).

## Wire protocol
- Newline-delimited JSON: one UTF-8 JSON object per line, `\n` (or `\r\n`) terminated, max 64 KB per line. One response line per request line.
- Every message has a `type` discriminator; every response has `protocolVersion` (currently 1).
- Requests: `AgentRequest` union. Responses: `AgentResponse` union (`HandshakeResponse` | `ErrorResponse`). Add a new message by adding a record with `TypeName`, a union case, a `ProtocolCodec` dispatch arm, a converter `Write` arm, a `[JsonSerializable]` entry, and tests.
- Unknown type / bad JSON → `{"type":"error","protocolVersion":1,"code":"unknownType|invalidJson|missingType|invalidMessage|...","message":"..."}`; the connection stays open. An oversized line gets `messageTooLarge` and the connection closes. Idle connections close after 30 s.
- `handshake` request: `{"type":"handshake"}`. Response fields: `protocolVersion`, `agentVersion`, `hostName`, `hostFqdn`, `callerVmId` (from the socket), `vhdRoot` (null if unconfigured), `vhdRootAvailable`, `attachedDisks` (`[{path, controllerNumber, controllerLocation}]`, empty until WMI is implemented).
- From a Linux guest: `echo '{"type":"handshake"}' | socat - VSOCK-CONNECT:2:54810`

## Hyper-V socket notes
- Linux vsock port N maps to Hyper-V service GUID `{N:x8}-facb-11e6-bd58-64006a7986d3` (`HyperVServiceId.FromPort`).
- Agent port: **54810** → service GUID **`0000d61a-facb-11e6-bd58-64006a7986d3`**. Changing `Agent:Port` needs a matching registration.
- Service GUIDs must be registered on the host under `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\<guid>` (`ElementName` string value). The MSI does this for 54810.
- The agent binds VmId = `Guid.Empty` (HV_GUID_WILDCARD). From the guest, the host is CID 2. For a host-local test, connect to VmId `e0e16197-dd56-4a10-9195-5ee7a155a838` (HV_GUID_LOOPBACK).

## Installer
- Per-machine, `Program Files\HyperVolume\Agent`, fixed UpgradeCode + MajorUpgrade. Service `HyperVolumeAgent` ("HyperVolume Agent"), auto start, restart on failure ×3 after 10 s.
- `VHDROOT` property: dialog with browse, or `msiexec /i HyperVolume.Agent-<version>.msi VHDROOT="C:\ClusterStorage\Volume1\hypervolume" /qn`. Fresh install with no VHDROOT defaults to `<system drive>\ClusterStorage\Volume1\HyperVolume`. A deferred, non-impersonated custom action runs `HyperVolume.Agent.exe configure --vhd-root "[VHDROOT]" --create-vhd-root` before the service starts. On upgrade without VHDROOT nothing is written.
- Uninstall removes program files, service, event source and the GuestCommunicationServices key. It never touches VhdRoot, agent.json or logs.
- **TODO:** the service runs as LocalSystem for v0.1. Move to a virtual account (`NT SERVICE\HyperVolumeAgent`) in Hyper-V Administrators once we've confirmed what Hyper-V socket binding (and WMI disk operations) need.
