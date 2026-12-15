[← Back to README](../README.md)

# Troubleshooting

This page gives simple, step-by-step ways to get to the bottom of a problem. Find the symptom that matches yours and work through its steps in order until the problem is solved.

<br>

## The node VMs can't reach the agent

Work through these checks to confirm the Hyper-V host and its node VMs can talk to each other.

### 1. Is the agent running?

On the Hyper-V host, in PowerShell, check the HyperVolume Agent service:

```powershell
Get-Service HyperVolumeAgent
```

`Status` should be `Running`. If it isn't, start it and check again:

```powershell
Start-Service HyperVolumeAgent
Get-Service HyperVolumeAgent
```

If the service stops again straight away, look at the agent's log for the reason:

```powershell
cd "C:\Program Files\HyperVolume\Agent"
.\HyperVolume.Agent.exe logs --since 1h --level err
```

### 2. Is the host Windows Server 2016 or later?

Hyper-V sockets between a host and its VMs need Windows Server 2016 or later. On the Hyper-V host:

```powershell
Get-CimInstance Win32_OperatingSystem | Select-Object Caption, BuildNumber
```

`BuildNumber` should be `14393` (Windows Server 2016) or higher.

### 3. Is Guest Services turned on for the VM?

Each Kubernetes node VM needs the **Guest Service Interface** integration service turned on.

In Hyper-V Manager, open the VM's **Settings**, select **Integration Services**, and tick **Guest services**.

Or, in PowerShell on the host (replace `k8s-node-1` with the VM's name):

```powershell
Get-VMIntegrationService -VMName k8s-node-1 -Name "Guest Service Interface"
Enable-VMIntegrationService -VMName k8s-node-1 -Name "Guest Service Interface"
```

To turn it on for every node VM at once, for example all VMs whose names start with `k3s-prod-`:

```powershell
Get-VM -Name "k3s-prod-*" | Enable-VMIntegrationService -Name "Guest Service Interface"
```

### 4. Is the agent's port still registered with Hyper-V?

The node VMs reach the agent on port 54810. Hyper-V only lets guests use that port while it's registered on the host, and the installer registers it with this registry key:

`HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\0000d61a-facb-11e6-bd58-64006a7986d3`

The key's name is the port in Hyper-V's form: `0000d61a` is 54810 in hexadecimal. Check it's still there:

```powershell
Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\0000d61a-facb-11e6-bd58-64006a7986d3"
```

You should see `ElementName : HyperVolume Agent`. If the key is missing, repair the installation (**Programs and Features** → **HyperVolume Agent** → **Repair**), or recreate the key and restart the agent:

```powershell
New-Item "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices\0000d61a-facb-11e6-bd58-64006a7986d3" -Force |
    New-ItemProperty -Name ElementName -Value "HyperVolume Agent" -PropertyType String -Force
Restart-Service HyperVolumeAgent
```

If you changed the agent's port in `agent.json`, the key name must match the new port: its first eight characters are the port number in hexadecimal (`'{0:x8}' -f 54810` gives `0000d61a`).

### 5. Does the node VM's kernel support Hyper-V sockets?

The node VM needs Linux kernel **5.10 or later** with the `hv_sock` module, which gives the guest its side of Hyper-V sockets (vsock). On each Ubuntu node, check the kernel version:

```bash
uname -r
```

Then check that `hv_sock` is available and loaded:

```bash
modinfo hv_sock
lsmod | grep hv_sock
```

If `lsmod` shows nothing, load it, and make it load at every boot:

```bash
sudo modprobe hv_sock
echo hv_sock | sudo tee /etc/modules-load.d/hv_sock.conf
```

If `modinfo` says the module isn't found, install the kernel's extra modules and try again:

```bash
sudo apt install linux-modules-extra-$(uname -r)
sudo modprobe hv_sock
```

### 6. Can the VM reach the agent?

Send the agent a `ping` from the node VM. A ping doesn't need the pool key, so it only tests the connection. Install `socat` on the node:

```bash
sudo apt install socat
```

Then send the ping to the host (always CID 2 from inside a VM) on port 54810:

```bash
echo '{"type":"ping"}' | socat -t 60 - VSOCK-CONNECT:2:54810
```

The agent answers with a `pong`, for example:

```json
{"type":"pong","protocolVersion":1,"agentVersion":"0.1.0","authRequired":true}
```

If you get a `pong`, the host and VM can talk, and any remaining problem is elsewhere (the pool, the key or the storage). If you get no answer or `Connection refused`, go back through steps 1 to 5 on this VM's host. Make sure you test the host the VM is actually running on: after a live migration, that's the new one.

### 7. Is the CSI driver deployed and running?

From a machine with `kubectl` and `helm` access to the cluster, check the chart is installed:

```powershell
helm list -n hypervolume-system
```

The `hypervolume` release should show `STATUS` `deployed`. Then check the pods:

```powershell
kubectl get pods -n hypervolume-system -o wide
```

There should be one `hypervolume-csi-node-…` pod on every node, plus the resizer pod, all `Running` with every container ready (for example `4/4`). Check that the driver has registered on every node:

```powershell
kubectl get csinode
```

Each node should list `csi.hypervolume.io` under `DRIVERS`. If a node pod isn't ready, see why:

```powershell
kubectl describe pod -n hypervolume-system <node pod>
kubectl logs -n hypervolume-system <node pod> -c hypervolume-csi
kubectl get --raw "/api/v1/namespaces/hypervolume-system/pods/<node pod>:9811/proxy/readyz"
```

`/readyz` gives the reason in one line per problem, for example `agent: …` when the driver can't reach the agent or its key was refused. If the key was refused, check the `hypervolume-auth` Secret holds the key from `auth show-key`.

### 8. What do the logs and the PVC say?

With everything above confirmed, look at what happened to the volume itself. On the Kubernetes side, check the PVC and its events:

```powershell
kubectl get pvc <pvc name> -n <namespace>
kubectl describe pvc <pvc name> -n <namespace>
```

The `Events` at the bottom of `describe` show each step (provisioning, attaching, resizing) and any error from the driver. A PVC left `Pending` with `WaitForFirstConsumer` is normal until a pod using it is scheduled. Once it's `Bound`, the `VOLUME` column gives the volume's name (`pvc-…`), which is also its VHDX file name. The pod's own events show mount problems:

```powershell
kubectl describe pod <pod name> -n <namespace>
```

On the Hyper-V host the volume was created or attached on, see what the agent did, and find the volume's state:

```powershell
cd "C:\Program Files\HyperVolume\Agent"
.\HyperVolume.Agent.exe logs --since 1h --grep <volume name>
.\HyperVolume.Agent.exe logs --since 1h --level wrn
.\HyperVolume.Agent.exe volume list --pool <pool>
.\HyperVolume.Agent.exe volume show --pool <pool> --name <volume name>
```

`volume list` shows every volume in the pool with its size, which VM holds its lease and on which host, the lease's state (`live`, `pinned (VM saved)`, `expired` and so on) and which VM on this host has it attached. Leave out `--pool` to list every pool. `volume show` gives one volume's lease, which VM has it attached and a one-line verdict, with a suggested fix if it's stuck. Leave out `--pool` for the default pool. See [Command line](command-line.md#volumes) for both.

Some things the agent logs are normal on a busy cluster and aren't warnings: a VM closing its connection (when it's saved, migrated, paused or restarted) and a lease moving to a new host after a live migration or failover are logged at Information. A lease file that another agent is writing at that moment is retried for a few seconds, and only logged as a Warning if the same volume's lease stays busy for three reconcile cycles in a row.

If you still can't find the cause, run `support snapshot` on every host and `support pack` on one (see [Command line](command-line.md#support)), and include the zip when you report the problem.

> [!NOTE]
> A snapshot masks secrets and removes pool keys, but it still contains information about your hosts and VMs: names, settings, the storage layout and logs. Look through it first, and decide for yourself whether to share it. You can always report the problem without it.

## Defender won't take the exclusion

The installer adds a Microsoft Defender Antivirus exclusion for the VHDX folder, but never fails the installation if Defender refuses it. Check on each host, from an elevated prompt:

```powershell
cd "C:\Program Files\HyperVolume\Agent"
.\HyperVolume.Agent.exe defender show
```

If `Excluded:` says `no`, run `.\HyperVolume.Agent.exe defender add`. If that fails, Defender's settings are probably managed centrally (Group Policy, Intune, Configuration Manager or Microsoft Defender for Endpoint, where local exclusions may be ignored), or tamper protection blocks the change. Add the exclusion for the VHDX folder there. If Defender isn't the active antivirus, `defender show` says so: exclude the folder in the antivirus product you use.

## A volume stays held after a host reboot or a saved VM

If a node VM was **saved** (by `Save-VM`, or by a host shutdown with the VM's automatic stop action left at Hyper-V's default, Save), HyperVolume keeps its volumes for it with no time limit: the VM's memory still has them mounted, and it would write to them as soon as it's resumed. `volume list` shows them as `pinned (VM saved)` (or `pinned (host shutdown)`), and `volume show` says `held while <vm> is saved` (or `pinned for a host shutdown`). To free them, either resume the VM, or discard its saved state or turn it off (`Remove-VMSavedState -VMName <vm>`, or `Stop-VM -Name <vm> -TurnOff`), after which the agent detaches the volumes within a few seconds. If the VM or its host is gone for good, release the lease by hand with `volume release-lease` (see [Command line](command-line.md#releasing-a-lease-by-hand)).

To stop it happening again, set node VMs to shut down instead (see [Prepare the node VMs](getting-started.md#prepare-the-node-vms)). The agent warns about every node VM still set to Save, in its log and as an `AgentWarning` event on the node.
