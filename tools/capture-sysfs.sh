#!/usr/bin/env bash
# Captures the sysfs subtrees the HyperVolume CSI device locator reads, from a Linux guest on Hyper-V, into a tarball
# that becomes the test fixture tests/HyperVolume.Csi.Tests/Fixtures/sysfs-captured/.
#
# Read-only: it only reads /sys and runs lsblk. No root needed. Nothing identifying beyond VMBus/device GUIDs is kept:
# no hostname, no user names (tar entries are owned by 0:0), no disk serials, labels, UUIDs or mount points.
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: bash capture-sysfs.sh [OUTPUT.tar.gz]

Run inside a Linux VM on Hyper-V that has a few data disks attached to its SCSI controller(s)
(e.g. LUNs 1-3 on controller 0, and one disk on a second SCSI controller if the VM has one).
No root needed; nothing is changed.

Writes OUTPUT.tar.gz (default: ./hypervolume-sysfs-capture.tar.gz) containing:
  sys/...        copies of /sys/bus/vmbus/devices/*/{class_id,device_id,hostN}, /sys/class/scsi_host/host*,
                 /sys/class/scsi_device/*/device/{vendor,model,block/*/{dev,size}}, /sys/block/sd*/{dev,size},
                 with every symlink on the way kept as the same relative symlink
  lsblk.json     lsblk -J -b -S -o NAME,MAJ:MIN,SIZE,HCTL (SCSI disks only)
  meta.txt       kernel release, capture time (UTC), script version
Write-only sysfs attributes (scan, delete) are captured as empty files.

Before sending it, you can review the contents with:  tar -tzvf OUTPUT.tar.gz
EOF
}

case "${1:-}" in
    -h|--help) usage; exit 0 ;;
esac
if [[ $# -gt 1 ]]; then
    usage >&2
    exit 2
fi

output="${1:-./hypervolume-sysfs-capture.tar.gz}"

if [[ ! -d /sys/bus/vmbus/devices ]]; then
    echo "capture-sysfs: /sys/bus/vmbus/devices doesn't exist: this isn't a Linux guest on Hyper-V." >&2
    exit 1
fi
for tool in lsblk tar gzip readlink; do
    command -v "$tool" >/dev/null || { echo "capture-sysfs: '$tool' is needed." >&2; exit 1; }
done

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
out="$work/capture"
mkdir -p "$out"

# Records a symlink at its physical location, as a relative link (sysfs links already are).
record_link() {
    local link="$1" target
    target="$(readlink -- "$link")"
    if [[ "$target" == /* ]]; then
        target="$(realpath -s --relative-to="$(dirname -- "$link")" -- "$target")"
    fi
    mkdir -p -- "$out$(dirname -- "$link")"
    ln -sfn -- "$target" "$out$link"
}

# Copies one path under /sys: every symlink met on the way is recorded and followed, every directory created, and a
# final regular file copied (an unreadable one, e.g. write-only scan/delete, becomes an empty file).
capture() {
    local path="$1" cur="" comp candidate
    local -a parts
    IFS='/' read -r -a parts <<< "${path#/}"
    for comp in "${parts[@]}"; do
        [[ -z "$comp" ]] && continue
        candidate="$cur/$comp"
        if [[ -L "$candidate" ]]; then
            record_link "$candidate"
            cur="$(readlink -f -- "$candidate")"
        elif [[ -e "$candidate" ]]; then
            cur="$candidate"
        else
            return 0
        fi
    done

    if [[ -d "$cur" ]]; then
        mkdir -p -- "$out$cur"
    elif [[ -f "$cur" ]]; then
        mkdir -p -- "$out$(dirname -- "$cur")"
        if [[ -r "$cur" ]]; then
            cat -- "$cur" > "$out$cur" 2>/dev/null || : > "$out$cur"
        else
            : > "$out$cur"
        fi
    fi
}

shopt -s nullglob

for dev in /sys/bus/vmbus/devices/*; do
    capture "$dev/class_id"
    capture "$dev/device_id"
    for host in "$dev"/host*; do
        capture "$host"
        name="$(basename -- "$host")"
        capture "$host/scsi_host/$name/scan"
        capture "$host/scsi_host/$name/proc_name"
    done
done

for host in /sys/class/scsi_host/host*; do
    capture "$host/scan"
    capture "$host/proc_name"
done

for sdev in /sys/class/scsi_device/*; do
    capture "$sdev/device/vendor"
    capture "$sdev/device/model"
    capture "$sdev/device/delete"
    for block in "$sdev"/device/block/*; do
        capture "$block/dev"
        capture "$block/size"
    done
done

for block in /sys/block/sd*; do
    capture "$block/dev"
    capture "$block/size"
done

# SCSI disks only (-S): no partitions, LVM or device-mapper names, which can carry host names.
if ! lsblk -J -b -S -o NAME,MAJ:MIN,SIZE,HCTL > "$out/lsblk.json"; then
    echo "capture-sysfs: WARNING: lsblk failed; the capture has no lsblk.json oracle." >&2
    rm -f -- "$out/lsblk.json"
fi

{
    echo "kernel=$(uname -r)"
    echo "captured=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "script=capture-sysfs.sh v1"
} > "$out/meta.txt"

tar -C "$out" --owner=0 --group=0 --numeric-owner -czf "$output" .

echo "Wrote $output"
echo "VMBus SCSI controllers and disks found:"
for dev in /sys/bus/vmbus/devices/*; do
    if [[ "$(tr -d '{}' < "$dev/class_id" 2>/dev/null | tr 'A-F' 'a-f')" == "ba6163d9-04a1-4d29-b605-72e2ffb1dc7f" ]]; then
        echo "  controller $(basename -- "$dev"): $(cd "$dev" && echo host*)"
    fi
done
lsblk -S -o NAME,MAJ:MIN,SIZE,HCTL || true
echo "Review with: tar -tzvf $output"
