[← Back to README](../README.md)

# Command line

The HyperVolume agent's command line (`HyperVolume.Agent.exe`) lets you see the state of HyperVolume and manage it from any Hyper-V host. Settings that every host shares (pools, keys, log levels) live on the storage, so you can change them from any host. Some commands only see the host they run on: `configure`, `defender`, `logs` and `support snapshot`. The `volume` commands see every volume on the storage, but only this host's VMs.

<br>

## Overview

The command line is the easier way to change how the agent is configured, instead of editing its JSON files by hand on the host. Each change is checked with the agent's own rules before it is saved, so a typo can't leave the service with a broken configuration.

## Getting started

Open a command prompt and go to the HyperVolume installation folder. By default, that's:

```powershell
cd "C:\Program Files\HyperVolume\Agent"
```

Most commands need an **elevated** prompt (Run as administrator). The ones that don't are marked "No elevation needed" below.

Running `HyperVolume.Agent.exe` with no arguments in a prompt prints a summary of every command and exits; it never starts the agent. The service, which the MSI installs and starts, runs the agent.

### The HyperVolume console

The quickest way in is the **HyperVolume Agent Console** in the Start menu. It asks for administrator (UAC) as it opens and gives you a `hypervolume>` prompt where you type the commands below without the exe name:

```text
hypervolume> pool list
hypervolume> auth show-key --pool web
```

Each command works exactly as it does from PowerShell, with the same output and checks. A command that fails shows its exit code, and the console stays open. Lines copied from this page that start with `HyperVolume.Agent.exe` work too. Quote a value with spaces in `"…"` or `'…'`; backslashes in paths are typed as they are.

You can also open the console by double-clicking `HyperVolume.Agent.exe` in Explorer, or by running `HyperVolume.Agent.exe shell` in a prompt you already have open.

| In the console | What it does |
|---|---|
| `help` | The summary of every command, and these console words. |
| `help <command>` | That command's usage, the same as `<command> --help`. |
| `elevate` | Reopens the console as administrator in a new window. If you decline the UAC prompt, the console stays as it is; an unelevated console says so when it opens. |
| `cls` or `clear` | Clears the screen. |
| `exit` or `quit` | Closes the console. Ctrl+Z then Enter does too. |

Ctrl+C at the prompt clears the line. While a command runs, Ctrl+C behaves as it does in PowerShell: `logs` (but not `logs level`) and `support` stop cleanly and return to the prompt; any other command closes the console. `run` can't be used from the console. To turn colour off, open it with `HyperVolume.Agent.exe --no-colour shell`. If you set `HYPERVOLUME_AGENT_SETTINGS`, open an elevated prompt, set it there and run `shell`: the console won't reopen itself as administrator while it is set, because the elevated window wouldn't see it.

### Help

| Form | What it shows |
|---|---|
| `help`, `--help`, `-h` or `/?` | The summary of every command. |
| `<command> --help` | That command's usage, for example `pool --help` or `logs level --help`. |
| `<command> <verb> --help` | The same, straight after a verb, for example `pool add --help` or `volume show -h`. |

### Common to every command

| | |
|---|---|
| **Exit codes** | `0` success (including "No change" and "nothing to release"), `1` failure or refusal, `2` usage error (an unknown command or option, a missing value, or a missing `--confirm`). |
| **Colour** | Output is coloured on a capable console. `--no-colour` (or `--no-color`) turns it off; it must come **before** the command, for example `.\HyperVolume.Agent.exe --no-colour pool list`. Colour is also off when output is redirected to a file, or when the `NO_COLOR` environment variable is set. |
| **Audit log** | Commands that change something write a line to `audit-YYYYMMDD.log` in the agent's log folder: who ran what, on which host, and what changed. Two exceptions: `configure` isn't audited, and `auth init` doesn't record the user. Pool keys never appear in it. View it with `logs --log audit`. |
| **VHDX root** | `pool`, `auth`, `volume`, `storage` and `logs level` need the VHDX root to be available (the folder and its `.hypervolume` marker readable). |

## Setup

| Command | What it does |
|---|---|
| `configure` | Creates or changes this host's `agent.json`. |
| `config validate <path>` | Checks an `agent.json` or `cluster.json` file with the agent's own rules. No elevation needed. |
| `storage show` | Shows the VHDX root's storage ID, when it was created and by which host. No elevation needed. |
| `storage regenerate-id --confirm` | Gives a copied VHDX root a new storage ID. Audited. |
| `defender [show]` / `add` / `remove` | Shows, adds or removes the Microsoft Defender Antivirus exclusion for the VHDX root. `add` and `remove` are audited. |

### configure

```powershell
.\HyperVolume.Agent.exe configure [--vhd-root <path>] [--create-vhd-root] [--port <n>] [--root-poll-interval <seconds>]
    [--cluster-config-poll <seconds>] [--hyperv-timeout <seconds>] [--log-directory <path>] [--log-level <level>]
```

With no options, `configure` creates `agent.json` with the defaults if it's missing, and otherwise changes nothing. With options, it changes only the settings you pass and keeps everything else in the file. It also writes the `.hypervolume` marker into the VHDX root if the folder exists and has none. The agent reads `agent.json` only when it starts, so restart the service after a change (`Restart-Service HyperVolumeAgent`).

| Option | Valid values |
|---|---|
| `--vhd-root <path>` | The folder for the VHDX files, an absolute path on the CSV. `""` clears it. |
| `--create-vhd-root` | Creates the VHDX root folder if it's missing. Only the last folder is created: its parent (the CSV mount point) must exist. |
| `--port <n>` | The Hyper-V socket (vsock) port, default `54810`. |
| `--root-poll-interval <seconds>` | How often the VHDX root is checked, 1–3600, default 15. |
| `--cluster-config-poll <seconds>` | How often the shared `cluster.json` is checked for changes, 1–3600, default 30. |
| `--hyperv-timeout <seconds>` | The longest one Hyper-V call may take, 5–300, default 30. |
| `--log-directory <path>` | The agent's log folder. |
| `--log-level <level>` | This host's base log level. `logs level` can override it for the cluster or one host. |

### config validate

```powershell
.\HyperVolume.Agent.exe config validate <path>
```

Prints every problem in the file at once. A file with an `Agent` or `Logging` section and no `schemaVersion` is checked as an `agent.json`, any other as a `cluster.json`. Exit `0` valid, `1` invalid or unreadable.

### storage

```powershell
.\HyperVolume.Agent.exe storage show
.\HyperVolume.Agent.exe storage regenerate-id --confirm
```

`regenerate-id` is only for an intentional copy of a VHDX root. Volumes created on the old ID won't schedule against the new one.

### defender

```powershell
.\HyperVolume.Agent.exe defender [show]
.\HyperVolume.Agent.exe defender add
.\HyperVolume.Agent.exe defender remove
```

Hyper-V's own Defender exclusions only cover VHDX files during real-time scans, not scheduled scans, and none of HyperVolume's other files (leases, keys, settings). These commands manage one Microsoft Defender Antivirus exclusion for the VHDX root named in `agent.json`. The installer runs `add` (unless `DEFENDEREXCLUSION=0`) and `remove` at uninstall. Every verb needs elevation, even `show`, because only administrators can read Defender's exclusions.

| Verb | What it does |
|---|---|
| `show` (or no verb) | Shows whether Defender is the active antivirus, real-time protection, automatic exclusions, and whether the VHDX root is excluded (exactly, or by a parent folder) and whether HyperVolume added it. |
| `add` | Adds the exclusion, reads Defender's list back to check it took, and records it in `defender.json` beside `agent.json`. Does nothing if the root is already excluded, or a parent folder is. After changing the VHDX root, run it again for the new one. |
| `remove` | Removes only the exclusions HyperVolume recorded, never one an administrator added (not even a parent folder's). Does nothing if HyperVolume added none. |

If Defender isn't installed, or isn't the active antivirus (for example passive mode beside another product), the command changes nothing and exits `0`: `show` and `add` tell you to exclude the VHDX root in your antivirus product instead, and `remove` keeps its record of what HyperVolume added. If Defender won't take the change (its settings are managed by Group Policy, Intune, Configuration Manager or Defender for Endpoint, or tamper protection blocks it), `add` and `remove` say so and exit `1`: add or remove the exclusion wherever Defender is managed. Exit codes are `0` done or nothing to do, `1` failure (also not elevated, or no VHDX root configured for `show` and `add`), `2` usage.

## Managing pools

### Choosing a pool

`pool` commands take the pool's name straight after the verb (`pool set prod-k3s --quota 500`); there's no `--pool` option here. To change the default pool, leave the name out (`pool set --quota 50`). Names are not case-sensitive (`Prod` is `prod`). `_default` and `default` are refused: leave the name out instead.

Every `pool` command except `list` and `resolve` edits the shared `cluster.json`, which every host picks up within 30 seconds by default (`ClusterConfigPollSeconds` in `agent.json`), and is audited. The file must have no comments, because the commands rewrite it.

### Commands

| Command | What it does |
|---|---|
| `pool list` | Lists every pool with its limits, usage, VM patterns and key state. |
| `pool add <name> [options]` | Adds a pool. |
| `pool remove <name> [--delete-key]` | Removes a pool from the configuration. Refused while its folder holds any volume. The folder itself is kept. |
| `pool set [<name>] [options]` | Changes a pool's limits or description, or suspends or resumes it. |
| `pool add-pattern <name> <pattern> [--position <n>]` | Adds a VM name pattern to a pool. `--position` puts it at that place in the list (1 = first). |
| `pool remove-pattern <name> <pattern>` | Removes a VM name pattern from a pool. |
| `pool resolve --vm <name> [--notes <text>]` | Shows which pool a VM would be assigned to, and why. Without `--notes`, it reads the VM's Notes from this host. |
| `pool default --enable` / `--disable` | Turns the default pool on or off. |
| `pool allow-implicit true` / `false` | Allows or refuses pools named only by a VM's Notes tag. |

### Options for add and set

| Option | Valid values |
|---|---|
| `--quota <GB>` | The pool's total size, in GiB of the volumes' maximum (virtual) size, from 1 to 1048576. `set` also takes `none` (no quota). |
| `--max-volume <GB>` | The largest single volume, in GiB, from 1 to 65536. `set` also takes `none`. |
| `--max-volumes <n>` | The most volumes the pool may hold, from 1 to 1000000. `set` also takes `none`. |
| `--pattern <p>` | `add` only, and can be repeated. A VM name pattern; `*` and `?` are wildcards, matched against the whole name, not case-sensitive. |
| `--suspend` / `--resume` | Refuses new volumes and growing existing ones in the pool, or allows them again. Existing volumes keep working. `--resume` is for `set` only. |
| `--description <text>` | A note for administrators, shown by `pool list`. `set` also takes `--clear-description`. |
| `--force` | Saves a limit lower than what the pool already uses (or a limit when usage can't be measured), with a warning. Without it, that's refused. |

`--delete-key` on `remove` also deletes the pool's key file, after the configuration is saved. If that delete fails, run the same command again; never delete the key file by hand.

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

Each pool has its own key. Choose the pool with `--pool <name>` (for example `auth show-key --pool prod-k3s`), or leave it out for the default pool (`--pool _default` and `--pool default` are refused). `auth list` covers every pool and takes no `--pool`.

| Command | What it does |
|---|---|
| `auth init [--pool <name>]` | Creates the pool's folder and key if they're missing. Never replaces an existing key. |
| `auth show-key [--pool <name>] [--force]` | Prints the pool's key and how to put it in the `hypervolume-auth` Secret. Audited. |
| `auth rotate-key [--pool <name>] --confirm [--grace-minutes <n>] [--force]` | Replaces the pool's key. Audited. |
| `auth list` | Lists every pool's key state and key file permissions. Never prints keys. |

`show-key` refuses (exit `2`) to print a key the agent wouldn't trust, because someone other than SYSTEM and Administrators could have changed its file. Fix the file's permissions, then rotate the key with `--grace-minutes 0`. `--force` prints the key anyway, with a warning.

`rotate-key` keeps the old key working for `--grace-minutes` (0–10080, default 60) so nodes can pick up the new Secret. It's refused (exit `2`):
- while a previous key is still in its grace period (`--force` rotates anyway, and the older key stops working at once);
- with a grace period while the key file's permissions aren't restricted, because the old key may be known to someone else. Fix the permissions, then use `--grace-minutes 0`.

### Example

Create the `prod` pool's key, then show it so you can put it in the cluster's `hypervolume-auth` Secret:

```powershell
.\HyperVolume.Agent.exe auth init --pool prod
.\HyperVolume.Agent.exe auth show-key --pool prod
```

## Volumes

Volume names are only unique within a pool, so choose the pool with `--pool <name>`. For `volume show` and `volume release-lease`, leave it out for the default pool; for `volume list`, leaving it out lists every pool. All three commands look at this host's VMs only.

| Command | What it does |
|---|---|
| `volume list [--pool <name>]` | Lists the volumes in a pool, or in every pool folder on disk, with their size, lease and which VM on this host has them. Read-only. |
| `volume show [--pool <name>] --name <volume>` | Shows a volume's size, lease, attachments on this host, checkpoint state, a one-line verdict and how to free it. Read-only. |
| `volume release-lease [--pool <name>] --name <volume> --confirm [--force]` | Deletes the volume's lease, so another VM can attach it. Audited. |

### Listing volumes

```powershell
.\HyperVolume.Agent.exe volume list [--pool <name>]
```

Without `--pool`, `volume list` shows every pool folder on the storage, the default pool first. (This is unlike `volume show`, where leaving out `--pool` means the default pool.) Each pool has a heading with its number of volumes and their total virtual size, then one row per volume:

| Column | What it shows |
|---|---|
| `NAME` | The volume's name, which is also its VHDX file name. |
| `SIZE` | The virtual (maximum) size. When Hyper-V can't open the file (a VM on another host has it), the size is read from the file itself. `unknown` if it can't be read at all; `no .vhdx` for a lease file with no disk beside it. |
| `FILE` | What the `.vhdx` takes on disk. |
| `HELD BY` | The VM named in the volume's lease, or `-` when there's no readable lease. |
| `HOST` | The host that wrote the lease, or `-`. |
| `LEASE` | `live`, `pinned (VM saved)`, `pinned (host shutdown)`, `expired`, `unreadable` (a damaged lease file), `busy (try again)` (the lease file stayed in use while an agent was writing it) or `none`. |
| `ON <HOST>` | The VMs on this host that have the volume attached, with their state, and `via checkpoints` when they have it through a checkpoint chain. `?` when this host's VMs can't be listed. |

For example:

```text
_default (default pool)  2 volume(s), 30.00 GiB of virtual size
  NAME                                      SIZE       FILE      HELD BY     HOST  LEASE  ON HV01
  pvc-4c1d9e7a-2b3f-4e8a-9d6c-5f0a1b2c3d4e  10.00 GiB  1.37 GiB  k3s-node-1  hv01  live   k3s-node-1 (Running)
  pvc-9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d  20.00 GiB  0.25 GiB  -           -     none   -

prod  1 volume(s), 50.00 GiB of virtual size
  NAME                                      SIZE       FILE       HELD BY     HOST  LEASE    ON HV01
  pvc-0b6f3c1e-8a2d-4f5b-9c7e-1d2a3b4c5d6e  50.00 GiB  12.04 GiB  k3s-prod-2  hv02  expired  -
  pvc-7e6d5c4b-3a2f-4e1d-8c9b-0a1f2e3d4c5b  no .vhdx   -          k3s-prod-1  hv02  live     -

SIZE is the virtual (maximum) size, FILE what the .vhdx takes on disk. One volume's details: HyperVolume.Agent.exe volume show [--pool <pool>] --name <volume>
```

It exits `1` if this host's VMs or a pool folder can't be listed (the rest is still shown).

### Releasing a lease by hand

A lease says "this volume belongs to this VM". The agent releases it by itself when the VM is turned off or detaches the volume. Use `release-lease` only when that can't happen: the VM or its host is gone, or the VM was saved and will never be resumed (a saved VM's lease never expires on its own).

It's refused (exit `1`):
- **always**, while a VM on this host that isn't off has the volume attached. Turn it off or detach the volume first; the agent then releases the lease by itself.
- **unless you add `--force`**, when:
  - this host's VMs can't be listed (Hyper-V isn't answering);
  - the lease belongs to another host whose agent is still running;
  - the failover cluster still knows the lease's VM, or can't be asked;
  - the lease's host has a status file that can't be read.

Only use `--force` once you've checked by hand that the VM really is off or gone. If Hyper-V wasn't answering, it may start the VM again by itself once it does, so turn the VM off or remove the disk from it before anything else uses the volume.

With no lease, the command does nothing and exits `0`. A damaged lease file is never released by hand (exit `1`). If the lease changes while the command runs, it's left alone; run the command again.

### Example

```powershell
.\HyperVolume.Agent.exe volume list
.\HyperVolume.Agent.exe volume show --pool prod --name pvc-0b6f3c1e-8a2d-4f5b-9c7e-1d2a3b4c5d6e
.\HyperVolume.Agent.exe volume release-lease --pool prod --name pvc-0b6f3c1e-8a2d-4f5b-9c7e-1d2a3b4c5d6e --confirm
```

## Managing logging

These commands are an easy way to view the agent's logs without having to find the files on disk, and to change the service's log level while it runs.

| Command | What it does |
|---|---|
| `logs [filters] [--no-pager]` | Pages through every log in the agent's log folder, merged by time. No elevation needed. |
| `logs tail [-n <N>] [filters]` | Shows the last N entries (default 20), then follows every log live. Ctrl+C stops it. No elevation needed. |
| `logs list [--dir <folder>]` | Shows the log folder, its files and the current log level. No elevation needed. |
| `logs level` | Shows or sets the service's log level, cluster-wide or per host, applied live. Needs elevation, also to show it. |

### Filters

| Filter | Valid values |
|---|---|
| `--since <time>`, `--until <time>` | A duration back from now (`30m`, `2h`, `3d`), a date (`2026-12-04`, from midnight), a local date and time (`2026-12-04T13:00`), or a local time on its own (`13:00`, today). |
| `--level <level>` | The lowest level to show: `vrb`, `dbg`, `inf`, `wrn`, `err`, `ftl`, or the full names. |
| `--log <kind>[,<kind>]` | Only these logs, for example `agent` or `audit`. Default: all. |
| `--grep <text>` | Only entries containing this text. Not case-sensitive, and plain text, not a pattern. |
| `--full-source` | Shows the full name of the part of the agent that wrote each entry, not just its last part. |
| `--dir <folder>` | Reads this folder instead of the one in `agent.json`. |

`logs` opens a pager at the newest entries. Keys: Space or PgDn and `b` or PgUp to page, Enter or `j` and `k` to move a line, `g` and `G` for the oldest and newest, `/` to search, `n` for the next match, `q` to quit. With `--no-pager`, or when the output is redirected, every matching entry is printed instead.

### Setting the log level

```powershell
.\HyperVolume.Agent.exe logs level <level> [--host <name>] [--source <prefix>] [--for <duration> | --until <time> | --no-expiry]
.\HyperVolume.Agent.exe logs level reset [--host <name>] [--source <prefix>] [--all]
.\HyperVolume.Agent.exe logs level
```

The level is stored in the shared `cluster.json`, so every host picks it up within `ClusterConfigPollSeconds` (30 seconds by default), with no restart. On its own, `logs level` shows the current settings and each host's effective level. Changes are audited.

| Parameter | Valid values |
|---|---|
| `<level>` | `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal` (any case), or `vrb`, `dbg`, `inf`, `wrn`, `err`, `ftl` |
| `--host <name>` | Sets the level on one host only. Use `.` for this host. Without it, the level applies to every host. |
| `--source <prefix>` | Sets the level for one part of the agent only, by namespace or type name, for example `HyperVolume.Agent.Leases`. |
| `--for <duration>` | Expires the setting after a time, such as `30m`, `2h` or `1d` (between 1 minute and 7 days). |
| `--until <time>` | Expires the setting at a local time (`2026-12-04T15:00`, or `15:00` today) or a time with a zone (`2026-12-04T15:00Z`, `2026-12-04T15:00+01:00`), between 1 minute and 7 days ahead. |
| `--no-expiry` | Keeps the setting until you change it. |
| `--all` | With `reset`, removes every log level setting. Can't be combined with `--host` or `--source`. |

`Debug` and `Verbose` expire after 1 hour unless you give `--for`, `--until` or `--no-expiry`, so a forgotten setting can't fill the disk. The expiry belongs to the whole setting (the cluster-wide one, or one host's), so if that setting already holds other levels with no expiry, the default hour is refused and you're asked to choose `--for` or `--no-expiry`. Once a setting expires, the host goes back to the level in its own `agent.json`, and setting a new level replaces the expired one. Use `reset` to remove a setting early. After each change, the command prints the command that would undo it.

Examples:

```powershell
.\HyperVolume.Agent.exe logs level debug --for 2h
.\HyperVolume.Agent.exe logs level verbose --host hv01 --source HyperVolume.Agent.Leases
.\HyperVolume.Agent.exe logs level reset --all
.\HyperVolume.Agent.exe logs --since 13:00 --level wrn
.\HyperVolume.Agent.exe logs --log audit --since 1d
```

## Support

These commands are an easy way to gather everything needed to track down a problem, if one ever occurs. A snapshot collects the host's environment, settings (with secrets masked) and logs; a pack zips the newest snapshot from every host into a single file to send. Pool keys are never collected, and any key found in a file is replaced. All of them need elevation; `snapshot`, `pack` and `clean` are audited.

| Command | What it does |
|---|---|
| `support snapshot [options]` | Collects this host's environment, settings and logs into `<VhdRoot>\_support\<HOST>_<time>\` (or `C:\ProgramData\HyperVolume\support\` when the VHDX root can't be used). |
| `support list` | Lists the snapshots (complete or not) and packs, newest first. |
| `support pack [--out <file>] [--latest \| --since <time>] [--host <name>]...` | Packs every host's newest snapshot (or every snapshot since a time) into one zip to send. |
| `support clean --older-than <days> --confirm` | Deletes snapshots and packs older than that many days (0–3650), and leftovers of interrupted snapshots after an hour. |

### Snapshot options

| Option | Valid values |
|---|---|
| `--volume <name> [--pool <name>]` | Puts a volume first in the snapshot's summary, with its log lines. Add `--pool` when it isn't in the default pool. Can be repeated. |
| `--log-days <n>` | Only logs and events from the last n days (1–3650). By default every agent log and 7 days of events. |
| `--no-logs` | Leaves out the agent's logs. |
| `--no-eventlog` | Leaves out the Windows event logs. |
| `--timeout <s>` | How long each part of the snapshot may take, 1–3600 seconds, default 30. |
| `--all-vms` | Details of every VM on the host, not only the ones HyperVolume uses. |
| `--out <folder>` | Writes the snapshot here instead. The folder must exist, must not be under the VHDX root, and must be readable only by SYSTEM and Administrators. |

For `pack`, `--latest` takes the newest snapshot of each host (the default), `--since` takes every snapshot since a time (same forms as the `logs` filters), and `--host` (repeatable) only those hosts. Ctrl+C during a snapshot or pack removes what was written so far.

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
| `run` | Runs the agent in the console instead of as the service, for debugging. Needs elevation and takes no options. Stop the service first (`Stop-Service HyperVolumeAgent`): only one agent can run on a host, and a second one is refused. |
| `shell` | Opens the HyperVolume console (see [The HyperVolume console](#the-hypervolume-console)). `shell --elevate` asks for administrator first, as the Start menu shortcut does. |
| `help` | Shows a summary of every command. No elevation needed. |

For a command's options, run `HyperVolume.Agent.exe <command> --help`.
