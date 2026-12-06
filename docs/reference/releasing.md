# Releasing HyperVolume

Releases are built, signed and published by GitHub Actions from a `v*` tag, never from a workstation:
`.github/workflows/release.yml` (publish) calls `.github/workflows/release-build.yml` (build and check, read-only).
The only credential is the workflow's own `GITHUB_TOKEN`; signatures are keyless (Sigstore, GitHub OIDC).

## What a release publishes

| What | Where |
|---|---|
| CSI driver image, **linux/amd64 only** | `ghcr.io/odickins/hypervolume-csi:<version>`, plus `:latest` for a release without a pre-release suffix. buildx SBOM (SPDX) and SLSA provenance (`mode=max`) in the image index; cosign keyless signature and cosign attestations (`spdxjson`, `slsaprovenance1`) on the digest |
| OCFS2 driver image (`ocfs2.hypervolume.io`), **linux/amd64 only** | `ghcr.io/odickins/hypervolume-ocfs2:<version>` (+ `:latest` likewise), with the same SBOM, provenance, signature and attestations |
| Helm chart (version = appVersion = `<version>`) | `oci://ghcr.io/odickins/charts/hypervolume-csi:<version>`, cosign keyless signature |
| GitHub release `v<version>` (pre-release when the tag has a `-` suffix) | assets: `HyperVolume.Agent-<version>.msi` (unsigned), `hypervolume-csi-<version>.tgz` (the chart), `hypervolume-csi-<version>.yaml` (rendered manifest, image pinned by digest), `hypervolume-csi-<version>-linux-amd64.dbg` (the driver's symbols), `hypervolume-csi-<version>.spdx.json` (SBOM), `hypervolume-csi-<version>.provenance.json` (SLSA provenance), the same three for the OCFS2 image (`hypervolume-ocfs2-<version>-linux-amd64.dbg`, `.spdx.json`, `.provenance.json`), `SHA256SUMS` (of all of these) and `SHA256SUMS.sigstore.json` (its keyless signature bundle); notes with the install and verify commands plus GitHub's generated notes |

## Versions

`Directory.Build.props` `Version` is the product version; the chart's `version`/`appVersion` must equal it (CI checks).
The tag decides the release version:

- `v0.1.0`: needs `Version` `0.1.0`. A normal release (`:latest` moves, GitHub "Latest").
- `v0.1.0-rc.1` (any SemVer pre-release suffix): needs `Version` `0.1.0` too, so release candidates need no commit. A
  GitHub pre-release; `:latest` doesn't move.
- Anything else (`v0.1.1` while `Version` is `0.1.0`, `v0.1`, `v0.1.0+build`) fails the version gate before anything is
  built.

The version is passed to every build: `build.ps1 -Version` (assemblies, the agent's reported version, the MSI name),
the image's `VERSION` build argument and tag, `helm package --version --app-version`. MSI versions are numeric, so an rc
MSI has ProductVersion `0.1.0` like the final one: **uninstall an rc MSI before installing a later build of the same
version** (the notes of a pre-release say so).

## Cutting a release

1. For a new version (not an rc of the current one): bump `Version` in `Directory.Build.props`, `version` and
   `appVersion` in `charts/hypervolume-csi/Chart.yaml`, and `newTag` in `deploy/kubernetes/kustomization.yaml` (plus the
   image tags in `daemonset-node.yaml`/`deployment-resizer.yaml` if they name it); commit, push, wait for CI (green,
   including its `Release dry run` job).
   **OCFS2 image packages, at every release** (security fixes, e.g. libssl, reach the image only this way): in
   `src/HyperVolume.Csi.Ocfs2/Dockerfile` bump `BASE_IMAGE` to the current `debian:trixie-slim` index digest, set
   `DEBIAN_SNAPSHOT` to the timestamp in that image's `/etc/apt/sources.list.d/debian.sources`, and check
   `OCFS2_TOOLS_VERSION` against the snapshot (`apt-cache policy ocfs2-tools` in the new image; a new version also needs
   the root tests, `tools/run-root-tests-ocfs2.sh`, and a look at mkfs's defaults against `Ocfs2Commands.FsFeatures`).
   Record the new values in `docs/reference/requirements.md`.
2. Tag the commit CI passed and push the tag:
   ```bash
   git tag -a v0.1.0 -m "HyperVolume 0.1.0"      # or v0.1.0-rc.1
   git push origin v0.1.0
   ```
3. Watch the `Release` run (`gh run watch`). It needs about the time of a CI run. If a publish job fails, fix the cause
   and re-run the failed jobs: pushes are by digest, so a re-run pushes the same bytes; `gh release create` runs last.
4. Check the release page and verify the signatures (below) from a clean machine.

## What the workflow does

`release-build.yml` (`workflow_call`, `contents: read` only):

1. **Version gate** (above).
2. **Image**: a BuildKit builder pinned by digest; a smoke build loaded into Docker and the external-resizer startup
   check against it (`test/resizer/run-resizer-startup.sh --image`); the `symbols` target; then the release build
   (same cache) with `--sbom=generator=<syft scanner pinned by digest>` and `--provenance=mode=max`, exported as an
   **OCI layout tarball**. The digest comes from the build metadata and must match the layout's `index.json`;
   `tools/release-attestations.sh` extracts the SBOM and provenance predicates from the layout. A **pre-flight** pushes
   the layout with `oras cp` to a throwaway `registry:3` on the runner, checks the digest survived, and signs, attests
   and verifies there with an ephemeral cosign key, i.e. the publish commands minus keyless.
   **OCFS2 image** (`ocfs2-image`): the same steps for `src/HyperVolume.Csi.Ocfs2/Dockerfile` (resizer startup check
   `test/resizer/run-ocfs2-resizer-startup.sh`), assets `hypervolume-ocfs2-<v>-…`.
3. **Chart**: `test/chart/check-chart.sh` (every static check CI runs), then `helm package --version <v> --app-version <v>`.
4. **MSI**: `./build.ps1 -Version <v>` on `windows-2025` (all tests, agent publish, MSI). A `TODO(signing)` comment marks
   where code signing goes once a certificate exists.
5. **Assemble**: `helm template` of the packaged chart (defaults + `namespace.create=true`, `image.digest` = the built
   digest) checked with kubeconform 1.35.0/1.37.0 and for the pinned image reference; `SHA256SUMS` over every asset, the
   OCFS2 image's symbols, SBOM and provenance included (each required); the release notes (both image digests).

`release.yml` (only on a tag, and not for a dry run):

- **publish-image** (`packages: write`, `id-token: write`): `oras cp` of the same OCI layout to
  `ghcr.io/odickins/hypervolume-csi:<v>` (the pushed digest must equal the built one), `oras tag … latest` unless a
  pre-release, `cosign sign` + `cosign attest` (SBOM, provenance) keyless, then `cosign verify` /
  `verify-attestation` with the exact identity.
- **publish-ocfs2-image**: the same for `ghcr.io/odickins/hypervolume-ocfs2:<v>`.
- **publish-chart** (`packages: write`, `id-token: write`): `helm push` to `oci://ghcr.io/odickins/charts`,
  `cosign sign` of the pushed digest, verify.
- **release** (`contents: write`, `id-token: write`; after both image pushes and the chart's): `sha256sum -c`, `cosign sign-blob` of `SHA256SUMS`,
  `gh release create --verify-tag --generate-notes` (+ `--prerelease --latest=false` for a `-` suffix).

Everything else runs with `contents: read`. Concurrency: one run per tag, never cancelled. Actions are pinned by commit
SHA; downloaded tools (helm, kubeconform, oras, actionlint) by sha256; images by digest.

**Dry runs.** CI's `Release dry run` job runs `release-build.yml` on every push to a branch (version
`<Version>-dev.<CI run number>`) and keeps the artifacts for 7 days: `release-assets` (everything a release would
attach, plus `release-notes.md`), `release-image-oci` (the image layout), and the per-job `release-image-assets`,
`release-chart`, `release-msi`. Once `release.yml` is on the default branch, **Actions → Release → Run workflow** with
`dry_run` ticked (the default) does the same on any ref; `dry_run` unticked is accepted only on a `v*` tag. Neither
logs in to a registry, signs with a real identity, or creates a release.

## Verifying a release

The signing identity is the release workflow at the tag:

```bash
V=0.1.0
ID="https://github.com/ODickins/HyperVolume/.github/workflows/release.yml@refs/tags/v$V"
ISSUER=https://token.actions.githubusercontent.com
DIGEST=$(docker buildx imagetools inspect ghcr.io/odickins/hypervolume-csi:$V | awk '/^Digest:/ {print $2; exit}')   # or from the notes

cosign verify ghcr.io/odickins/hypervolume-csi@$DIGEST --certificate-identity "$ID" --certificate-oidc-issuer "$ISSUER"
cosign verify-attestation --type spdxjson ghcr.io/odickins/hypervolume-csi@$DIGEST \
  --certificate-identity "$ID" --certificate-oidc-issuer "$ISSUER"
cosign verify-attestation --type slsaprovenance1 ghcr.io/odickins/hypervolume-csi@$DIGEST \
  --certificate-identity "$ID" --certificate-oidc-issuer "$ISSUER"
cosign verify ghcr.io/odickins/charts/hypervolume-csi:$V --certificate-identity "$ID" --certificate-oidc-issuer "$ISSUER"

# release assets (downloaded into the current directory)
cosign verify-blob SHA256SUMS --bundle SHA256SUMS.sigstore.json --certificate-identity "$ID" --certificate-oidc-issuer "$ISSUER"
sha256sum -c --ignore-missing SHA256SUMS
```

Any release: `--certificate-identity-regexp '^https://github\.com/ODickins/HyperVolume/\.github/workflows/release\.yml@refs/tags/v.*$'`
instead of `--certificate-identity`. Use cosign v3 (the workflow signs with v3.1.5; signatures are stored as OCI 1.1
referrers / Sigstore bundles). The release notes print the image digest. `docker buildx imagetools inspect <image>
--format '{{json .SBOM}}'` / `'{{json .Provenance}}'` shows buildx's own attestations.

The MSI isn't code-signed (no certificate yet): Windows SmartScreen may warn. Check it against `SHA256SUMS` (whose
signature is verified above): `Get-FileHash .\HyperVolume.Agent-<v>.msi -Algorithm SHA256`.

## Owner: one-time GitHub settings (before the first tag)

None of these is done by the workflow or by anyone but the repository owner.

1. **Actions workflow permissions**: nothing to change. Each publish job asks for `packages: write` / `id-token: write`
   / `contents: write` itself, which works with the default "Read repository contents and packages permissions"
   setting. (Only if an organisation policy restricts what jobs may request would this need loosening.)
2. **Tag protection (recommended)**: a repository ruleset for `refs/tags/v*` limiting who can create, update or delete
   release tags, since a tag push publishes and signs.
3. **After the first tag** (the packages don't exist before it): GHCR creates `hypervolume-csi` and `charts/hypervolume-csi`
   as packages of the `ODickins` account, **private** by default, with this repository granted access because the
   workflow's `GITHUB_TOKEN` pushed them. Decide for each, under *Your profile → Packages → <package> → Package
   settings*:
   - **Visibility**: public (anyone can pull the image and `helm install` the chart without credentials; what the
     release notes assume), or private (every cluster then needs an `imagePullSecrets` entry for GHCR, the chart's
     `imagePullSecrets` value, and `helm registry login ghcr.io` before `helm install`). GitHub doesn't let a public
     package be made private again, so decide before the first public release.
   - **Repository link**: confirm the package is connected to `ODickins/HyperVolume` (the image carries the
     `org.opencontainers.image.source` label, which links it; the chart has no such label, so link
     `charts/hypervolume-csi` by hand with *Connect repository* if it isn't), so it shows on the repository page and
     inherits its access.
   - **Manage Actions access**: this repository with the *Write* role (needed for later releases to push new
     versions; GitHub normally sets it for the repository that created the package).
4. **Release candidates first**: a `v0.1.0-rc.1` tag exercises the whole pipeline (GHCR pushes, keyless signing, a
   GitHub pre-release) without moving `:latest`; delete the rc release and package versions afterwards if wanted.

## Not covered yet

- arm64 images (the driver is built `linux-musl-x64` Native AOT; a second platform needs an arm64 AOT build).
- Code signing of the MSI (see the `TODO(signing)` in `release-build.yml`).
- GitHub artifact attestations (`actions/attest-build-provenance`) for the MSI: the signed `SHA256SUMS` covers it.
