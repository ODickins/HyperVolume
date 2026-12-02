# HyperVolume
Kubernetes CSI driver for Hyper-V. Provisions each PersistentVolume as a VHDX on your Cluster Shared Volumes and hot-attaches it to the node VM. A host agent talks to guests over Hyper-V sockets (vsock): no WinRM, no SSH and no network exposure, and the hypervisor enforces caller identity. Built in .NET.
