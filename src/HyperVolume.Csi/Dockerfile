# syntax=docker/dockerfile:1
# HyperVolume CSI driver image: one image, two modes (--mode node | resizer, passed by the manifests).
# Build from the repository root (the context must contain nuget.config, global.json and Directory.*.props):
#   ./build-csi.ps1                      # or:
#   docker buildx build --platform linux/amd64 -f src/HyperVolume.Csi/Dockerfile \
#     --build-arg VERSION=0.1.0 --build-arg REVISION=$(git rev-parse HEAD) -t hypervolume-csi:dev .
#
# Publish mode: Native AOT (linux-musl-x64): one statically compiled executable, no .NET runtime in the image, symbols
# stripped into HyperVolume.Csi.dbg. The final stage is plain Alpine (for its xfsprogs/e2fsprogs/util-linux). AOT on musl
# needs a musl build host (clang, build-base, zlib-dev), hence the Alpine SDK. The stripped symbols stay out of the
# image; export them with:
#   docker buildx build --platform linux/amd64 -f src/HyperVolume.Csi/Dockerfile --target symbols \
#     --output type=local,dest=artifacts/symbols .
# AOT stack traces carry method names but no file/line numbers without the .dbg file (symbolise with it, e.g. gdb/addr2line).

# mcr.microsoft.com/dotnet/sdk:11.0-alpine, multi-arch index digest pinned 2026-12-03.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0-alpine@sha256:52556c0fb9d0f609ae9aeab9efeeba96f4acc2f7038f7696f2235ccbdbb8e290
# alpine:3.24 (3.24.4), multi-arch index digest pinned 2026-12-03. Bump deliberately (docs/reference/requirements.md): a new
# xfsprogs/e2fsprogs can turn on mkfs features the minimum guest kernel can't mount (Devices/Formatter.cs MkfsOptions).
ARG BASE_IMAGE=alpine:3.24@sha256:f59abe656b692d901e184be3445e084786602108599d2a51d229c0f5a48c71bf

# The SDK runs on the build machine's platform and cross-publishes linux-musl-x64.
FROM --platform=$BUILDPLATFORM ${SDK_IMAGE} AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
# Grpc.Tools ships glibc protoc/grpc_csharp_plugin binaries: gcompat runs them on musl, so the generated code comes
# from the same pinned tool versions as on Windows/glibc (rather than Alpine's own protobuf package).
# clang + build-base (+ lld) + zlib-dev: the Native AOT toolchain on musl (ILCompiler emits an object file; clang links it).
RUN apk add --no-cache gcompat clang build-base lld zlib-dev
WORKDIR /src

# Restore first (cached until a project or package version changes), with the repo's nuget.config. PublishAot (set in
# the csproj) makes the restore fetch the ILCompiler packages for the runtime identifier.
COPY nuget.config global.json Directory.Build.props Directory.Packages.props ./
COPY src/HyperVolume.Csi/HyperVolume.Csi.csproj src/HyperVolume.Csi/
COPY src/HyperVolume.Protocol/HyperVolume.Protocol.csproj src/HyperVolume.Protocol/
COPY src/HyperVolume.Transport/HyperVolume.Transport.csproj src/HyperVolume.Transport/
RUN dotnet restore src/HyperVolume.Csi/HyperVolume.Csi.csproj -r linux-musl-x64 --configfile nuget.config

COPY src/HyperVolume.Csi/ src/HyperVolume.Csi/
COPY src/HyperVolume.Protocol/ src/HyperVolume.Protocol/
COPY src/HyperVolume.Transport/ src/HyperVolume.Transport/

ARG REVISION=unknown
# Native AOT, symbols stripped to HyperVolume.Csi.dbg (StripSymbols; the symbols stage). Trim/AOT warnings are errors
# (TreatWarningsAsErrors), so a dependency that isn't AOT-safe fails the build here. IsTransformWebConfigDisabled: no
# IIS web.config.
RUN dotnet publish src/HyperVolume.Csi/HyperVolume.Csi.csproj -c Release -r linux-musl-x64 --no-restore \
        -p:PublishAot=true -p:StripSymbols=true \
        -p:IsTransformWebConfigDisabled=true -p:SourceRevisionId=${REVISION} -o /out \
    # The Web SDK writes static-web-assets manifests even with no wwwroot; the driver serves none.
    && rm -f /out/*.staticwebassets*.json \
    && ls -la /out \
    && test -x /out/HyperVolume.Csi && test -f /out/HyperVolume.Csi.dbg \
    && scanelf --needed --nobanner /out/HyperVolume.Csi

# The stripped symbols, not part of the image: docker buildx build --target symbols --output type=local,dest=<dir>.
FROM scratch AS symbols
COPY --from=build /out/HyperVolume.Csi.dbg /hypervolume-csi.dbg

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
# BusyBox's applets): blkid, wipefs, findmnt, mount, umount, and util-linux-misc for blockdev. The Native AOT
# binary links only musl (scanelf in the build stage) and loads libssl3 (+ libcrypto3) at run time for the in-cluster
# Kubernetes API client's TLS: no libgcc/libstdc++ (no .NET runtime), no ca-certificates (the API server is trusted only
# through the service account CA), no icu (InvariantGlobalization).
# xfs_growfs lives in xfsprogs-extra, which depends on python3 (for xfs_scrub_all) and
# libdevmapper/libedit: only xfs_growfs (needs liburcu + musl, both already installed by xfsprogs) is taken from it,
# fetched (no dependencies) in the same RUN, from the same index as the installed xfsprogs, and extracted with the
# repository's signature checked; the build fails unless it is the same package version (pkgver-rN) as xfsprogs.
RUN apk add --no-cache \
        xfsprogs e2fsprogs e2fsprogs-extra blkid wipefs findmnt mount umount util-linux-misc \
        libssl3 \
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
