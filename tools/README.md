# tools

- `capture-sysfs.sh` (bash, read-only, no root): run inside a Linux VM on Hyper-V with a few SCSI data disks attached: `bash capture-sysfs.sh` writes `./hypervolume-sysfs-capture.tar.gz`; put it in `tests/HyperVolume.Csi.Tests/Fixtures/sysfs-captured/` to enable the captured-sysfs locator test. `bash capture-sysfs.sh --help` lists what it collects.
- `run-root-tests.sh` (bash, Linux, needs Docker): runs the `RequiresRoot` test category (loop devices, mkfs, mount) inside a privileged `mcr.microsoft.com/dotnet/sdk:11.0` container: `tools/run-root-tests.sh`.
