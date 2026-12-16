[← Back to README](../README.md)

# Monitoring

HyperVolume reports its health in four places: each node's readiness, Prometheus metrics, Kubernetes events, and the agent's log on each Hyper-V host.

<br>

## Readiness

The CSI driver on each node is **Ready** only when all of these are true:

- the host's agent answered its last check-in and knows about this VM;
- the driver's startup self-check passed (the kubelet folder, mount propagation and the host's `/dev`);
- kubelet hasn't used a folder outside the chart's `kubeletDir`;
- the node can register: the VM has a free SCSI slot, or already has HyperVolume disks attached;
- the storage the node can reach hasn't changed since the driver started.

```powershell
kubectl get pods -n hypervolume-system
```

A node driver that isn't Ready explains why. Ask its `/readyz` endpoint (port 9811), which answers `ok` or one reason per line:

```powershell
kubectl get --raw "/api/v1/namespaces/hypervolume-system/pods/<node pod>:9811/proxy/readyz"
```

A driver that isn't Ready is never restarted. It keeps unmounting and detaching volumes, so pods can still leave the node.

## Metrics

Every driver pod serves Prometheus metrics at `/metrics` on port 9811. Labels never include a volume name, path or key.

| Metric | Labels | What it shows |
|---|---|---|
| `hypervolume_csi_ready` | | 1 when the node driver is Ready, else 0 |
| `hypervolume_csi_agent_ready`, `hypervolume_csi_self_check_passed`, `hypervolume_csi_storage_id_changed` | | The parts of readiness (1 or 0) |
| `hypervolume_csi_rpc_duration_seconds` | `method`, `code` | Every CSI call Kubernetes makes, and its result |
| `hypervolume_csi_agent_request_duration_seconds` | `request`, `result` | Every request to the agent: `ok`, the agent's error code, or a connection problem |
| `hypervolume_csi_handshake_warnings` | `code` | Warnings from the agent (`checkpointsEnabled`, `hasCheckpoints`, `configOutOfSync`, `storageIdMismatch`, `hyperVUnavailable`, `vmAutomaticStopSaves`) |
| `hypervolume_csi_orphan_volumes` | | Volumes attached to the node that nothing uses |
| `hypervolume_csi_orphan_volumes_reported_total` | | Times an unused attached volume was reported (one per volume per check) |
| `hypervolume_csi_scsi_free_slots`, `hypervolume_csi_volumes_attached`, `hypervolume_csi_volumes_max` | | The VM's free SCSI slots, and attached and maximum volumes |
| `hypervolume_csi_pool_quota_bytes`, `hypervolume_csi_pool_used_virtual_bytes` | | The pool's quota (if it has one) and how much is allocated |
| `hypervolume_csi_agent_connections`, `hypervolume_csi_agent_waiting` | | Connections to the agent, and requests waiting for one |
| `hypervolume_csi_node_events_total` | `reason` | Kubernetes events raised, on the Node or a PVC (see below) |

### Prometheus Operator

If your cluster runs the Prometheus Operator, the chart can add a `PodMonitor` that scrapes the drivers and a `PrometheusRule` with the alerts below:

```powershell
helm upgrade hypervolume-csi oci://ghcr.io/odickins/charts/hypervolume-csi --version <version> --namespace hypervolume-system --reset-then-reuse-values --set metrics.podMonitor.enabled=true --set metrics.prometheusRule.enabled=true
```

Both are only created when the operator's resource types exist in the cluster. If your Prometheus picks up monitors by label, add that label under `metrics.podMonitor` (see the chart's README).

### Suggested alerts

| Alert when | Means |
|---|---|
| `hypervolume_csi_ready == 0` for 10 minutes | A node can't get new volumes |
| `hypervolume_csi_storage_id_changed == 1` | The storage a node reaches has changed; its volumes may not schedule |
| `hypervolume_csi_orphan_volumes > 0` | A volume is attached to a node but unused |
| `hypervolume_csi_handshake_warnings > 0` | A node VM has checkpoints or is set to be saved at a host shutdown, Hyper-V on its host isn't answering, or the hosts disagree on configuration or storage |
| `hypervolume_csi_scsi_free_slots == 0` | A node VM can't take any more disks |
| a rising rate of `hypervolume_csi_agent_request_duration_seconds_count{result!="ok"}` | Requests to the agent are failing |

## Kubernetes events

The driver raises Warning events on its own Node, at most one per problem every 30 minutes:

```powershell
kubectl get events -n default --field-selector involvedObject.kind=Node,source=csi.hypervolume.io
```

| Reason | Meaning |
|---|---|
| `OrphanedVolume` | A volume is attached to the node but nothing uses it |
| `StorageIdChanged` | The storage the node reaches has changed since the driver started |
| `CheckpointWarning` | The node VM can take checkpoints, or has some. Turn them off with `Set-VM -CheckpointType Disabled` |
| `AgentWarning` | Another Hyper-V host has a different configuration or storage ID (see the agent log), Hyper-V on the node's host isn't answering, or the node VM is set to be saved at a host shutdown. The event's message says which, and what to do |
| `SelfCheckFailed` | The startup self-check failed: the kubelet folder, mount propagation or the host's `/dev` |
| `NoFreeScsiSlots` | The node VM has no free SCSI slot, so new volumes can't attach |
| `KubeletDirMismatch` | Kubelet uses a different folder from the chart's `kubeletDir`, so the driver refuses to attach or mount volumes. Set `kubeletDir` to kubelet's folder (on MicroK8s, use `values.microk8s.yaml`) |

A refused resize is reported on the PVC instead, as `ExpansionRefused`: the pool's quota or limits, free space on the storage, or a suspended pool. See it with `kubectl describe pvc <name>`.

## On the Hyper-V hosts

The agent logs to `C:\ProgramData\HyperVolume\logs` on each host. Read them with the command line rather than opening the files:

```powershell
.\HyperVolume.Agent.exe logs tail
.\HyperVolume.Agent.exe logs --since 1h --level wrn
```

The agent also writes start, stop and fatal errors to the Windows Event Log (source **HyperVolume Agent**), so existing Windows monitoring can pick those up. To get more detail for a while, raise the log level on every host at once with `logs level debug` (see [Command line](command-line.md#managing-logging)).
