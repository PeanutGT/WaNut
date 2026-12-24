using WaNut.Core.Network;

namespace WaNut.Core.Tests.Network;

public class ShareAddressTests
{
    private sealed record Address(AdapterKind Kind, string Name = "");

    [Theory]
    [InlineData(AdapterKind.Internet, AdapterKind.Lan, AdapterKind.RadminVpn, AdapterKind.Internet)]
    [InlineData(AdapterKind.Playit, AdapterKind.Lan, AdapterKind.Internet, AdapterKind.Playit)]
    [InlineData(AdapterKind.Tailscale, AdapterKind.Lan, AdapterKind.Tailscale)]
    [InlineData(AdapterKind.Vps, AdapterKind.Vps)]
    public void Pick_SeveralKinds_ReturnsTheOneThatReachesMostFriends(AdapterKind expected, params AdapterKind[] kinds)
    {
        Assert.Equal(expected, ShareAddress.Pick(kinds.Select(k => new Address(k)), a => a.Kind)!.Kind);
    }

    [Fact]
    public void Pick_SameKind_KeepsTheFirst()
    {
        var addresses = new[] { new Address(AdapterKind.Lan, "Ethernet"), new Address(AdapterKind.Lan, "Wi-Fi") };

        Assert.Equal("Ethernet", ShareAddress.Pick(addresses, a => a.Kind)!.Name);
    }

    [Fact]
    public void Pick_NoAddress_ReturnsNull()
    {
        Assert.Null(ShareAddress.Pick(Array.Empty<Address>(), a => a.Kind));
    }

    [Fact]
    public void Pick_EveryKind_HasAPlaceInTheOrder()
    {
        // A kind missing from the order would come out before all the others.
        foreach (var kind in Enum.GetValues<AdapterKind>().Where(k => k != AdapterKind.Vps))
        {
            Assert.Equal(AdapterKind.Vps, ShareAddress.Pick([new Address(kind), new Address(AdapterKind.Vps)], a => a.Kind)!.Kind);
        }
    }
}
