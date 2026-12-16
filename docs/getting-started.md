[← Back to README](../README.md)

# Installing and getting started

This guide takes you from a fresh Hyper-V host to a Kubernetes pod running on a HyperVolume persistent volume.

<br>

## Before you start

HyperVolume runs on a single standalone Hyper-V host or on a Hyper-V failover cluster:

- **Standalone host:** the VHDX files live on the host's own disks, for example `D:\HyperVolume`. Volumes can only be used by node VMs on that host.
- **Failover cluster:** the VHDX files live on a Cluster Shared Volume, for example `C:\ClusterStorage\Volume1\HyperVolume`. Volumes can move between node VMs on any host in the cluster.

> [!IMPORTANT]
> On a cluster, install HyperVolume on **every** host with the **same** VHDX folder path, such as `C:\ClusterStorage\Volume1\HyperVolume`. Every host must point at the same folder, because that's where the shared configuration, pool keys and leases that keep the hosts in step are stored.

### Prepare the node VMs

Set each Kubernetes node VM to **shut down** when its host does, rather than be saved, and turn off checkpoints. A saved VM keeps its volumes' state in its memory, so HyperVolume holds those volumes for it until it's resumed or turned off; a checkpoint chains the VM's disks, which blocks attaching and resizing them.

Hyper-V changes the automatic stop action only while the VM is **off**, so do this before the VM's first start, or shut it down first (drain the node beforehand if it's already in the cluster):

```powershell
Stop-VM -Name <node vm>
Set-VM -Name <node vm> -AutomaticStopAction ShutDown -CheckpointType Disabled
Start-VM -Name <node vm>
```

## 1. Install the agent on each Hyper-V host

Install the HyperVolume agent on **every** Hyper-V host your Kubernetes node VMs will run on.

The simplest way is to open the MSI and follow the prompts. It asks for the VHDX folder and installs and starts the `HyperVolumeAgent` service.

To install from the command line instead (for example, to script it across hosts), pass the folder as `VHDROOT`:

```powershell
msiexec /i HyperVolume.Agent-<version>.msi VHDROOT="C:\ClusterStorage\Volume1\HyperVolume" /qn
```

Without `VHDROOT`, the folder defaults to `C:\ClusterStorage\Volume1\HyperVolume`. The installer creates the folder if it's missing, but its parent (the Cluster Shared Volume or disk) must already exist.

> [!NOTE]
> **By default, the MSI adds a Microsoft Defender Antivirus exclusion for the `VHDROOT` folder**, so neither real-time nor scheduled scans read the volumes, leases, keys and settings there. To install without the exclusion, pass `DEFENDEREXCLUSION=0`:
>
> ```powershell
> msiexec /i HyperVolume.Agent-<version>.msi VHDROOT="C:\ClusterStorage\Volume1\HyperVolume" DEFENDEREXCLUSION=0 /qn
> ```
>
> Pass it again on every upgrade or repair, otherwise the exclusion is added then. If you use another antivirus product, exclude the folder from its on-access and scheduled scans yourself. Check the exclusion with `.\HyperVolume.Agent.exe defender show` (see [Command line](command-line.md#defender)).

Check the service is running:

```powershell
Get-Service HyperVolumeAgent
```

## 2. Get the pool key

Each Kubernetes cluster uses a pool, and each pool has its own key that the cluster's CSI driver must present.

For a single cluster, the **default pool** is all you need: every VM goes into it with no further configuration. On **one** of the Hyper-V hosts, open an elevated prompt in the installation folder and run:

```powershell
cd "C:\Program Files\HyperVolume\Agent"
.\HyperVolume.Agent.exe auth init
.\HyperVolume.Agent.exe auth show-key
```

`auth init` creates the key if it doesn't exist yet. `auth show-key` prints it, along with the steps to put it into the cluster's `hypervolume-auth` Secret. Keep the key safe: anyone with it can manage volumes in that pool.

To keep several clusters apart (for example development, UAT and production), create a pool for each, assign its VMs by name pattern and get that pool's key with `--pool <name>`. See [Command line](command-line.md) for creating pools, patterns and key rotation.

## 3. Install the Helm chart

From a machine with `kubectl` and `helm` access to the Kubernetes cluster, do the following.

The namespace is created first, before the chart, so that it allows privileged pods. The CSI driver on each node runs privileged because it has to find, format and mount the disks Hyper-V attaches to the VM. The pool key's Secret also has to be in the namespace before the driver starts.

### Create the namespace and Secret

Save this as `hypervolume-setup.yaml`, replace `<paste the pool key here>` with the key from step 2, and apply it.

```yaml
apiVersion: v1
kind: Namespace
metadata:
  name: hypervolume-system
  labels:
    pod-security.kubernetes.io/enforce: privileged
    pod-security.kubernetes.io/audit: privileged
    pod-security.kubernetes.io/warn: privileged
---
apiVersion: v1
kind: Secret
metadata:
  name: hypervolume-auth
  namespace: hypervolume-system
type: Opaque
stringData:
  authKey: "<paste the pool key here>"
```

```powershell
kubectl apply -f hypervolume-setup.yaml
```

Delete `hypervolume-setup.yaml` afterwards, because it contains the key. Anyone who can run pods or read Secrets in `hypervolume-system` can read the key, so run nothing else in that namespace.

### Install the chart

```powershell
helm install hypervolume-csi oci://ghcr.io/odickins/charts/hypervolume-csi --version <version> --namespace hypervolume-system
```

Replace `<version>` with the release you want, for example `0.1.0`. The chart installs the CSI driver on every node and two StorageClasses: `hypervolume-xfs` and `hypervolume-ext4`. A PVC picks the filesystem it wants with `storageClassName`. To leave one of them out, add `--set storageClasses.ext4.enabled=false` (or `xfs`).

> [!IMPORTANT]
> **MicroK8s:** the snap keeps kubelet's folder at `/var/snap/microk8s/common/var/lib/kubelet` instead of `/var/lib/kubelet`, so the chart's default doesn't work there. The chart ships the right setting in [`values.microk8s.yaml`](../charts/hypervolume-csi/values.microk8s.yaml). Download that file and add `-f values.microk8s.yaml` to the `helm install` command, or set the same value directly:
>
> ```powershell
> helm install hypervolume-csi oci://ghcr.io/odickins/charts/hypervolume-csi --version <version> --namespace hypervolume-system --set kubeletDir=/var/snap/microk8s/common/var/lib/kubelet
> ```

To make HyperVolume the cluster's default storage, so that a PVC without a `storageClassName` gets a HyperVolume disk, make one of the two classes the default, for example with `--set storageClasses.xfs.isDefault=true` (or `storageClasses.ext4.isDefault=true`; only one can be the default):

```powershell
helm install hypervolume-csi oci://ghcr.io/odickins/charts/hypervolume-csi --version <version> --namespace hypervolume-system --set storageClasses.xfs.isDefault=true
```

Only one StorageClass should be the default. If another one already is (k3s ships `local-path` as its default), remove its default flag:

```powershell
kubectl patch storageclass local-path -p '{"metadata":{"annotations":{"storageclass.kubernetes.io/is-default-class":"false"}}}'
```

> [!TIP]
> Prefer not to use Helm? The same objects are available as plain YAML with a Kustomize file in [`deploy/kubernetes`](../deploy/kubernetes). Its README explains what each file is for.

Check the driver is running on every node:

```powershell
kubectl get pods -n hypervolume-system
```

## 4. Create your first volume

Save this as `hypervolume-test.yaml`. It creates a 5 GiB PVC and a pod that mounts it at `/data`:

```yaml
apiVersion: v1
kind: PersistentVolumeClaim
metadata:
  name: hypervolume-test
spec:
  accessModes:
    - ReadWriteOnce
  storageClassName: hypervolume-xfs
  resources:
    requests:
      storage: 5Gi
---
apiVersion: v1
kind: Pod
metadata:
  name: hypervolume-test
spec:
  containers:
    - name: test
      image: busybox:1.37
      command: ["sh", "-c", "echo hello > /data/hello.txt && sleep 3600"]
      volumeMounts:
        - name: data
          mountPath: /data
  volumes:
    - name: data
      persistentVolumeClaim:
        claimName: hypervolume-test
```

```powershell
kubectl apply -f hypervolume-test.yaml
kubectl get pvc hypervolume-test
kubectl exec hypervolume-test -- cat /data/hello.txt
```

The PVC stays `Pending` until the pod is scheduled, then becomes `Bound`: the disk is created on the storage the pod's node can reach. Once the pod is running, `cat` prints `hello`. On the Hyper-V host, the new VHDX appears in the pool's folder, named after the PersistentVolume (`pvc-…`).

To clean up (this deletes the volume and its VHDX):

```powershell
kubectl delete -f hypervolume-test.yaml
```
