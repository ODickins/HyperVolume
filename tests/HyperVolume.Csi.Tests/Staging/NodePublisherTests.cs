extern alias driver;

using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>NodePublishVolume / NodeUnpublishVolume against the fake host mount table.</summary>
public sealed class NodePublisherTests : IDisposable
{
    private const string VolumeId = "5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/pvc-a";
    private static readonly DeviceNumber Device = new(8, 16);

    private readonly TempFolder _folder = new();
    private readonly FakeMounter _mounter = new();
    private readonly NodePublisher _publisher;
    private readonly string _staging;
    private readonly string _target;

    public NodePublisherTests()
    {
        _publisher = new NodePublisher(_mounter, _folder.Path, NullLogger<NodePublisher>.Instance);
        _staging = Directory.CreateDirectory(_folder.File("staging")).FullName;
        _target = _folder.File("pods/uid/volumes/mount");
        Directory.CreateDirectory(Path.GetDirectoryName(_target)!);
    }

    public void Dispose() => _folder.Dispose();

    public static V1.VolumeCapability Capability(
        V1.VolumeCapability.Types.AccessMode.Types.Mode mode = V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeWriter,
        string fsType = "xfs",
        params string[] flags)
    {
        var capability = new V1.VolumeCapability
        {
            Mount = new V1.VolumeCapability.Types.MountVolume { FsType = fsType },
            AccessMode = new V1.VolumeCapability.Types.AccessMode { Mode = mode },
        };
        capability.Mount.MountFlags.AddRange(flags);
        return capability;
    }

    private Task<CsiStatus> Publish(bool readOnly = false, V1.VolumeCapability? capability = null, string volumeId = VolumeId, string? staging = null, string? target = null) =>
        _publisher.PublishAsync(new PublishRequest(volumeId, staging ?? _staging, target ?? _target, capability ?? Capability(), readOnly), CancellationToken.None);

    [LinuxFact]
    public async Task Publish_BindsStagingOntoTheTarget_CreatingIt()
    {
        _mounter.Add(_staging, Device);

        Assert.Equal(CsiStatus.Ok, await Publish());

        Assert.True(Directory.Exists(_target));
        Assert.Equal(["bind " + _staging + " " + _target + " rw"], _mounter.Calls);
        Assert.Equal(Device, _mounter.TopAt(_target)!.Device);
    }

    [LinuxTheory]
    [InlineData(true, V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeWriter)]
    [InlineData(false, V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeReaderOnly)]
    public async Task Publish_ReadOnly_FromTheFlagOrTheAccessMode(bool readOnly, V1.VolumeCapability.Types.AccessMode.Types.Mode mode)
    {
        _mounter.Add(_staging, Device);

        Assert.Equal(CsiStatus.Ok, await Publish(readOnly, Capability(mode)));

        Assert.Equal("bind " + _staging + " " + _target + " ro", Assert.Single(_mounter.Calls));
    }

    [LinuxFact]
    public async Task Publish_Twice_IsIdempotent()
    {
        _mounter.Add(_staging, Device);
        Assert.Equal(CsiStatus.Ok, await Publish(readOnly: true));

        Assert.Equal(CsiStatus.Ok, await Publish(readOnly: true));

        Assert.Single(_mounter.Calls, c => c.StartsWith("bind", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task Publish_AlreadyMountedIncompatibly_IsAlreadyExists()
    {
        _mounter.Add(_staging, Device);
        Assert.Equal(CsiStatus.Ok, await Publish(readOnly: false));

        Assert.Equal(StatusCode.AlreadyExists, (await Publish(readOnly: true)).Code);

        _mounter.Add(_target, new DeviceNumber(8, 99));
        Assert.Equal(StatusCode.AlreadyExists, (await Publish(readOnly: false)).Code);
    }

    [LinuxFact]
    public async Task Publish_SingleNodeSingleWriter_AtASecondTarget_IsFailedPrecondition()
    {
        // Found by csi-sanity: ReadWriteOncePod publishes at one target at a time (CSI: "exceeds capabilities").
        var snsw = Capability(V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeSingleWriter);
        var second = _folder.File("pods/uid-2/volumes/mount");
        _mounter.Add(_staging, Device);
        Assert.Equal(CsiStatus.Ok, await Publish(capability: snsw));
        Assert.Equal(CsiStatus.Ok, await Publish(capability: snsw)); // idempotent at the same target

        var status = await Publish(capability: snsw, target: second);

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.Contains(_target, status.Message, StringComparison.Ordinal);
        Assert.Single(_mounter.Calls, c => c.StartsWith("bind", StringComparison.Ordinal));

        // Once unpublished, the other target may have it; other access modes never conflict.
        Assert.Equal(CsiStatus.Ok, await _publisher.UnpublishAsync(VolumeId, _target, CancellationToken.None));
        Assert.Equal(CsiStatus.Ok, await Publish(capability: snsw, target: second));
        Assert.Equal(CsiStatus.Ok, await Publish(capability: Capability(V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeMultiWriter)));
    }

    [LinuxFact]
    public async Task Publish_MalformedId_WithAMissingField_IsInvalidArgument()
    {
        // Found by csi-sanity: every InvalidArgument check comes before the malformed-ID NotFound.
        _mounter.Add(_staging, Device);
        Assert.Equal(StatusCode.InvalidArgument, (await Publish(volumeId: "not-an-id", target: "")).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _publisher.PublishAsync(new PublishRequest("not-an-id", _staging, _target, null, false), CancellationToken.None)).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await Publish(volumeId: "not-an-id", capability: Capability(fsType: "btrfs"))).Code);
    }

    [LinuxFact]
    public async Task Publish_NotStaged_IsFailedPrecondition()
    {
        Assert.Equal(StatusCode.FailedPrecondition, (await Publish()).Code);
        Assert.Empty(_mounter.Calls);
    }

    [LinuxFact]
    public async Task Publish_NotVisibleInTheHostNamespace_IsUndone_AndInternal()
    {
        _mounter.Add(_staging, Device);
        _mounter.BindInvisible = true;

        var status = await Publish();

        Assert.Equal(StatusCode.Internal, status.Code);
        Assert.Contains("mountPropagation", status.Message, StringComparison.Ordinal);
        Assert.Contains("umount " + _target, _mounter.Calls);
    }

    [LinuxFact]
    public async Task Publish_BindFailure_IsInternal()
    {
        _mounter.Add(_staging, Device);
        _mounter.FailBind = "mount: permission denied";

        Assert.Equal(StatusCode.Internal, (await Publish()).Code);
    }

    [LinuxTheory]
    [InlineData("", StatusCode.InvalidArgument, "missing volume ID")]
    [InlineData("not-an-id", StatusCode.NotFound, "malformed ID: NotFound (design §5)")]
    [InlineData("5D0C4A5E-0F4B-4C7A-9B1E-2F6A8E3D7C11/pvc-a", StatusCode.NotFound, "uppercase storage ID: malformed")]
    public async Task Publish_BadVolumeId(string volumeId, StatusCode code, string why)
    {
        _mounter.Add(_staging, Device);
        Assert.True(code == (await Publish(volumeId: volumeId)).Code, why);
    }

    [LinuxFact]
    public async Task Publish_BadRequests_AreInvalidArgument()
    {
        _mounter.Add(_staging, Device);

        Assert.Equal(StatusCode.InvalidArgument, (await Publish(staging: "")).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await Publish(target: "")).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await Publish(target: "relative/path")).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await Publish(capability: Capability(V1.VolumeCapability.Types.AccessMode.Types.Mode.MultiNodeMultiWriter))).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await Publish(capability: Capability(fsType: "btrfs"))).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await Publish(capability: Capability(flags: "nouuid"))).Code);
        Assert.Empty(_mounter.Calls);
    }

    [LinuxFact]
    public async Task Unpublish_UnmountsAndRemovesTheTarget()
    {
        _mounter.Add(_staging, Device);
        Assert.Equal(CsiStatus.Ok, await Publish());

        Assert.Equal(CsiStatus.Ok, await _publisher.UnpublishAsync(VolumeId, _target, CancellationToken.None));

        Assert.Null(_mounter.TopAt(_target));
        Assert.False(Directory.Exists(_target));
        Assert.NotNull(_mounter.TopAt(_staging));
    }

    [LinuxTheory]
    [InlineData(VolumeId)]
    [InlineData("not-an-id")]
    public async Task Unpublish_AbsentTarget_IsOk_WhateverTheId(string volumeId) =>
        Assert.Equal(CsiStatus.Ok, await _publisher.UnpublishAsync(volumeId, _target, CancellationToken.None));

    [LinuxFact]
    public async Task Unpublish_Twice_IsOk()
    {
        _mounter.Add(_staging, Device);
        Assert.Equal(CsiStatus.Ok, await Publish());

        Assert.Equal(CsiStatus.Ok, await _publisher.UnpublishAsync(VolumeId, _target, CancellationToken.None));
        Assert.Equal(CsiStatus.Ok, await _publisher.UnpublishAsync(VolumeId, _target, CancellationToken.None));
    }

    [LinuxFact]
    public async Task Unpublish_UnmountFailure_IsInternal_AndKeepsTheDirectory()
    {
        Directory.CreateDirectory(_target);
        _mounter.Add(_target, Device);
        _mounter.FailUnmount = "umount: target is busy";

        Assert.Equal(StatusCode.Internal, (await _publisher.UnpublishAsync(VolumeId, _target, CancellationToken.None)).Code);
        Assert.True(Directory.Exists(_target));
    }

    [LinuxFact]
    public async Task Unpublish_NonEmptyDirectory_IsLeftInPlace()
    {
        Directory.CreateDirectory(_target);
        await File.WriteAllTextAsync(Path.Combine(_target, "stray"), "x");

        Assert.Equal(CsiStatus.Ok, await _publisher.UnpublishAsync(VolumeId, _target, CancellationToken.None));
        Assert.True(File.Exists(Path.Combine(_target, "stray")));
    }

    [LinuxFact]
    public async Task Unpublish_MissingFields_AreInvalidArgument()
    {
        Assert.Equal(StatusCode.InvalidArgument, (await _publisher.UnpublishAsync("", _target, CancellationToken.None)).Code);
        Assert.Equal(StatusCode.InvalidArgument, (await _publisher.UnpublishAsync(VolumeId, "", CancellationToken.None)).Code);
    }
}
