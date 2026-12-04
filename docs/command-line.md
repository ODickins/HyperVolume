[← Back to README](../README.md)

# Command line

The HyperVolume agent's command line (`HyperVolume.Agent.exe`) lets you see the state of HyperVolume and manage it from any Hyper-V host. Every host reads the same shared files on the storage, so each one gives the same view.

<br>

## Overview

The command line is the easier way to change how the agent is configured, instead of editing its JSON files by hand on the host. Each change is checked with the agent's own rules before it is saved, so a typo can't leave the service with a broken configuration.

## Getting started

To use the command line, open an elevated command prompt (Run as administrator) and go to the HyperVolume installation folder. By default, that's:

```powershell
cd "C:\Program Files\HyperVolume\Agent"
```

## Setup

| Command | What it does |
|---|---|
| `configure` | Creates or changes this host's `agent.json`: the VHDX root, port, polling intervals and logging. |
| `config validate` | Checks an `agent.json` or `cluster.json` file with the agent's own rules. No elevation needed. |
| `storage show` | Shows the VHDX root's storage ID, when it was created and by which host. |
| `storage regenerate-id` | Gives a copied VHDX root a new storage ID. Needs `--confirm`. |

## Managing pools

### Choosing a pool

`pool` commands take the pool's name straight after the verb (`pool set prod-k3s --quota 500`); there's no `--pool` option here. To change the default pool, leave the name out (`pool set --quota 50`).
### Commands

| Command | What it does |
|---|---|
| `pool list` | Lists every pool with its limits, usage, VM patterns and key state. |
| `pool add` | Adds a pool, optionally with a quota, VM name patterns, limits and a description. |
| `pool remove` | Removes a pool from the configuration (only once it holds no volumes). Its folder is kept. |
| `pool set` | Changes a pool's quota, per-volume cap, volume limit or description, or suspends or resumes it. |
| `pool add-pattern` | Adds a VM name pattern to a pool. |
| `pool remove-pattern` | Removes a VM name pattern from a pool. |
| `pool resolve` | Shows which pool a VM would be assigned to. |
| `pool default` | Turns the default pool on or off. |
| `pool allow-implicit` | Allows or refuses pools named only by a VM's Notes tag. |

### Example

Create a pool called `prod`, then add every VM whose name starts with `k3s-prod-` to it:

```powershell
.\HyperVolume.Agent.exe pool add prod
.\HyperVolume.Agent.exe pool add-pattern prod "k3s-prod-*"
```

### Example: require every VM to be assigned

By default, any VM that doesn't match a pool goes into the default pool and can start getting disks. To stop that, so a VM only gets disks once it's assigned to a pool, turn off the default pool:

```powershell
.\HyperVolume.Agent.exe pool default --disable
.\HyperVolume.Agent.exe pool allow-implicit false
```

`pool allow-implicit false` also stops a VM from creating a pool of its own through a `hypervolume:pool=<name>` tag in its Notes. With both turned off, a VM that matches no pool's pattern, or whose tag names a pool that isn't configured, is refused. Volumes already in the default pool stay where they are.

## Managing authentication

Each pool has its own key. Choose the pool with `--pool <name>` (for example `auth show-key --pool prod-k3s`), or leave it out for the default pool. `auth list` covers every pool and takes no `--pool`.

| Command | What it does |
|---|---|
| `auth init` | Creates a pool's key if it's missing. |
| `auth show-key` | Prints a pool's key and how to put it in the `hypervolume-auth` Secret. |
| `auth rotate-key` | Replaces a pool's key, keeping the old one for a grace period. Needs `--confirm`. |
| `auth list` | Lists every pool's key state and key file permissions. |

### Example

Create the `prod` pool's key, then show it so you can put it in the cluster's `hypervolume-auth` Secret:

```powershell
.\HyperVolume.Agent.exe auth init --pool prod
.\HyperVolume.Agent.exe auth show-key --pool prod
```

## Volumes

Volume names are only unique within a pool, so choose the pool with `--pool <name>` (for example `volume show --pool prod-k3s --name pvc-…`), or leave it out for the default pool.

| Command | What it does |
|---|---|
| `volume show` | Shows a volume's size, lease, attachments and how to free it. Read-only. |

### Example

```powershell
.\HyperVolume.Agent.exe volume show --pool prod --name pvc-0b6f3c1e-8a2d-4f5b-9c7e-1d2a3b4c5d6e
```

## Managing logging

These commands are an easy way to view the agent's logs without having to find the files on disk, and to change the service's log level while it runs.

| Command | What it does |
|---|---|
| `logs` | Pages through every log in the agent's log folder, merged by time. No elevation needed. |
| `logs tail` | Follows every log live. No elevation needed. |
| `logs list` | Shows the log folder, its files and the current log level. No elevation needed. |
| `logs level` | Shows or sets the service's log level, cluster-wide or per host, applied live. |

### Setting the log level

```powershell
.\HyperVolume.Agent.exe logs level <level> [--host <name>] [--source <prefix>] [--for <duration> | --until <time> | --no-expiry]
.\HyperVolume.Agent.exe logs level reset [--host <name>] [--source <prefix>] [--all]
.\HyperVolume.Agent.exe logs level
```

The level is stored in the shared `cluster.json`, so every host picks it up within `ClusterConfigPollSeconds` (30 seconds by default), with no restart. On its own, `logs level` shows the current settings and each host's effective level.

| Parameter | Valid values |
|---|---|
| `<level>` | `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal` (any case), or `vrb`, `dbg`, `inf`, `wrn`, `err`, `ftl` |
| `--host <name>` | Sets the level on one host only. Use `.` for this host. Without it, the level applies to every host. |
| `--source <prefix>` | Sets the level for one part of the agent only, by namespace or type name, for example `HyperVolume.Agent.Leases`. |
| `--for <duration>` | Expires the setting after a time, such as `30m`, `2h` or `1d` (between 1 minute and 7 days). |
| `--until <time>` | Expires the setting at a local time (`2026-12-04T15:00`, or `15:00` today) or a UTC time ending in `Z`, between 1 minute and 7 days ahead. |
| `--no-expiry` | Keeps the setting until you change it. |
| `--all` | With `reset`, removes every log level setting. Can't be combined with `--host` or `--source`. |

`Debug` and `Verbose` expire after 1 hour unless you give `--for`, `--until` or `--no-expiry`, so a forgotten setting can't fill the disk. Once a setting expires, the host goes back to the level in its own `agent.json`. Use `reset` to remove a setting early. After each change, the command prints the command that would undo it.

Examples:

```powershell
.\HyperVolume.Agent.exe logs level debug --for 2h
.\HyperVolume.Agent.exe logs level verbose --host hv01 --source HyperVolume.Agent.Leases
.\HyperVolume.Agent.exe logs level reset --all
```

## Support

These commands are an easy way to gather everything needed to track down a problem, if one ever occurs. A snapshot collects the host's environment, settings (with secrets masked) and logs; a pack zips the newest snapshot from every host into a single file to send.

`support snapshot --volume <name>` puts that volume first in the snapshot's summary. Add `--pool <name>` after it when the volume isn't in the default pool.

| Command | What it does |
|---|---|
| `support snapshot` | Collects this host's environment, settings (secrets masked) and logs for a support request. |
| `support list` | Lists the snapshots and packs. |
| `support pack` | Packs every host's newest snapshot into one zip to send. |
| `support clean` | Deletes old snapshots. Needs `--confirm`. |

### Example

```powershell
# Run this on every Hyper-V host
.\HyperVolume.Agent.exe support snapshot

# Then, on any one host, zip the newest snapshot from every host
.\HyperVolume.Agent.exe support pack
```

> [!NOTE]
> Snapshots and packs are created so that only SYSTEM and Administrators can open them, because they hold the host's configuration and logs. By default the zip is saved in `C:\ProgramData\HyperVolume\support\packs\`. To open it or send it from a non-elevated session, copy it out from an elevated prompt or change its permissions first.

## Other

| Command | What it does |
|---|---|
| `run` | Runs the agent in the console instead of as the service, for debugging. Stop the service first. |
| `help` | Shows a summary of every command. No elevation needed. |

For a command's options, run `HyperVolume.Agent.exe <command> --help`.
