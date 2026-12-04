extern alias driver;

using driver::HyperVolume.Csi.Rules;
using Grpc.Core;
using HyperVolume.Csi.Tests.Staging;
using Mode = driver::Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>StorageClass parameters and ValidateVolumeCapabilities' decision (design §5).</summary>
public sealed class ControllerRulesTests
{
    public static TheoryData<string[], bool, string> ParameterCases => new()
    {
        // keys, accepted?, why
        { [], true, "none" },
        { ["csi.storage.k8s.io/pvc/name", "csi.storage.k8s.io/pvc/namespace", "csi.storage.k8s.io/pv/name"], true, "--extra-create-metadata: accepted and ignored" },
        { ["csi.storage.k8s.io/pvc/name"], true, "one of them" },
        { ["fsType"], false, "a misspelt fs type (the right one is stripped by the provisioner)" },
        { ["csi.storage.k8s.io/fstype"], false, "the provisioner strips it; arriving here means something's wrong" },
        { ["csi.storage.k8s.io/provisioner-secret-name"], false, "secret references are the provisioner's, stripped" },
        { ["CSI.STORAGE.K8S.IO/PVC/NAME"], false, "keys are case-sensitive" },
        { ["csi.storage.k8s.io/pvc/name", "replicas"], false, "one unknown among accepted ones" },
    };

    [Theory]
    [MemberData(nameof(ParameterCases))]
    public void CheckParameters_FollowsTheTable(string[] keys, bool accepted, string why)
    {
        var result = ControllerRules.CheckParameters(keys).Value;

        Assert.True(accepted ? result is ParametersAccepted : result is ParametersRefused, why);
        if (result is ParametersRefused refused)
        {
            Assert.Equal(StatusCode.InvalidArgument, refused.ToStatus().Code);
            Assert.All(keys.Where(k => !ControllerRules.AcceptedParameters.Contains(k)), k => Assert.Contains($"'{k}'", refused.Reason, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void CheckParameters_NamesUnknownKeysSorted()
    {
        var refused = Assert.IsType<ParametersRefused>(ControllerRules.CheckParameters(["zeta", "alpha"]).Value);

        Assert.Contains("parameters 'alpha', 'zeta'", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void MutableParameters_AreRefused_WhenPresent()
    {
        Assert.IsType<ParametersAccepted>(ControllerRules.CheckMutableParameters([]).Value);
        Assert.IsType<ParametersAccepted>(ControllerRules.CheckMutableParameters(null).Value);
        Assert.IsType<ParametersRefused>(ControllerRules.CheckMutableParameters(["iops"]).Value);
    }

    [Fact]
    public void CheckMountFlags_ChecksEveryCapability()
    {
        Assert.IsType<MountFlagsAccepted>(ControllerRules.CheckMountFlags("xfs", [NodePublisherTests.Capability(flags: "noatime"), NodePublisherTests.Capability()]).Value);
        Assert.IsType<MountFlagsRefused>(ControllerRules.CheckMountFlags("xfs", [NodePublisherTests.Capability(), NodePublisherTests.Capability(flags: "norecovery")]).Value);
        Assert.IsType<MountFlagsRefused>(ControllerRules.CheckMountFlags("xfs", [NodePublisherTests.Capability(flags: "commit=5")]).Value);
    }

    [Fact]
    public void Validate_ConfirmsOnlyWhenEverythingIsSupported()
    {
        Assert.IsType<ValidationConfirmed>(ControllerRules.Validate([NodePublisherTests.Capability()], [], [], []).Value);
        Assert.IsType<ValidationConfirmed>(ControllerRules.Validate([NodePublisherTests.Capability(Mode.SingleNodeMultiWriter)], ["csi.storage.k8s.io/pv/name"], null, null).Value);
        Assert.IsType<ValidationNotConfirmed>(ControllerRules.Validate([NodePublisherTests.Capability(Mode.MultiNodeSingleWriter)], [], [], []).Value);
        Assert.IsType<ValidationNotConfirmed>(ControllerRules.Validate([NodePublisherTests.Capability()], [], ["anything"], []).Value);
    }
}
