using WaNut.Core.Remote.Manage;

namespace WaNut.Core.Tests.Remote.Manage;

public sealed class VpsBridgeControlTests
{
    [Fact]
    public void RestartCommand_BridgeUnit_RestartsOnlyThatUnit()
    {
        Assert.Equal("sudo -n systemctl restart 'wanut-bridge-abc.service'", VpsBridgeControl.RestartCommand("wanut-bridge-abc.service"));
    }

    [Theory]
    [InlineData("sshd.service")]
    [InlineData("wanut-bridge-.service")]
    [InlineData("wanut-bridge-a;reboot.service")]
    [InlineData("wanut-bridge-a b.service")]
    public void RestartCommand_OtherUnit_Throws(string unit)
    {
        Assert.Throws<ArgumentException>(() => VpsBridgeControl.RestartCommand(unit));
    }

    [Fact]
    public void ServerIdOf_BridgeUnit_ReadsId()
    {
        Assert.Equal("abc", VpsBridgeControl.ServerIdOf("wanut-bridge-abc.service"));
        Assert.Null(VpsBridgeControl.ServerIdOf("sshd.service"));
    }

    [Theory]
    [InlineData(104_857_600, 52_428_800, false)]
    [InlineData(104_857_600, 5_000_000, true)]
    [InlineData(10_000_000, 1_000_000, true)]
    [InlineData(10_000_000, 3_000_000, false)]
    [InlineData(0, 0, false)]
    public void IsDiskLow_UnderTenPercentOrTwoGigabytes(long totalKb, long freeKb, bool low)
    {
        var status = VpsStatusProbe.Parse($"disk={totalKb} {totalKb - freeKb} {freeKb}");

        Assert.Equal(low, status.IsDiskLow);
    }
}
