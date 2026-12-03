# syntax=docker/dockerfile:1
# HyperVolume CSI driver image: one image, two modes (--mode node | resizer, passed by the manifests).
# Build from the repository root (the context must contain nuget.config, global.json and Directory.*.props):
#   ./build-csi.ps1                      # or:
#   docker buildx build --platform linux/amd64 -f src/HyperVolume.Csi/Dockerfile \
#     --build-arg VERSION=0.1.0 --build-arg REVISION=$(git rev-parse HEAD) -t hypervolume-csi:dev .
#
# Publish mode: self-contained, single-file, compressed (linux-musl-x64). The final stage is plain Alpine (for its
# xfsprogs/e2fsprogs/util-linux), which has no .NET runtime, so a framework-dependent build would need Microsoft's
# runtime image as the base instead. Not trimmed: ASP.NET Core gRPC and KubernetesClient aren't trim-safe.
# The build stage is the Alpine (musl) SDK: a glibc SDK can cross-publish linux-musl-x64 today, but Native AOT for
# musl (a planned follow-up) needs a musl build host (clang, build-base, zlib-dev), so the stage is already there.

# mcr.microsoft.com/dotnet/sdk:11.0-alpine, multi-arch index digest pinned 2026-12-03.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0-alpine@sha256:52556c0fb9d0f609ae9aeab9efeeba96f4acc2f7038f7696f2235ccbdbb8e290
# alpine:3.24 (3.24.4), multi-arch index digest pinned 2026-12-03. Bump deliberately (docs/requirements.md): a new
# xfsprogs/e2fsprogs can turn on mkfs features the minimum guest kernel can't mount (Devices/Formatter.cs MkfsOptions).
ARG BASE_IMAGE=alpine:3.24@sha256:f59abe656b692d901e184be3445e084786602108599d2a51d229c0f5a48c71bf

# The SDK runs on the build machine's platform and cross-publishes linux-musl-x64.
FROM --platform=$BUILDPLATFORM ${SDK_IMAGE} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
# Grpc.Tools ships glibc protoc/grpc_csharp_plugin binaries: gcompat runs them on musl, so the generated code comes
# from the same pinned tool versions as on Windows/glibc (rather than Alpine's own protobuf package).
RUN apk add --no-cache gcompat
WORKDIR /src

# Restore first (cached until a project or package version changes), with the repo's nuget.config.
COPY nuget.config global.json Directory.Build.props Directory.Packages.props ./
COPY src/HyperVolume.Csi/HyperVolume.Csi.csproj src/HyperVolume.Csi/
COPY src/HyperVolume.Protocol/HyperVolume.Protocol.csproj src/HyperVolume.Protocol/
COPY src/HyperVolume.Transport/HyperVolume.Transport.csproj src/HyperVolume.Transport/
RUN dotnet restore src/HyperVolume.Csi/HyperVolume.Csi.csproj -r linux-musl-x64 --configfile nuget.config

COPY src/HyperVolume.Csi/ src/HyperVolume.Csi/
COPY src/HyperVolume.Protocol/ src/HyperVolume.Protocol/
COPY src/HyperVolume.Transport/ src/HyperVolume.Transport/

ARG REVISION=unknown
# DebugType=embedded keeps line numbers in stack traces; IsTransformWebConfigDisabled: no IIS web.config.
RUN dotnet publish src/HyperVolume.Csi/HyperVolume.Csi.csproj -c Release -r linux-musl-x64 --self-contained --no-restore \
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
      org.opencontainers.image.base.name="docker.io/library/alpine:3.24"

# xfsprogs: mkfs.xfs. e2fsprogs (+ -extra for resize2fs): mkfs.ext4, resize2fs. util-linux's own packages (not
# BusyBox's applets): blkid, wipefs, findmnt, mount, umount, and util-linux-misc for blockdev. libgcc + libstdc++:
# the .NET musl runtime. ca-certificates + libssl3: the in-cluster Kubernetes API client (TLS). No icu:
# InvariantGlobalization. xfs_growfs lives in xfsprogs-extra, which depends on python3 (for xfs_scrub_all) and
# libdevmapper/libedit: only xfs_growfs (needs liburcu + musl, both already installed by xfsprogs) is taken from it,
# fetched (no dependencies) in the same RUN, from the same index as the installed xfsprogs, and extracted with the
# repository's signature checked; the build fails unless it is the same package version (pkgver-rN) as xfsprogs.
RUN apk add --no-cache \
        xfsprogs e2fsprogs e2fsprogs-extra blkid wipefs findmnt mount umount util-linux-misc \
        libgcc libstdc++ ca-certificates libssl3 \
    && mkdir /tmp/xfsprogs-extra \
    && apk fetch --no-cache --output /tmp/xfsprogs-extra xfsprogs-extra \
    && test -f "/tmp/xfsprogs-extra/$(apk info -e -v xfsprogs | sed 's/^xfsprogs-/xfsprogs-extra-/').apk" \
    && apk extract --destination /tmp/xfsprogs-extra /tmp/xfsprogs-extra/xfsprogs-extra-*.apk \
    && install -m 0755 /tmp/xfsprogs-extra/usr/sbin/xfs_growfs /usr/sbin/xfs_growfs \
    && rm -rf /tmp/xfsprogs-extra

# Build-time check: every tool the driver runs (KnownTools.All), resolved like the driver does (the first of
# /usr/sbin:/usr/bin:/sbin:/bin that exists), must be present and must not be a BusyBox applet (the driver needs
# util-linux's findmnt --json, blkid -p -o export, wipefs -J, blockdev --getsize64). Prints each tool's path + version.
RUN set -eu; \
    for tool in blkid wipefs mkfs.xfs mkfs.ext4 findmnt mount umount blockdev xfs_growfs resize2fs; do \
        path=; \
        for dir in /usr/sbin /usr/bin /sbin /bin; do \
            if [ -e "$dir/$tool" ] || [ -L "$dir/$tool" ]; then path="$dir/$tool"; break; fi; \
        done; \
        if [ -z "$path" ]; then echo "tool check: $tool not found" >&2; exit 1; fi; \
        real=$(readlink -f "$path"); \
        case "$real" in */busybox*) echo "tool check: $tool resolves to BusyBox ($path -> $real)" >&2; exit 1;; esac; \
        if [ ! -x "$real" ]; then echo "tool check: $tool ($real) isn't executable" >&2; exit 1; fi; \
        case "$tool" in \
            mkfs.xfs|xfs_growfs|mkfs.ext4) version=$("$path" -V 2>&1 | head -n 1);; \
            resize2fs) version=$("$path" 2>&1 | head -n 1 || true);; \
            *) version=$("$path" --version 2>&1 | head -n 1);; \
        esac; \
        echo "tool check: $tool -> $real: $version"; \
    done

COPY LICENSE /usr/share/doc/hypervolume-csi/LICENSE
COPY --from=build /out/HyperVolume.Csi /usr/local/bin/hypervolume-csi

# Non-root by default (the resizer runs like this); the node DaemonSet overrides to root + privileged.
USER 65532:65532
ENTRYPOINT ["/usr/local/bin/hypervolume-csi"]
