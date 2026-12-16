[← Back to README](../README.md)

# Future enhancements

Features that have been considered for HyperVolume but aren't in the first release, and why. New submissions and feature requests are added to this file, so please check here before submitting one.

<br>

| Feature | Status |
|---|---|
| [Shared volumes (ReadWriteMany)](#shared-volumes-readwritemany) | Waiting for demand |
| [Volume snapshots](#volume-snapshots) | On the roadmap, not in the first release |
| [Orphaned VHDX detection](#orphaned-vhdx-detection) | Nice to have, can be done by hand today |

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
