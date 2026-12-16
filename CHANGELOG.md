[← Back to README](README.md)

# Changelog

All notable changes to HyperVolume are listed here, newest first. The agent MSI and the Helm chart share one version number.

## Version changes

### 0.1.0

The first release, ready for production use. It is the same build as 0.1.0-rc.11, the last release candidate.

Every release candidate was tested on real Hyper-V hosts: a standalone host, and a two-node failover cluster with its storage on a Cluster Shared Volume. Testing covered k3s, kubeadm and MicroK8s clusters, and included:

- live migration, quick migration and failover;
- host shutdown and host loss;
- loss of a storage path;
- driver and agent restarts and rollouts;
- online expansion;
- multiple storage segments;
- upgrades between versions.

What was run, and what passed, is in [the test record](docs/testing/test-progress.md). The evidence collected along the way (exact outputs, timings and identifiers) is in [evidence.md](docs/testing/evidence.md).

- Persistent volumes (ReadWriteOnce) as dynamic VHDX disks, xfs or ext4, with online expansion.
- Pools, one per Kubernetes cluster, each with its own key, quota and limits.
- Capacity tracking, on by default, so a pod isn't scheduled where its new volume can't be created.
- From this release on, the CSI driver refuses an agent that speaks a different wire protocol: install the agent and the driver from the same release.
- Upgrading from a release candidate: uninstall the release candidate's agent first (it has the same MSI version), install the 0.1.0 MSI, then `helm upgrade` the chart.
- The agent's MSI isn't code-signed yet, so Windows may warn when you install it. Verify a download against the release's signed `SHA256SUMS`.
- Not in this release: volume snapshots, shared (ReadWriteMany) volumes, and a report of VHDX files with no PV. See [future enhancements](docs/future-enhancements.md).

### 0.1.0-rc.X

The release candidates: initial development, and real-world testing on physical computers and clusters.

- Various small improvements, as bugs were caught and fixed.
- Logging enhancements throughout, to make it easy to troubleshoot and to verify expected behaviour on real systems rather than relying on unit tests alone.

During the release candidates HyperVolume was still in development: each release candidate was installed from scratch, agent and CSI driver together, and wasn't meant for data you couldn't afford to lose.
