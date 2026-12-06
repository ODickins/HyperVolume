# syntax=docker/dockerfile:1
# HyperVolume OCFS2 driver image (ocfs2.hypervolume.io, plan 07): one image, three modes (--mode node | resizer | leave).
# Separate from the existing driver's image (src/HyperVolume.Csi/Dockerfile, Alpine/musl), which is unchanged: OCFS2
# needs ocfs2-tools, which Alpine stable doesn't ship, so this image is Debian trixie-slim (glibc).
# Build from the repository root (the context must contain nuget.config, global.json and Directory.*.props):
#   ./build-csi.ps1 -Ocfs2                 # or:
#   docker buildx build --platform linux/amd64 -f src/HyperVolume.Csi.Ocfs2/Dockerfile \
#     --build-arg VERSION=0.1.0 --build-arg REVISION=$(git rev-parse HEAD) -t hypervolume-ocfs2:dev .
#
# Publish mode: Native AOT (linux-x64, glibc). There is no Debian .NET 11 SDK image, and an AOT binary needs a glibc no
# newer than the runtime's, so the build stage is the same Debian trixie-slim with the SDK installed by dotnet-install
# at the version global.json pins (the script pinned by commit and SHA-256). linux/amd64 only: the build stage runs as
# linux/amd64 too (emulated on another build machine), because an AOT link for x64 needs an x64 toolchain and glibc.
# Symbols are stripped into HyperVolume.Csi.Ocfs2.dbg (the symbols target):
#   docker buildx build --platform linux/amd64 -f src/HyperVolume.Csi.Ocfs2/Dockerfile --target symbols \
#     --output type=local,dest=artifacts/symbols .

# debian:trixie-slim, multi-arch index digest pinned 2026-12-06. Bump deliberately (docs/reference/requirements.md): a new
# ocfs2-tools can turn on mkfs features (O2cb/Ocfs2Commands.cs FsFeatures pins them explicitly).
ARG BASE_IMAGE=debian:trixie-slim@sha256:8aa5a7bf5a1955bddbe7d74fcdd0b91ab30e74362a8b73af672b0481b35b44a0

# The runtime packages come from snapshot.debian.org at this timestamp: the one the base image itself was built from
# (its /etc/apt/sources.list.d/debian.sources names it), so a rebuild installs the same packages. Bump it together with
# BASE_IMAGE (docs/reference/requirements.md). Plain http: apt checks the archive signatures.
ARG DEBIAN_SNAPSHOT=20261123T000000Z

# The exact ocfs2-tools Debian package version in that snapshot (tools/run-root-tests-ocfs2.sh installs the same one).
ARG OCFS2_TOOLS_VERSION=1.8.8-3

# dotnet/install-scripts at a fixed commit, and the SHA-256 of its src/dotnet-install.sh (checked before it runs).
ARG DOTNET_INSTALL_COMMIT=ee83f9c42135205be4e0503bd472b6f99c9b7d51
ARG DOTNET_INSTALL_SHA256=082f7685e156738a1b2e2ed8381a621870d4ce8e8c59278034556f05c186eb2e

FROM --platform=linux/amd64 ${BASE_IMAGE} AS build
ARG DOTNET_INSTALL_COMMIT
ARG DOTNET_INSTALL_SHA256
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 DOTNET_ROOT=/usr/share/dotnet PATH=/usr/share/dotnet:$PATH
# clang + lld + zlib1g-dev: the Native AOT toolchain on glibc. libssl/libstdc++: the SDK itself. curl: dotnet-install.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl clang lld zlib1g-dev libssl3t64 libstdc++6 libgcc-s1 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src

COPY nuget.config global.json Directory.Build.props Directory.Packages.props ./
RUN curl -sSfL "https://raw.githubusercontent.com/dotnet/install-scripts/${DOTNET_INSTALL_COMMIT}/src/dotnet-install.sh" -o /tmp/dotnet-install.sh \
    && echo "${DOTNET_INSTALL_SHA256}  /tmp/dotnet-install.sh" | sha256sum -c - \
    && bash /tmp/dotnet-install.sh --jsonfile global.json --install-dir /usr/share/dotnet --no-path \
    && dotnet --version

# Restore first (cached until a project or package version changes).
COPY src/HyperVolume.Csi.Ocfs2/HyperVolume.Csi.Ocfs2.csproj src/HyperVolume.Csi.Ocfs2/
COPY src/HyperVolume.Csi/HyperVolume.Csi.csproj src/HyperVolume.Csi/
COPY src/HyperVolume.Protocol/HyperVolume.Protocol.csproj src/HyperVolume.Protocol/
COPY src/HyperVolume.Transport/HyperVolume.Transport.csproj src/HyperVolume.Transport/
RUN dotnet restore src/HyperVolume.Csi.Ocfs2/HyperVolume.Csi.Ocfs2.csproj -r linux-x64 --configfile nuget.config

COPY src/HyperVolume.Csi.Ocfs2/ src/HyperVolume.Csi.Ocfs2/
COPY src/HyperVolume.Csi/ src/HyperVolume.Csi/
COPY src/HyperVolume.Protocol/ src/HyperVolume.Protocol/
COPY src/HyperVolume.Transport/ src/HyperVolume.Transport/

ARG REVISION=unknown
RUN dotnet publish src/HyperVolume.Csi.Ocfs2/HyperVolume.Csi.Ocfs2.csproj -c Release -r linux-x64 --no-restore \
        -p:PublishAot=true -p:StripSymbols=true -p:IsTransformWebConfigDisabled=true -p:SourceRevisionId=${REVISION} -o /out \
    && ls -la /out \
    && test -x /out/HyperVolume.Csi.Ocfs2 && test -f /out/HyperVolume.Csi.Ocfs2.dbg \
    && ldd /out/HyperVolume.Csi.Ocfs2

FROM scratch AS symbols
COPY --from=build /out/HyperVolume.Csi.Ocfs2.dbg /hypervolume-ocfs2.dbg

FROM --platform=linux/amd64 ${BASE_IMAGE}
ARG VERSION=0.0.0-dev
ARG REVISION=unknown
ARG OCFS2_TOOLS_VERSION
ARG DEBIAN_SNAPSHOT
LABEL org.opencontainers.image.title="hypervolume-ocfs2" \
      org.opencontainers.image.description="HyperVolume OCFS2 driver for Hyper-V (ocfs2.hypervolume.io: node, resizer and leave modes)" \
      org.opencontainers.image.source="https://github.com/ODickins/HyperVolume" \
      org.opencontainers.image.url="https://github.com/ODickins/HyperVolume" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.base.name="docker.io/library/debian:trixie-slim"

# ocfs2-tools: mkfs/tunefs/fsck/debugfs.ocfs2, mount.ocfs2, o2cb. util-linux + mount: blkid, wipefs, blockdev,
# findmnt, nsenter, mount, umount. libssl3t64: TLS for the in-cluster Kubernetes API client (loaded at run time). zlib,
# libstdc++/libgcc: what the AOT binary links (ldd below). No ca-certificates (the API server is trusted only through the
# service account CA), no icu (InvariantGlobalization), no .NET runtime.
RUN printf '%s\n' \
        "Types: deb" "URIs: http://snapshot.debian.org/archive/debian/${DEBIAN_SNAPSHOT}" "Suites: trixie trixie-updates" \
        "Components: main" "Signed-By: /usr/share/keyrings/debian-archive-keyring.pgp" "Check-Valid-Until: no" "" \
        "Types: deb" "URIs: http://snapshot.debian.org/archive/debian-security/${DEBIAN_SNAPSHOT}" "Suites: trixie-security" \
        "Components: main" "Signed-By: /usr/share/keyrings/debian-archive-keyring.pgp" "Check-Valid-Until: no" \
        > /etc/apt/sources.list.d/debian.sources \
    && apt-get update \
    && apt-get install -y --no-install-recommends "ocfs2-tools=${OCFS2_TOOLS_VERSION}" util-linux mount libssl3t64 zlib1g libstdc++6 libgcc-s1 \
    && rm -rf /var/lib/apt/lists/*

COPY LICENSE /usr/share/doc/hypervolume-ocfs2/LICENSE
COPY --from=build /out/HyperVolume.Csi.Ocfs2 /usr/local/bin/hypervolume-ocfs2

# Build-time checks (plan 07 D11): ocfs2-tools >= 1.8.7; mkfs.ocfs2 accepts -U (D7: every format records its UUID, so
# recovery always has one to compare); the pinned mkfs arguments (feature list included) are accepted; every tool the
# driver runs (O2cb/Ocfs2Commands.cs Ocfs2Tools.All) resolves in /usr/sbin:/usr/bin:/sbin:/bin; the binary's libraries
# are all present.
RUN set -eu; \
    version=$(dpkg-query -W -f '${Version}' ocfs2-tools); \
    dpkg --compare-versions "$version" ge 1.8.7 || { echo "image check: ocfs2-tools $version is older than 1.8.7" >&2; exit 1; }; \
    [ "$version" = "${OCFS2_TOOLS_VERSION}" ] || { echo "image check: ocfs2-tools $version isn't the pinned ${OCFS2_TOOLS_VERSION}" >&2; exit 1; }; \
    echo "image check: ocfs2-tools $version"; \
    usage=$(mkfs.ocfs2 --help 2>&1 || true); \
    case "$usage" in *"-U uuid"*) echo "image check: mkfs.ocfs2 accepts -U";; *) echo "image check: mkfs.ocfs2 has no -U" >&2; exit 1;; esac; \
    truncate -s 2G /tmp/check.img; \
    mkfs.ocfs2 --dry-run -b 4K -C 4K -J size=64M -N 8 -L check -U 0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c --cluster-stack=o2cb \
        --cluster-name=hvocfs2 --global-heartbeat \
        --fs-features=backup-super,sparse,extended-slotmap,inline-data,metaecc,xattr,indexed-dirs,refcount,discontig-bg,clusterinfo,unwritten,append-dio,nousrquota,nogrpquota \
        /tmp/check.img > /tmp/check.out 2>&1 || { cat /tmp/check.out >&2; echo "image check: the pinned mkfs arguments are refused" >&2; exit 1; }; \
    grep '^Features:' /tmp/check.out; rm -f /tmp/check.img /tmp/check.out; \
    for tool in mkfs.ocfs2 tunefs.ocfs2 fsck.ocfs2 mount.ocfs2 o2cb debugfs.ocfs2 umount mount findmnt blkid nsenter wipefs blockdev; do \
        path=; \
        for dir in /usr/sbin /usr/bin /sbin /bin; do \
            if [ -e "$dir/$tool" ]; then path="$dir/$tool"; break; fi; \
        done; \
        if [ -z "$path" ]; then echo "image check: $tool not found" >&2; exit 1; fi; \
        echo "image check: $tool -> $(readlink -f "$path")"; \
    done; \
    if ldd /usr/local/bin/hypervolume-ocfs2 | grep -q 'not found'; then ldd /usr/local/bin/hypervolume-ocfs2 >&2; exit 1; fi; \
    /usr/local/bin/hypervolume-ocfs2 --help > /dev/null

# Non-root by default (the resizer runs like this); the OCFS2 DaemonSet and the leave pod override to root + privileged.
USER 65532:65532
ENTRYPOINT ["/usr/local/bin/hypervolume-ocfs2"]
