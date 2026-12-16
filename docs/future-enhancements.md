[← Back to README](../README.md)

# Future enhancements

Features that have been considered for HyperVolume but aren't in the first release, and why. New submissions and feature requests are added to this file, so please check here before submitting one.

<br>

| Feature | Status |
|---|---|
| [Shared volumes (ReadWriteMany)](#shared-volumes-readwritemany) | Waiting for demand |
| [Volume snapshots](#volume-snapshots) | On the roadmap, not in the first release |
| [Orphaned VHDX detection](#orphaned-vhdx-detection) | Nice to have, can be done by hand today |
| [Moving the VHDX root to new storage](#moving-the-vhdx-root-to-new-storage) | Planned |

## Shared volumes (ReadWriteMany)

A volume that pods on several nodes can read and write at the same time.

I've investigated this and believe there is a direction if it's wanted in the future: **VHD Sets**, Hyper-V's shared virtual disks.

The disk is the easier part. Sharing a filesystem between nodes also requires fencing and STONITH decisions: a node that loses contact with the others has to be stopped before it can corrupt the shared data. That can be disruptive, because by design it kills the node's kernel and crashes the worker, along with everything else running on it.

It would therefore be opt-in, and carefully considered before release. Although I believe it's relatively easy to implement, it won't be until there's a demand or need for it.

## Volume snapshots

Point-in-time copies of a volume, through Kubernetes' `VolumeSnapshot`.

A direction has been identified here too: taking a **VSS snapshot** of the volume that holds HyperVolume's disks, which Cluster Shared Volumes support. Several things need deciding first:

- **Storage:** how snapshots are kept for a period of time, and whether that means copying the entire VHDX file out of the VSS snapshot.
- **Consistency:** how to coordinate with the guest, to freeze the filesystem or have a database such as PostgreSQL run a checkpoint first.
- **Recovery:** the filesystem must always be thawed again, even when a step in between fails.
- **Other workloads:** freezing a busy Cluster Shared Volume for an extended period may affect everything else on it.

This would probably be opt-in as well, for those who understand their workloads and the risks. It won't be in the first release, but it's certainly on the roadmap.

## Orphaned VHDX detection

A command that detects which VHDX files no longer belong to anything in Kubernetes.

It would be nice to have, but isn't needed for the first release, because you can already find them by hand. List the volumes on a Hyper-V host:

```powershell
.\HyperVolume.Agent.exe volume list
```

Then compare the names with the cluster's PersistentVolumes:

```powershell
kubectl get pv
```

A VHDX with no lease and no matching PersistentVolume may no longer be needed. Compare with `kubectl get pv` rather than `kubectl get pvc`: a PersistentVolume kept by the `Retain` policy has no PVC, but may still hold data you want. If several clusters share the storage, compare each pool with its own cluster (`volume list --pool <name>`).

Don't delete the VHDX file by hand. The runbook explains how to check for one and [remove it safely](reference/runbook.md#a-vhdx-with-no-pv).

## Moving the VHDX root to new storage

Moving every volume to a new VHDX root, for example onto a new SAN, with no downtime.

Today each host has a single VHDX root, set in its `agent.json`. That's fine until the storage underneath needs replacing. Moving the files by hand means stopping the workloads, and changing the root means editing and restarting every agent.

Hyper-V can already move a running VM's virtual hard disks to other storage while the VM keeps running (live storage migration, as `Move-VMStorage` does). The idea is to build on that:

1. **Start the move from one agent:** an administrator runs a command naming the new root. It's recorded in the shared `cluster.json`, so every agent sees the same move.
2. **Prepare the new root:** it must be reachable from every host, with the same path on each, and have room for every volume plus the reserve.
3. **Move the volumes:**
   - An attached volume is moved by the agent on the host running its VM, through a live storage migration, while it holds the lease.
   - A detached volume is copied by one agent while it holds the lease, so nothing can attach it halfway through.
   - The lease files move with them.
4. **Re-point every agent:** while the move is running, agents look for each volume in both roots. Once every volume has moved, every agent switches to the new root without a restart.
5. **Clean up:** the old root is removed only after every host confirms it has switched and nothing on the old root is still in use.

Some things need deciding first:

- **Volume IDs:** every PersistentVolume's ID includes the storage ID, and so does its node topology, and Kubernetes doesn't let either change. The new root would therefore carry the old root's storage ID. It's the same storage moved to a new place, not a copy, so this has to be done carefully alongside the duplicate-storage checks.
- **Checkpoints:** a volume in a checkpoint chain can't be moved safely. The move would wait for it or skip it, and report it.
- **Interruptions:** a host failure, failover or agent restart partway through must leave each volume complete in exactly one root, and the move must be able to carry on afterwards.
- **Limits:** how many volumes move at once, so the storage traffic doesn't slow the workloads.
- **Quotas and pools:** these stay the same on the new root, but its space must be checked before anything moves.
