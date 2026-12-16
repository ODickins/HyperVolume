[← Back to README](../README.md)

# Upgrading and uninstalling

How HyperVolume is versioned, how to move to a new version, and how to remove it.

<br>

## Lifecycle

HyperVolume versions are numbered `MAJOR.MINOR.PATCH` (for example `1.4.2`), and the agent MSI and the Helm chart always share the same number.

- **Patch:** every few months, the .NET version and NuGet packages are updated, the full test suite is run, and a new version is released. These keep HyperVolume secure and shouldn't change how it behaves, since the tests are there to catch any regression. The [changelog](../CHANGELOG.md) lists which dependencies were upgraded, and to which versions.
- **Minor:** new features that don't break anything existing. Each one is listed in the [changelog](../CHANGELOG.md).
- **Major:** breaking changes. The [changelog](../CHANGELOG.md) says what breaks in that version and how to deal with it, or whether it only needs a configuration change.

Upgrading is up to you. Check the [changelog](../CHANGELOG.md) for every version between yours and the new one before you start.

## Upgrading

> [!IMPORTANT]
> Release candidates (any version with `-rc` in it, such as `0.1.0-rc.1`) can't be upgraded in place. Do a clean install instead: remove the Helm chart, uninstall the agent from every Hyper-V host (see [Uninstalling](#uninstalling)), then install the new version from scratch.

Always upgrade the agents first, then the Helm chart.

1. On every Hyper-V host, run the new MSI. It upgrades the agent in place, keeps its settings and restarts the service. Do one host at a time, and check the service is running before moving on:

   ```powershell
   msiexec /i HyperVolume.Agent-<version>.msi /qn
   Get-Service HyperVolumeAgent
   ```

   An upgrade (or a repair) adds the Microsoft Defender exclusion for the VHDX folder again, even if you opted out at install, unless you pass `DEFENDEREXCLUSION=0` again. Removing the old version during an upgrade never removes the exclusion.

2. Once every host is on the new version, upgrade the chart to the same version:

   ```powershell
   helm upgrade hypervolume-csi oci://ghcr.io/odickins/charts/hypervolume-csi --version <version> --namespace hypervolume-system --reset-then-reuse-values
   ```

   `--reset-then-reuse-values` keeps the values you set before and picks up the new chart's defaults for everything else. `hypervolume-csi` is the release name from the installation guide; if you used another, `helm list -n hypervolume-system` shows it.

   The driver pods are replaced one node at a time. Check they're all running again:

   ```powershell
   kubectl get pods -n hypervolume-system
   ```

## Uninstalling

1. Uninstall the CSI driver from the cluster with Helm:

   ```powershell
   helm uninstall hypervolume-csi --namespace hypervolume-system
   ```

2. On every Hyper-V host, uninstall **HyperVolume Agent** from Control Panel, under **Programs and Features**.

Uninstalling a version that has the `defender` command also removes the Microsoft Defender exclusion HyperVolume added for the VHDX folder (never one you added yourself).

Uninstalling never deletes your data. The VHDX folder, with its volumes, pool keys and shared configuration, stays on the storage, along with each host's `agent.json` and logs. The `hypervolume-system` namespace, its Secret and the CSIDriver object (`csi.hypervolume.io`) stay in the cluster too. Delete them yourself if you no longer need them, but the CSIDriver only once no HyperVolume PersistentVolume remains.
