namespace HyperVolume.Agent.Support;

/// <summary><c>README.txt</c>: what a snapshot is, what's in it, what was masked, what it discloses, how to send it.</summary>
public static class SupportReadme
{
    /// <param name="keysScrubbed">How many distinct pool keys the scrubber searched for.</param>
    /// <param name="keyWarnings">Why some or all keys couldn't be searched for (the README must not claim more than was done).</param>
    public static string Render(string host, DateTimeOffset createdUtc, string target, int keysScrubbed, IReadOnlyList<string> keyWarnings)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(keyWarnings);
        var scan = keysScrubbed == 0
            ? "- NO pool key could be loaded on this host (" + (keyWarnings.Count > 0 ? string.Join("; ", keyWarnings) : "there were none") + "),\n"
              + "  so the files were NOT scanned for keys. Keys are still never collected, and JSON is still masked; but check the\n"
              + "  logs before sending if a key may have been logged."
            : $"- Every file written (logs included) was scanned for the {keysScrubbed} pool key(s) found on this host (current and\n"
              + "  previous; as written, without dashes, any case, and base64) and any occurrence replaced by \"***pool-key***\".\n"
              + "  manifest.json says how many per file. Keys rotated out before the current previous key aren't known, so they\n"
              + "  can't be scrubbed." + (keyWarnings.Count > 0 ? " Not complete: " + string.Join("; ", keyWarnings) + "." : "");
        var access = target == SupportTargetKind.Out
            ? "The folder given with --out was checked to be SYSTEM and Administrators only, the snapshot folder inside it is\n"
              + "created that way, and the zip is readable by SYSTEM and Administrators only."
            : "The folder and the zip are readable by SYSTEM and Administrators only.";
        return $"""
            HyperVolume support snapshot of Hyper-V host {host}, taken {SupportText.Utc(createdUtc)} (written to: {target}).

            WHAT THIS IS
            One host's environment, HyperVolume settings and logs, so a problem can be reproduced. Take one on every
            Hyper-V host, then run 'HyperVolume.Agent.exe support pack' on any one of them and send the zip it writes.
            The snapshot changed nothing on the host: it only read.

            WHAT'S IN IT
              summary.txt     one page: OS, build, hardware, cluster, agent, root, pools, keys, VMs, and PROBLEMS found
              manifest.json   format, agent version, every collector's status, duration and error; every file written
              host\           OS, hotfixes, hardware, storage, network, time, .NET runtime
              hyperv\         Hyper-V host settings, VMs (HyperVolume's: see below), guest communication services
              cluster\        the failover cluster: nodes, Cluster Shared Volumes
              agent\          the service, the install, agent.json and cluster.lastgood.json (masked), their validation
              hypervolume\    the shared cluster.json (masked), every host's status file, the root marker, pools, key
                              METADATA (never a key), ACLs
              view\           this host's view of the VHDX root: tree.txt, volumes.txt/.json, attachments.json,
                              held-by-this-host.txt/.json, problems.txt (and volume-<name>.txt for --volume)
              eventlog\       recent events: HyperVolume, Hyper-V VMMS/Worker/StorageVSP, FailoverClustering, System
              logs.zip        the agent's log files

            WHAT WAS MASKED
            - Pool keys are never collected. keys.json holds only whether each pool has a key file, when it was created,
              whether a previous key is in its grace period, and the key files' permission verdicts.
            - Every JSON file copied has any property named like a secret (key, secret, password, token, credential,
              connection string, API key, SAS, authorization, passphrase, cookie, ...) replaced by "***masked***". Today
              none of them holds one.
            {scan}
            - VM Notes: only the hypervolume:pool= tokens are collected, never the rest of the Notes.
            - BIOS and disk serial numbers are not collected.

            WHAT YOU ARE SENDING (identifying, not secret: needed to reproduce)
            host, VM and pool names and IDs; file and folder paths; IP addresses of the host's adapters; the domain name;
            account names and SIDs (in ACLs, the service account); NTP servers; cluster and CSV names; every pool on this
            VHDX root (that is, every Kubernetes cluster using this storage); event log text. Per-VM detail is limited to
            VMs on the agent's allow-list, assigned to a pool or holding a disk under the root, unless --all-vms was used;
            other VMs are only counted. That limit applies to hyperv\vms.json, view\attachments.json and the Hyper-V
            VMMS and Worker events (matched by whole VM name or ID); the StorageVSP, FailoverClustering, System and
            HyperVolume events are not filtered and may name any VM or disk.

            HOW TO SEND IT
            Run 'HyperVolume.Agent.exe support pack' (elevated) on one host: it zips the newest snapshot of every host into
            %ProgramData%\HyperVolume\support\packs\. {access}

            """.Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
