[← Back to README](../README.md)

# Security and key management

HyperVolume is designed so that a Kubernetes cluster never holds credentials for your Hyper-V hosts, and nothing is exposed on the network. This page explains how that works, what protects what, and how to look after the keys.

<br>

## How the pieces talk

The CSI driver in each node VM talks to the agent on its own Hyper-V host over a **Hyper-V socket** (AF_VSOCK in the guest, AF_HYPERV on the host). This is a direct channel between a VM and its host, run by the hypervisor:

- **No network exposure.** The agent doesn't listen on any IP address. There is no port to firewall and nothing reachable from another machine.
- **No host credentials in the cluster.** There is no WinRM, no SSH, and no Hyper-V account or password stored in Kubernetes.
- **Identity from the hypervisor.** The agent learns which VM is calling from the socket itself, never from anything in the request. A VM can only ever ask for disks for itself, and only on its own host.

## Two checks on every request

Every request except a simple `ping` must pass two checks:

1. **Which VM is calling?** Taken from the socket. The VM must be allowed, and assigned to a pool.
2. **Does it hold that pool's key?** The request must carry the pool's key.

The second check exists because a Hyper-V socket proves *which VM* is calling, not *which process* inside it. Any pod on a node could open the socket, so the key, held only by the CSI driver, proves the caller may act on that pool's volumes.

A key never works outside its own pool, and the right key is always accepted. There's no lockout that a misbehaving pod could trigger against the driver.

## Pools are the trust boundary

A pool is one Kubernetes cluster's share of the storage: its own folder of VHDX files and its own key. Everything the agent does for a VM stays inside that VM's pool, so development, UAT and production can share the same hosts and storage without reaching each other's volumes.

Within a pool, a compromised node can reach the other volumes in the same pool. This matches Kubernetes' own model, where a compromised node can already reach any volume that could be scheduled on it. If two clusters mustn't trust each other, give them separate pools.

To make sure no VM gets disks until you've assigned it to a pool, turn off the default pool and implicit pools (see [Command line](command-line.md#managing-pools)).

## What the agent will and won't do

- It only creates, attaches and deletes VHDX files inside its configured VHDX folder, and only for VMs on its allow-list.
- It only deletes a volume when asked to explicitly, and only when no VM has it attached and no lease holds it.
- It never touches a checkpoint's differencing disk (`.avhdx`), so it can't lose data written since a checkpoint.
- Its replies to a VM never include host paths, the host's full name, or details of other pools or hosts, apart from the short names of the VM and host holding a volume in the caller's own pool. The full detail goes into the agent's log on the host.

## Pool keys

### Where keys are kept

Each pool's key is kept on the storage, at `<VHDX folder>\_keys\<pool>.json`, so every host in a cluster uses the same key. The `_keys` folder and every key file can only be read by SYSTEM and Administrators.

The agent checks those permissions every time it reads a key:

- If someone else could **change** a key file or the `_keys` folder, the agent stops trusting it and refuses that pool's requests until it's fixed. Someone who can write a key could plant one they know.
- If someone else could only **read** it, the agent logs an error but keeps working.

`auth list` shows each key's state and the result of these checks.

### Getting a key into the cluster

Create and show a pool's key on any host from an elevated prompt (leave out `--pool` for the default pool):

```powershell
.\HyperVolume.Agent.exe auth init --pool prod
.\HyperVolume.Agent.exe auth show-key --pool prod
```

The key goes into the `hypervolume-auth` Secret in the `hypervolume-system` namespace (see [Installing and getting started](getting-started.md#3-install-the-helm-chart)). `auth show-key` also prints steps to create the Secret from a file, which keeps the key off the command line and out of your shell history.

### Protecting the key in the cluster

Anyone who can read the `hypervolume-auth` Secret, or create or exec into pods in `hypervolume-system`, can read the key. So:

- Run nothing else in `hypervolume-system`.
- Limit who can read Secrets in that namespace.
- Delete any file you used to create the Secret.

The agent never writes a key, or any part of it, to its logs, and neither does the CSI driver.

### Rotating a key

Rotate a pool's key with no downtime:

```powershell
.\HyperVolume.Agent.exe auth rotate-key --pool prod --confirm
```

The new key is printed with the steps to update the Secret. The old key keeps working for a grace period (60 minutes by default; set it with `--grace-minutes`) while the cluster picks up the new Secret. The driver re-reads the Secret as it changes, so no pods need restarting. Once the grace period ends, only the new key works. The agent log names any node still using the old key.

You can't rotate again while an older key is still in its grace period, because nodes still on it would be refused. `--force` overrides this.

### If a key may be exposed

If a key may have been seen by someone it shouldn't have, rotate it with no grace period, so the old key stops working at once:

```powershell
.\HyperVolume.Agent.exe auth rotate-key --pool prod --confirm --grace-minutes 0
```

Then update the Secret straight away. Until each node picks it up, its volume requests are refused.

If the agent reports a key file or the `_keys` folder as unsafe, first restrict it to SYSTEM and Administrators, then rotate the key with `--grace-minutes 0` as above. The old key can't be trusted, because someone else could have planted or read it. If the `_keys` folder was unsafe, rotate every pool's key.

Never delete a key file to "reset" it. The agent won't silently create a new key for a pool that's in use, because the cluster's Secret would stop matching. Restore the file, or run `auth init` to create a new key and update the Secret.

## Securing the Hyper-V hosts

- **Administrators are trusted.** Anyone with administrator rights on a Hyper-V host can read every pool's key and change any configuration. Keep that group small.
- **Agent settings.** The installer restricts `C:\ProgramData\HyperVolume`, which holds `agent.json`, to SYSTEM and Administrators (Users can read it). `agent.json` decides which folder the agent manages.
- **The VHDX folder.** The folders HyperVolume creates (pool folders, `_keys`, `_config`, `_hosts`, `_support`) are restricted to SYSTEM and Administrators when they're created. Hyper-V adds its own entries to a pool folder when it first attaches a disk from it, which is expected; nothing secret is kept there. Don't loosen any of them yourself.
- **Clocks.** Leases expire by wall-clock time across hosts, so keep every host's clock in sync (domain time or NTP).
- **Antivirus.** The installer adds a Microsoft Defender Antivirus exclusion for the VHDX folder, through the agent's `defender add` command (`DEFENDEREXCLUSION=0` opts out). Only the installer and the `defender` command change Defender's settings; the agent service never does. What HyperVolume added is recorded in `defender.json` beside `agent.json`, every change is written to the audit log, and `defender remove` (run at uninstall) removes only those entries, never an exclusion an administrator added.
- **Support snapshots.** Snapshots and packs mask secrets and scrub pool keys, but they still contain the host's configuration and logs. They're readable only by administrators. Check what you send.
- **The service account.** The agent runs as LocalSystem in this release. Moving it to a less privileged account is planned.

## Reporting a vulnerability

Please don't open a public issue for a security problem. Report it privately through GitHub's **Report a vulnerability** option on the repository's **Security** tab.
