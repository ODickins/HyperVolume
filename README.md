# HyperVolume

HyperVolume is an open-source Kubernetes CSI driver for Hyper-V. Each PersistentVolumeClaim is backed by a VHDX on a Cluster Shared Volume and hot-attached to the Kubernetes node VM's SCSI controller. A Windows service on each Hyper-V host (the Agent) performs the disk operations, and the CSI node plugin inside each Linux VM talks to its own host's Agent over Hyper-V sockets (AF_VSOCK in the guest, AF_HYPERV on the host): no network, no WinRM and no credentials. Because the host learns the caller's VM ID from the socket itself, a VM can only ever request disks for itself.
