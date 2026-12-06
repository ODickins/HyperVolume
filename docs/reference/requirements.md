# Development requirements

What you need to build, test and deploy HyperVolume, with install commands for Windows (PowerShell, `winget`) and Linux. Versions are the ones the project is built and tested with. Newer patch versions are fine unless noted.

Everything we write is C#. Go, Helm and the other CLIs below are **tools only**: they're used to run community test suites and to package or deploy. No Go code lives in this repository.

## Summary
| Tool | Version | Needed for | Windows | Linux |
|---|---|---|---|---|
| .NET SDK | **11.0.100** (pinned in `global.json`, `rollForward: latestFeature`) | building everything | required | required |
| PowerShell | 7.x | `build.ps1` | built in (`pwsh` recommended) | required for `build.ps1` |
| Git | any recent | source control | required | required |
| GitHub CLI (`gh`) | any recent | PRs and releases | optional | optional |
| WiX Toolset SDK | 7.0.1 (`global.json` `msbuild-sdks`) | the agent MSI | restored automatically by the build; no install. WiX v7's Open Source Maintenance Fee EULA (https://docs.firegiant.com/wix/osmf/) is accepted in `installer/HyperVolume.Installer/HyperVolume.Installer.wixproj` (`<AcceptEula>wix7</AcceptEula>`; without it the build stops with `WIX7015`). The fee applies to whoever *builds* with WiX as part of revenue-generating activity with ≥ US$10,000 annual revenue, not to those who install the MSI: build releases in the project's CI. CI builds the MSI and uploads it as an artifact | n/a (MSI builds on Windows only) |
| Docker (with buildx) | 29.x engine, buildx 0.39 | root-only device tests (`tools/run-root-tests.sh`, Stage 5 onwards), CSI container image (`build-csi.ps1`, Stage 9 onwards), the external-resizer startup check (`test/resizer/run-resizer-startup.sh`, Stage 10; pulls the pinned csi-resizer image) | Docker Desktop, Linux containers mode (WSL 2) | Docker Engine |
| Helm | **v4.3.2** | Helm chart (Stage 11 onwards: install, and `test/chart/check-chart.sh`; CI's `chart` job downloads it sha256-pinned) | required to deploy | required to deploy |
| kubectl | match your cluster's minor version | deploying and testing on a cluster | required to deploy | required to deploy |
| kubeconform | v0.8.0 | validating `deploy/kubernetes` (CI `manifests` job, Stage 9) and the rendered chart (Stage 11, `test/chart/check-chart.sh`; Prometheus Operator CRD schemas from the datreeio/CRDs-catalog, pinned by commit) | optional | optional |
| Go | 1.27.x | only to build `csi-sanity` and the Kubernetes `e2e.test` runner | optional | needed to run sanity locally |
| csi-sanity | **v5.6.0** (`kubernetes-csi/csi-test`, no published binaries: built with `go install`) | CSI conformance tests (Stage 8: `test/sanity/run-sanity-in-container.sh`, or `run-sanity.sh` as root) | not runnable on Windows (use WSL 2 or CI) | optional locally; runs in CI (built there with `actions/setup-go`) |
| grpcurl | v1.9.4 | poking the CSI socket by hand while debugging | optional | optional |
| cosign | **v3.1.5** (what the release workflow signs with) | verifying release signatures and attestations (`docs/reference/releasing.md`); CI installs it with `sigstore/cosign-installer` | optional | optional |
| oras | v1.3.6 | pushing the image's OCI layout with its digest preserved (`release-build.yml` pre-flight, `release.yml`; sha256-pinned there). Only to repeat the pre-flight locally | optional | optional |
| actionlint (+ shellcheck) | v1.7.12 (shellcheck v0.11.0 locally; CI uses the runner's) | linting `.github/workflows/*.yml` (CI's `actionlint` job, sha256-pinned) | optional | optional |

## Windows (PowerShell)
Run in an elevated PowerShell where noted. `winget` package IDs are given where they exist. If an ID isn't found on your machine, use the fallback link.

```powershell
# Required to build
winget install --id Microsoft.DotNet.SDK.11 -e        # .NET 11 SDK
# Fallback if the winget ID isn't available:
#   Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile dotnet-install.ps1
#   ./dotnet-install.ps1 -Channel 11.0
winget install --id Microsoft.PowerShell -e           # PowerShell 7 (pwsh)
winget install --id Git.Git -e
winget install --id GitHub.cli -e                      # optional

# Container image (Stage 9 onwards)
winget install --id Docker.DockerDesktop -e
#   Then: enable WSL 2 and use Linux containers (Docker Desktop settings).

# Deploying to a cluster (Stage 9 / 11 onwards)
winget install --id Helm.Helm -e                       # v4.x
winget install --id Kubernetes.kubectl -e

# Optional tools
winget install --id GoLang.Go -e                       # only to build csi-sanity / e2e.test
#   kubeconform: download kubeconform-windows-amd64.zip from
#     https://github.com/yannh/kubeconform/releases/tag/v0.8.0 and put kubeconform.exe on PATH
#   grpcurl: download grpcurl_1.9.4_windows_x86_64.zip from
#     https://github.com/fullstorydev/grpcurl/releases/tag/v1.9.4 and put grpcurl.exe on PATH
```

Check:
```powershell
dotnet --list-sdks        # must include 11.0.100 or a later 11.0.1xx
pwsh --version
docker version
helm version --short
kubectl version --client
```

`csi-sanity` needs Linux (loop devices, mounts, root), so run it in WSL 2 or leave it to CI.

## Linux (bash, no root needed except Docker)
This is how the development machine was set up. Everything goes under `~/.local`.

```bash
# .NET 11 SDK
curl -sSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
bash dotnet-install.sh --channel 11.0 --install-dir ~/.dotnet
export DOTNET_ROOT=~/.dotnet PATH=~/.dotnet:$PATH

# Go 1.27.4 (checksum from https://go.dev/dl/)
curl -sSLO https://go.dev/dl/go1.27.4.linux-amd64.tar.gz
tar -C ~/.local -xzf go1.27.4.linux-amd64.tar.gz       # -> ~/.local/go
export PATH=~/.local/go/bin:~/.local/bin:$PATH

# Helm v4.3.2
curl -sSLO https://get.helm.sh/helm-v4.3.2-linux-amd64.tar.gz
tar -xzf helm-v4.3.2-linux-amd64.tar.gz linux-amd64/helm && mv linux-amd64/helm ~/.local/bin/

# kubeconform v0.8.0
curl -sSLO https://github.com/yannh/kubeconform/releases/download/v0.8.0/kubeconform-linux-amd64.tar.gz
tar -xzf kubeconform-linux-amd64.tar.gz kubeconform && mv kubeconform ~/.local/bin/

# grpcurl v1.9.4
curl -sSLO https://github.com/fullstorydev/grpcurl/releases/download/v1.9.4/grpcurl_1.9.4_linux_x86_64.tar.gz
tar -xzf grpcurl_1.9.4_linux_x86_64.tar.gz grpcurl && mv grpcurl ~/.local/bin/

# csi-sanity v5.6.0 (built with Go into ~/.local/bin)
GOPATH=~/.local/gopath GOBIN=~/.local/bin go install github.com/kubernetes-csi/csi-test/v5/cmd/csi-sanity@v5.6.0

# Release tooling (optional: verifying releases, linting workflows). Checksums from each release's checksums file.
gh release download v3.1.5 -R sigstore/cosign -p cosign-linux-amd64 -p cosign_checksums.txt
grep ' cosign-linux-amd64$' cosign_checksums.txt | sha256sum -c - && install -m755 cosign-linux-amd64 ~/.local/bin/cosign
curl -sSLO https://github.com/rhysd/actionlint/releases/download/v1.7.12/actionlint_1.7.12_linux_amd64.tar.gz
echo "8aca8db96f1b94770f1b0d72b6dddcb1ebb8123cb3712530b08cc387b349a3d8  actionlint_1.7.12_linux_amd64.tar.gz" | sha256sum -c -
tar -xzf actionlint_1.7.12_linux_amd64.tar.gz actionlint && mv actionlint ~/.local/bin/
#   shellcheck (actionlint runs it on run: scripts): v0.11.0 publishes no checksums; the tarball used here was
#   shellcheck-v0.11.0.linux.x86_64.tar.xz, sha256 8c3be12b05d5c177a04c29e3c78ce89ac86f1595681cab149b65b97c4e227198.
actionlint                                             # from the repo root: every workflow

# PowerShell 7 for build.ps1 (snap or packages.microsoft.com)
sudo snap install powershell --classic

# kubectl: https://kubernetes.io/docs/tasks/tools/install-kubectl-linux/
```

Verify every download against the checksum the project publishes (Go: go.dev/dl JSON; Helm: `.sha256sum`; grpcurl: `checksums.txt`; kubeconform: `CHECKSUMS`).

### Device-layer test tools (Linux)
```bash
# Root-only device tests (loop devices, mkfs, mount): no root or sudo on the machine, only Docker (user in the
# docker group) and the loop kernel module. Pulls mcr.microsoft.com/dotnet/sdk:11.0-alpine (pinned by digest, the
# driver image's build stage) and installs Alpine's xfsprogs, e2fsprogs and util-linux inside a --privileged container,
# which is removed afterwards: the driver image's musl libc and tool versions (the pinned xfs options need xfsprogs
# >= 6.13, so a distro's older xfsprogs won't do). test/sanity/run-sanity-in-container.sh uses the same container.
tools/run-root-tests.sh

# Real sysfs capture (run by the owner inside a Linux VM on Hyper-V with a few SCSI data disks attached; read-only,
# no root; needs bash, coreutils, tar, gzip and lsblk, present on any distribution):
bash capture-sysfs.sh            # writes ./hypervolume-sysfs-capture.tar.gz
# then copy it to tests/HyperVolume.Csi.Tests/Fixtures/sysfs-captured/ in the repo.
```

## Kubernetes and pinned images (Stage 9, checked 2026-12-03)
- **Kubernetes ≥ 1.35** (the oldest minor still supported upstream on 2026-12-03, end of life 2027-02-28; 1.36 and
  1.37 are the others, 1.37 the latest). CI validates the manifests against 1.35.0 and 1.37.0. Raise the minimum when
  1.35 reaches end of life, together with the sidecars.
- **Sidecars** (`registry.k8s.io/sig-storage`, pinned by tag and multi-arch index digest; digests from
  `docker buildx imagetools inspect`, flags checked against each image's `--help`):

| Image | Version | Index digest | Notes |
|---|---|---|---|
| `csi-provisioner` | v6.4.1 | `sha256:9e76a2c599ffd7a66f08feeb62ddec61e3545eaa442f8f8f6a495569c0b06829` | needs Kubernetes ≥ 1.34 (storage/v1 VolumeAttributesClass); has `--snapshot-orphan-sweep-interval` (set to 0) |
| `csi-node-driver-registrar` | v2.18.1 | `sha256:f847fb218cdf1d0f0fa79772ca6f46e11d25635eb49c06efb5dccd00b5245ef5` | |
| `livenessprobe` | v2.20.1 | `sha256:d06ac4f9242654f278d9c8a4e343b0516542bfc614218d469959c6428765e97f` | `--http-endpoint` (`--health-port` is deprecated) |
| `csi-resizer` | v2.3.1 | `sha256:d5b040c2f6ffb25127169feeb845aaf1fa3279e510d71fbebe386b5becc625cc` | Stage 10 (`deploy/kubernetes/deployment-resizer.yaml`; flags checked against `--help`: `--csi-address`, `--leader-election`, `--timeout`, `--handle-volume-inuse-error`, `--http-endpoint`) |

- **OCFS2 driver image base (plan 07):** `debian:trixie-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0`
  (pinned 2026-12-06; glibc 2.41, ocfs2-tools 1.8.8-3), the same base for the build stage (no Debian .NET 11 SDK image:
  the SDK comes from dotnet-install at global.json's version, the script pinned to dotnet/install-scripts commit
  `ee83f9c42135205be4e0503bd472b6f99c9b7d51` and SHA-256 `082f7685…eb2e`; an AOT binary needs a glibc no newer than the
  runtime's). linux/amd64 only (both stages run as linux/amd64).
  Packages: `ocfs2-tools` `util-linux` `mount` `libssl3t64` `zlib1g` `libstdc++6` `libgcc-s1`. Build-time checks:
  ocfs2-tools ≥ 1.8.7, `mkfs.ocfs2 -U`, the pinned mkfs arguments accepted, every tool resolves, no missing library.
  The runtime packages are installed from snapshot.debian.org at `DEBIAN_SNAPSHOT=20261123T000000Z`, the timestamp the
  base image itself was built from (its `debian.sources` names it), so a rebuild gets the same packages; ocfs2-tools
  is pinned to `OCFS2_TOOLS_VERSION=1.8.8-3` in that snapshot (the build check refuses anything else). Bump
  `BASE_IMAGE`, `DEBIAN_SNAPSHOT` (read it from the new image's `/etc/apt/sources.list.d/debian.sources`) and, if it
  changed there, `OCFS2_TOOLS_VERSION` together.
  `tools/run-root-tests-ocfs2.sh` runs on the same `BASE_IMAGE` (read from the Dockerfile) with the SDK from the same
  pinned dotnet-install and installs `ocfs2-tools=<OCFS2_TOOLS_VERSION>`, so its tool tests cover the image's version;
  `HYPERVOLUME_OCFS2_SDK_IMAGE` overrides it (e.g. `mcr.microsoft.com/dotnet/sdk:11.0`, Ubuntu 26.04, ocfs2-tools 1.8.9).
- **Driver image base:** `alpine:3.24@sha256:f59abe656b692d901e184be3445e084786602108599d2a51d229c0f5a48c71bf`
  (3.24.4, multi-arch index digest, pinned 2026-12-03; musl 1.2.6, xfsprogs 7.0.1, e2fsprogs 1.47.4, util-linux 2.42.3).
  Build stage `mcr.microsoft.com/dotnet/sdk:11.0-alpine@sha256:52556c0fb9d0f609ae9aeab9efeeba96f4acc2f7038f7696f2235ccbdbb8e290`
  (index digest; publishes **Native AOT** `linux-musl-x64` with `clang` `build-base` `lld` `zlib-dev` installed for the
  AOT link, symbols stripped into a separate `.dbg` (the Dockerfile's `symbols` target); `gcompat` runs Grpc.Tools'
  glibc protoc). Packages: `xfsprogs` `e2fsprogs` `e2fsprogs-extra` (resize2fs) `blkid` `wipefs` `findmnt` `mount`
  `umount` `util-linux-misc` (blockdev) `libssl3` (loaded at run time for the Kubernetes API's TLS; the binary links only
  musl), plus `xfs_growfs` alone from `xfsprogs-extra` (the package drags in python3). No .NET runtime, no
  libgcc/libstdc++, no ca-certificates (the API server is trusted through the service account CA only), no python, no
  ICU. ~15.3 MB compressed / ~35 MB rootfs, driver binary ~18 MB (`.dbg` ~37 MB). The
  self-contained single-file JIT build was ~58.6 MB / ~74 MB with a 56.6 MB binary;
  Debian was ~112 MB / ~222 MB. A Dockerfile RUN step fails the build if any driver tool, resolved in the driver's
  order `/usr/sbin:/usr/bin:/sbin:/bin`, is missing or a BusyBox applet. **Bumping the base** (deliberately, for
  security updates) can bring a newer xfsprogs/e2fsprogs whose mkfs turns on new features by default: compare
  `xfs_db -r -c version` and `dumpe2fs -h` "Filesystem features" of filesystems made with `MkfsOptions` before and
  after (identical required; pin any new default-on feature off in `Devices/Formatter.cs`), and bump the SDK image in
  the Dockerfile, `tools/run-root-tests.sh` and `test/sanity/run-sanity-in-container.sh` together.

## Runtime requirements (not development tools)
- **Hyper-V hosts (agent):** Windows Server with the Hyper-V role; the VHDX root on a Cluster Shared Volume (or a local folder on a standalone host); host clocks in sync (domain time or NTP). The MSI installs the service and registers the Hyper-V socket service GUID.
- **Kubernetes node VMs (CSI):** Linux VMs on those hosts, with at least one SCSI controller and checkpoints disabled (`Set-VM -CheckpointType Disabled`). Supported distributions: kubeadm and k3s. Kubernetes ≥ 1.35 (above); guest kernel ≥ 5.10. The CSI image carries its own `xfsprogs` (7.0.1; the options need ≥ 6.13), `e2fsprogs` (1.47.4) and `util-linux` (2.42.3). The pinned mkfs options need guest kernel ≥ 5.10 (xfs `bigtime`/`inobtcount`); every newer default-on feature is pinned off (xfs `rmapbt`, `nrext64` 5.19, `exchange` 6.10, `parent` 6.12, `metadir` 6.13; ext4 `orphan_file` 5.15, `metadata_csum_seed`), and the on-disk features were compared identical to bookworm's xfsprogs 6.1 / e2fsprogs 1.47.0 output (2026-12-03). Not yet mounted on a real 5.10 kernel: the feature flags are all ones 5.10 supports.
