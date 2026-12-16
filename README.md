<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/hypervolume-logo-dark.svg">
    <img alt="HyperVolume" src="docs/brand/hypervolume-logo.svg" width="420">
  </picture>
</p>

<p align="center">An open-source Kubernetes CSI driver that gives pods persistent volumes as Hyper-V VHDX disks on native Windows volumes, from a standalone Hyper-V host to a failover cluster.</p>

> [!NOTE]
> The agent's MSI installer isn't code-signed yet, so Windows may show a security warning (such as SmartScreen or an "unknown publisher" prompt) when you install it. To check that a download is genuine, verify it against the release's signed `SHA256SUMS`, as described in the release notes.

## Documentation

- [Installing and getting started](docs/getting-started.md)
- [Command line](docs/command-line.md)
- [Upgrading and uninstalling](docs/upgrading.md)
- [Security and key management](docs/security.md)
- [Monitoring](docs/monitoring.md)
- [Troubleshooting](docs/troubleshooting.md)
- [Future enhancements](docs/future-enhancements.md)
- [Changelog](CHANGELOG.md)

## Why

- **Replicated storage** (such as Longhorn) copies data on top of storage that is often already redundant, wasting space.
- **Node-local volumes** tie a pod to a single node, so it can't be rescheduled elsewhere during node maintenance.
- **Other Hyper-V drivers** need Kubernetes to hold credentials for the Hyper-V hosts themselves, which is a security risk.
- **SAN-specific drivers** require exposing the storage network, normally isolated to the Hyper-V hosts, to the VM networks.

The SAN already gives you redundancy. Hyper-V already knows how to hot-attach a disk to a running VM. Cluster Shared Volumes already make those disks reachable from every host, and a standalone host's own disks work just as well. All that was missing was the glue.

## Goals

The main goal is that HyperVolume never touches a VHDX file whose state it doesn't know for certain: no guessing. A disk is only ever deleted when Kubernetes explicitly asks for it, and only when nothing holds it. A disk is only attached once its lease has been read and confirmed free, never on the assumption that it probably is. Whenever the state is unclear, HyperVolume errs on the side of caution rather than getting the job done: it stops, reports the problem and leaves it for an administrator. It's better for an administrator to fix a potential problem than for HyperVolume to cause one.

- **Simple installation:** a single MSI on each Hyper-V host, and nothing else to deploy there.
- **Simple configuration:** for most people, just collect the storage pool's key.
- **One Helm chart:** install it with that key, and it works out of the box.
- **Seamless volumes:** create, delete, move and resize as smoothly as on any cloud provider.
- **Secure by design:** nothing is exposed on the network, and anything that must be exposed (such as the Hyper-V socket between VM and host) is authenticated.

Volume snapshots and shared (ReadWriteMany) volumes are not in the first release. Snapshots are on the roadmap; shared volumes are deferred until there is demand for them, because they would need fencing (STONITH) decisions, where a fault could affect neighbouring workloads. See [Future enhancements](docs/future-enhancements.md).

## How it works

Each persistent volume is a VHDX file on the Hyper-V host's storage, hot-attached to the Kubernetes node VM that needs it.

<p align="center"><img alt="How HyperVolume works: the CSI driver in the node VM asks the host's agent over a Hyper-V socket; the agent has Hyper-V create the VHDX on the Cluster Shared Volume or local disk and hot-attach it to the VM." src="docs/brand/how-it-works.png" width="720"></p>

- **Agent:** a Windows service on each Hyper-V host (installed by the MSI) that creates, attaches, detaches, resizes and deletes the VHDX files.
- **CSI driver:** runs on each Kubernetes node (installed by the Helm chart). It asks its own host's agent for the disk, then formats and mounts it inside the VM.
- **No network:** the driver talks to the agent over a Hyper-V socket, straight from VM to host. The host knows which VM is calling from the socket itself, so a VM can only ever get disks for itself.
- **Moving:** when a pod moves to another node, the disk is detached from the old VM and attached to the new one. Lease files beside each disk stop two VMs from using it at once, across every host that shares the storage.

### Background reconciliation

Alongside requests from the CSI driver, each agent checks its own host's VMs on a timer, so a VM that is turned off doesn't keep its disks claimed.

<p align="center"><img alt="Reconciliation cycle: every N seconds the agent reads every VM on its host. Running, paused or saved VMs have their leases renewed; turned-off VMs have the disk detached and the lease released; disks in a checkpoint are left alone and an error is logged. Expired leases are then cleaned up and the inventory recorded." src="docs/brand/reconciler.png" width="720"></p>

### Live migration and backups

- **Within a Hyper-V failover cluster:** supported. The disks stay on the Cluster Shared Volume, and the destination host's agent takes over their leases (it logs which host each lease moved from).
- **Shared-nothing live migration:** not supported. It moves the VHDX files off the shared storage, out of HyperVolume's pool folders.
- **VM-level backups of node VMs:** avoid them. When your backup product runs, there's no way to know which PVCs will be attached to which node, so a node's backup holds an unpredictable set of volumes. Most backup products also take a checkpoint of the VM while they run, and HyperVolume won't attach, detach, resize or delete a volume caught in a checkpoint until it's merged. Treat nodes as rebuildable after a disaster, and back up PVCs with Kubernetes-native tools such as Velero.

## Security model

The guest and host communicate over **Hyper-V sockets** (AF_VSOCK in the guest, AF_HYPERV on the host), not the network. That gives HyperVolume some useful properties:

- **No host credentials in the cluster.** There is no WinRM, no SSH, and no Hyper-V host account password stored in a Kubernetes secret.
- **No network exposure.** The agent doesn't listen on any IP address.
- **Identity enforced by the hypervisor.** The agent learns which VM is calling from the socket itself, so a VM can only ever request disks for itself.
- **Scoped by design.** The agent only manages VHDX files inside its configured folder, and only acts on permitted VMs.
- **Pools keep clusters apart.** Each VM belongs to exactly one pool, and everything the agent does for it stays inside that pool's folder.
- **Every pool has its own key.** Hypervisor identity proves *which VM* is calling, not *which process* inside it, so every request must also carry the pool's key, held only by that cluster's CSI driver.

## Pools

A pool is the trust boundary: one pool per Kubernetes cluster, each with its own folder of VHDX files. Nothing a VM asks for ever crosses into another pool, which keeps, for example, development, UAT and production apart.

- **Keyed authentication:** every pool has its own key, which can be rotated with no downtime (the old key keeps working for a grace period while the cluster picks up the new one).
- **Quotas:** a limit per pool on the total maximum size of its volumes, so one cluster can't take all the shared storage.
- **Pattern-based assignment:** VMs join a pool by name pattern (for example `prod-k3s-*`), so a cluster's nodes stay together without per-VM setup.

## Command line

The agent's command line gives you a clear view of the state from any host, since every host reads the same shared files on the storage. Pools, quotas, keys and logging are all managed from it, rather than by editing JSON by hand. `volume list` shows every volume with its size, which VM holds it and on which host, and `volume show` explains a single volume and what to do if it is stuck.

## Requirements

These are the expected requirements and may be refined as development progresses.

**Hyper-V hosts**
- Windows Server 2016 or later with the Hyper-V role
- Either a standalone host (volumes stay on that host's VMs), or a failover cluster with Cluster Shared Volumes (volumes can move between hosts)
- The same VHDX folder path on every host that shares the storage
- Antivirus kept out of the VHDX folder: the installer adds a Microsoft Defender exclusion for it (pass `DEFENDEREXCLUSION=0` to opt out); with another antivirus product, exclude the folder there

**Kubernetes**
- Kubernetes 1.35 or later
- Helm, to install the chart

**Kubernetes nodes**
- Linux VMs with a SCSI controller running on those hosts (Generation 2 recommended)
- Linux kernel 5.10 or later, with the `hv_sock` module available (included in most modern distributions)

## Building from source

Requires the .NET 11 SDK on Windows. Run it from an elevated (administrator) PowerShell prompt, because some tests create files only administrators can read:

```powershell
./build.ps1
```

This runs the tests, publishes the agent and produces the MSI in `artifacts/msi/`.

The CSI driver image is built separately, with Docker (buildx):

```powershell
./build-csi.ps1
```

This builds `ghcr.io/odickins/hypervolume-csi:<version>` locally. Nothing is pushed unless you add `-Push`.

## Contributing

Contributions are very welcome, whether that's code, testing on different Hyper-V and Kubernetes setups, documentation, or ideas. Open an issue to discuss a change, or send a pull request. Before requesting a feature, check [Future enhancements](docs/future-enhancements.md) first. The [architecture guide](docs/architecture.md) explains how the pieces fit together.

If you run Kubernetes on Hyper-V and have opinions about how storage should work, I'd love to hear them.

## Licence

HyperVolume is licensed under the [Apache License 2.0](LICENSE).

The software is provided **"as is", without warranty of any kind**. The authors and contributors accept no liability for data loss or any other damages arising from its use. Keep backups.
