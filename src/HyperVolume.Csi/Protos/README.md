# Vendored CSI specification

`csi.proto` is the Container Storage Interface specification's protobuf definition, copied byte for byte (not edited):

| | |
|---|---|
| Source | https://github.com/container-storage-interface/spec/blob/v1.14.0/csi.proto |
| Version | v1.14.0 |
| Commit | `fd2dbb3af215c4faeba7df1cfc9400d16be5d98e` |
| SHA-256 | `19d8675ab70b496b47ef6f38b1aff8a2eaa33b2212c3f821766f9d332b291eb5` |
| Licence | Apache License 2.0, copyright the CSI spec authors; the spec repository's `LICENSE` is copied alongside as [`LICENSE`](LICENSE) |

The upstream file carries no licence header of its own (it is generated from `spec.md` by the spec's `make`), so the licence travels as the adjacent `LICENSE` file.

`HyperVolume.Csi` compiles it with `Grpc.Tools` (`GrpcServices="Server"`); `HyperVolume.Csi.Tests` compiles the same file with `GrpcServices="Client"` to call the driver the way kubelet and the sidecars do.

To update: download `csi.proto` and `LICENSE` from the new tag, replace both files, and update the table above.
