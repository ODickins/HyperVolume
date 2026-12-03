# syntax=docker/dockerfile:1
# HyperVolume CSI driver image: one image, two modes (--mode node | resizer, passed by the manifests).
# Build from the repository root (the context must contain nuget.config, global.json and Directory.*.props):
#   ./build-csi.ps1                      # or:
#   docker buildx build --platform linux/amd64 -f src/HyperVolume.Csi/Dockerfile \
#     --build-arg VERSION=0.1.0 --build-arg REVISION=$(git rev-parse HEAD) -t hypervolume-csi:dev .
#
# Publish mode: self-contained, single-file, compressed (linux-x64). The final stage is plain Debian (for its
# xfsprogs/e2fsprogs/util-linux), which has no .NET runtime, so a framework-dependent build would need Microsoft's
# runtime image as the base instead. Not trimmed: ASP.NET Core gRPC and KubernetesClient aren't trim-safe.

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0
# debian:bookworm-slim, linux/amd64 index digest pinned 2026-12-03. Bump deliberately (docs/requirements.md).
ARG BASE_IMAGE=debian:bookworm-slim@sha256:e67eeead736ff7bbe258ef088bff683635c561b1fcfefad0806c1df4ab49ce0e

# The SDK runs on the build machine's platform and cross-publishes linux-x64.
FROM --platform=$BUILDPLATFORM ${SDK_IMAGE} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
WORKDIR /src

# Restore first (cached until a project or package version changes), with the repo's nuget.config.
COPY nuget.config global.json Directory.Build.props Directory.Packages.props ./
COPY src/HyperVolume.Csi/HyperVolume.Csi.csproj src/HyperVolume.Csi/
COPY src/HyperVolume.Protocol/HyperVolume.Protocol.csproj src/HyperVolume.Protocol/
COPY src/HyperVolume.Transport/HyperVolume.Transport.csproj src/HyperVolume.Transport/
RUN dotnet restore src/HyperVolume.Csi/HyperVolume.Csi.csproj -r linux-x64 --configfile nuget.config

COPY src/HyperVolume.Csi/ src/HyperVolume.Csi/
COPY src/HyperVolume.Protocol/ src/HyperVolume.Protocol/
COPY src/HyperVolume.Transport/ src/HyperVolume.Transport/

ARG REVISION=unknown
# DebugType=embedded keeps line numbers in stack traces; IsTransformWebConfigDisabled: no IIS web.config.
RUN dotnet publish src/HyperVolume.Csi/HyperVolume.Csi.csproj -c Release -r linux-x64 --self-contained --no-restore \
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded \
        -p:IsTransformWebConfigDisabled=true -p:SourceRevisionId=${REVISION} -o /out \
    # The Web SDK writes static-web-assets manifests even with no wwwroot; the driver serves none.
    && rm -f /out/*.staticwebassets*.json \
    && ls -la /out

FROM ${BASE_IMAGE}
ARG VERSION=0.0.0-dev
ARG REVISION=unknown
LABEL org.opencontainers.image.title="hypervolume-csi" \
      org.opencontainers.image.description="HyperVolume CSI driver for Hyper-V (node and resizer modes)" \
      org.opencontainers.image.source="https://github.com/ODickins/HyperVolume" \
      org.opencontainers.image.url="https://github.com/ODickins/HyperVolume" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.base.name="docker.io/library/debian:bookworm-slim"

# xfsprogs/e2fsprogs: mkfs, xfs_growfs, resize2fs. util-linux: blkid, wipefs, findmnt, mount, umount, blockdev.
# ca-certificates + libssl3: the in-cluster Kubernetes API client (TLS). No libicu: InvariantGlobalization.
RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        xfsprogs e2fsprogs util-linux mount ca-certificates libssl3 \
    && rm -rf /var/lib/apt/lists/* /var/cache/apt/archives/* /var/log/apt /var/log/dpkg.log

COPY LICENSE /usr/share/doc/hypervolume-csi/LICENSE
COPY --from=build /out/HyperVolume.Csi /usr/local/bin/hypervolume-csi

# Non-root by default (the resizer runs like this); the node DaemonSet overrides to root + privileged.
USER 65532:65532
ENTRYPOINT ["/usr/local/bin/hypervolume-csi"]
