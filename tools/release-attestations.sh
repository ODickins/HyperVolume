#!/usr/bin/env bash
# Extracts the SBOM (SPDX) and the SLSA provenance that `docker buildx build --sbom=true --provenance=mode=max` attaches
# to an image, from the OCI layout the build exported (--output type=oci,dest=<tar>; extract the tar first), as plain
# predicate files for the release assets and for `cosign attest`.
#   tools/release-attestations.sh <oci-layout-dir> <image-index-digest> <out-dir> <file-prefix>
# Writes <out-dir>/<file-prefix>.spdx.json (the SPDX document) and <out-dir>/<file-prefix>.provenance.json (the SLSA
# predicate), and prints "provenance-type=slsaprovenance1|slsaprovenance" (cosign's --type for that predicate).
# Fails unless the index has exactly one platform image and one attestation manifest holding both predicates.
# Release workflow: .github/workflows/release-build.yml (docs/reference/releasing.md).
set -euo pipefail

if (($# != 4)); then
    echo "usage: $0 <oci-layout-dir> <image-index-digest> <out-dir> <file-prefix>" >&2
    exit 2
fi
layout="$1" index_digest="$2" out="$3" prefix="$4"
blob() { local path="$layout/blobs/sha256/${1#sha256:}"; [[ -f "$path" ]] || { echo "missing blob $1" >&2; exit 1; }; echo "$path"; }

index="$(blob "$index_digest")"
images="$(jq '[.manifests[] | select(.annotations["vnd.docker.reference.type"] != "attestation-manifest")] | length' "$index")"
attestation="$(jq -r '[.manifests[] | select(.annotations["vnd.docker.reference.type"] == "attestation-manifest")]
    | if length == 1 then .[0].digest else error("expected one attestation manifest, found \(length)") end' "$index")"
[[ "$images" == 1 ]] || { echo "expected one platform image in $index_digest, found $images" >&2; exit 1; }

layer_of() {
    jq -r --arg type "$1" '[.layers[] | select(.annotations["in-toto.io/predicate-type"] | startswith($type))]
        | if length == 1 then .[0].digest + " " + .[0].annotations["in-toto.io/predicate-type"]
          else error("expected one \($type) layer, found \(length)") end' "$(blob "$attestation")"
}

mkdir -p "$out"
read -r sbom_digest _ < <(layer_of "https://spdx.dev/Document")
jq -e '.predicate | select(.spdxVersion)' "$(blob "$sbom_digest")" > "$out/$prefix.spdx.json"

read -r provenance_digest provenance_type < <(layer_of "https://slsa.dev/provenance/")
jq -e '.predicate' "$(blob "$provenance_digest")" > "$out/$prefix.provenance.json"
case "$provenance_type" in
    https://slsa.dev/provenance/v1) echo "provenance-type=slsaprovenance1" ;;
    https://slsa.dev/provenance/v0.2) echo "provenance-type=slsaprovenance" ;;
    *) echo "unknown provenance predicate type $provenance_type" >&2; exit 1 ;;
esac
