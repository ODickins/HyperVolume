extern alias driver;

using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>StorageClass <c>mountOptions</c> (CSI <c>mount_flags</c>) through the allow-list: one row per case.</summary>
public sealed class MountFlagRulesTests
{
    public static TheoryData<string, string, string?, string> Table => new()
    {
        // fs, flags ("|" separates entries), accepted options in order (null = refused), why
        { "xfs", "", "", "no flags" },
        { "xfs", "noatime", "noatime", "common option" },
        { "xfs", "noatime|nodiratime|lazytime", "lazytime,noatime,nodiratime", "several entries, sorted" },
        { "xfs", "noatime,nodiratime", "noatime,nodiratime", "one entry holding several options" },
        { "xfs", "nodiratime|noatime", "noatime,nodiratime", "order doesn't matter (one operation key)" },
        { "xfs", "noatime|noatime", "noatime", "exact duplicates merged" },
        { "xfs", "relatime", "relatime", "relatime" },
        { "xfs", "discard", "discard", "online discard is the StorageClass's choice" },
        { "xfs", "nodiscard", "nodiscard", "nodiscard" },
        { "xfs", "nosuid|nodev|noexec", "nodev,noexec,nosuid", "the hardening trio" },
        { "xfs", "noatime|relatime", null, "atime options conflict" },
        { "xfs", "discard|nodiscard", null, "discard options conflict" },
        { "xfs", "nouuid", null, "never: a duplicate UUID must fail the mount" },
        { "xfs", "noatime,nouuid", null, "nouuid hidden in a list" },
        { "ext4", "nouuid", null, "never, whatever the filesystem" },
        { "xfs", "norecovery", null, "not on the list: mounts an inconsistent log" },
        { "xfs", "ro", null, "read-only belongs to the access mode / readonly" },
        { "xfs", "rw", null, "not on the list" },
        { "xfs", "sync", null, "not on the list" },
        { "xfs", "context=system_u:object_r:foo_t:s0", null, "not on the list" },
        { "xfs", "", "", "empty list" },
        { "xfs", "noatime,", null, "empty option inside an entry" },
        { "xfs", " noatime ", "noatime", "surrounding spaces trimmed" },
        { "xfs", "no atime", null, "whitespace inside an option" },
        { "xfs", "NOATIME", null, "options are case-sensitive" },
        { "xfs", "logbsize=256k", "logbsize=256k", "xfs log buffer size" },
        { "xfs", "logbsize=32768", "logbsize=32768", "in bytes" },
        { "xfs", "logbsize=48k", null, "not a valid log buffer size" },
        { "xfs", "logbsize=", null, "no value" },
        { "xfs", "logbufs=8", "logbufs=8", "xfs log buffers" },
        { "xfs", "logbufs=1", null, "below 2" },
        { "xfs", "logbufs=9", null, "above 8" },
        { "xfs", "logbufs=-2", null, "negative" },
        { "xfs", "allocsize=64k", "allocsize=64k", "power of two" },
        { "xfs", "allocsize=1g", "allocsize=1g", "the largest" },
        { "xfs", "allocsize=2g", null, "over 1 GiB" },
        { "xfs", "allocsize=3k", null, "under 4 KiB" },
        { "xfs", "allocsize=96k", null, "not a power of two" },
        { "xfs", "logbufs=4|logbufs=8", null, "one key, two values" },
        { "xfs", "logbufs=4|logbufs=4", "logbufs=4", "same key and value twice" },
        { "xfs", "commit=5", null, "ext4 option on xfs" },
        { "xfs", "data=writeback", null, "ext4 option on xfs" },
        { "ext4", "commit=30", "commit=30", "ext4 commit interval" },
        { "ext4", "commit=0", null, "0 isn't allowed" },
        { "ext4", "commit=301", null, "over 300 s" },
        { "ext4", "data=ordered", "data=ordered", "data mode" },
        { "ext4", "data=journal", "data=journal", "data mode" },
        { "ext4", "data=foo", null, "unknown data mode" },
        { "ext4", "errors=panic", "errors=panic", "replaces the pinned errors=remount-ro" },
        { "ext4", "errors=continue", null, "keeps writing on corruption" },
        { "ext4", "logbufs=4", null, "xfs option on ext4" },
        { "ext4", "noatime", "noatime", "common option" },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Check_FollowsTheTable(string fsType, string flags, string? expected, string why)
    {
        var entries = flags.Length == 0 ? [] : flags.Split('|');

        var result = MountFlagRules.Check(fsType, entries).Value;

        if (expected is null)
        {
            var refused = Assert.IsType<MountFlagsRefused>(result);
            Assert.Equal(Grpc.Core.StatusCode.InvalidArgument, refused.ToStatus().Code);
        }
        else
        {
            var accepted = Assert.IsType<MountFlagsAccepted>(result);
            Assert.True(expected == accepted.Canonical, $"{why}: got '{accepted.Canonical}'");
        }
    }

    [Fact]
    public void NullFlags_AreNoFlags() =>
        Assert.Empty(Assert.IsType<MountFlagsAccepted>(MountFlagRules.Check("xfs", null).Value).Options);

    [Fact]
    public void Nouuid_IsRefusedWithItsOwnReason()
    {
        var refused = Assert.IsType<MountFlagsRefused>(MountFlagRules.Check("xfs", ["nouuid"]).Value);
        Assert.Contains("never allowed", refused.Reason, StringComparison.Ordinal);
    }
}
