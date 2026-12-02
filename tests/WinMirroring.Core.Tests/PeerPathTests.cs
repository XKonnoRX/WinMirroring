using System.Net;
using System.Net.NetworkInformation;
using WinMirroring.Core.Network;
using WinMirroring.Core.Peers;

namespace WinMirroring.Core.Tests;

/// <summary>
/// One device can be reached several ways at once, and a VPN's interface does not look like a network at all.
/// What is held here is what is decided about an address without anything being sent: whose word is listened to,
/// what lies between here and there, and which of a device's addresses comes first.
/// </summary>
public class PeerPathTests
{
    private static readonly NetworkInterfaceInfo Lan = Nic("192.168.1.208", 24);
    private static readonly NetworkInterfaceInfo VirtualSwitch = Nic("172.18.16.1", 20);
    private static readonly NetworkInterfaceInfo Tunnel = Nic("172.19.0.1", 24, vpn: true);
    private static readonly NetworkInterfaceInfo Tailscale = Nic("100.64.140.15", 32, NetworkInterfaceType.Unknown, vpn: true);

    private static NetworkInterfaceInfo Nic(string address, int prefix, NetworkInterfaceType type = NetworkInterfaceType.Ethernet, bool vpn = false) =>
        new("{id-" + address + "}", "nic " + address, "test adapter", IPAddress.Parse(address), new IPv4Subnet(IPAddress.Parse(address), prefix), type, false, vpn);

    /// <summary>The routing table of the machine this was written on: the tailnet through Tailscale, the rest of the world through the cable.</summary>
    private static IPAddress? Routes(IPAddress remote) =>
        new IPv4Subnet(IPAddress.Parse("100.64.0.0"), 10).Contains(remote) ? Tailscale.Address
        : Tunnel.Subnet.Contains(remote) ? Tunnel.Address
        : Lan.Address;

    private static NetworkSelection Selection(params NetworkInterfaceInfo[] selected) =>
        NetworkSelection.Of([Lan, VirtualSwitch, Tunnel, Tailscale], selected, includeLoopback: false, Routes);

    private static IPAddress Ip(string text) => IPAddress.Parse(text);

    /// <summary>
    /// The fault this is here for. Tailscale's interface is one address and no network, so nobody is "in its
    /// subnet", and a device on the tailnet was only ever listened to by a machine that had been told its address.
    /// </summary>
    [Fact]
    public void SomebodyOnTheTailnetIsListenedToWhenTailscaleIsSelected()
    {
        var all = Selection(Lan, VirtualSwitch, Tunnel, Tailscale);

        Assert.False(all.IsInSelectedSubnet(Ip("100.99.151.88")));
        Assert.True(all.IsBeyondSelectedTunnel(Ip("100.99.151.88")));
        Assert.True(all.IsSourceAllowed(Ip("100.99.151.88")));
        Assert.True(all.IsSourceAllowed(Ip("192.168.1.191"))); // a neighbour, as before
    }

    [Fact]
    public void WithTailscaleNotSelectedTheTailnetIsStillNobody()
    {
        var onlyTheCable = Selection(Lan);

        Assert.False(onlyTheCable.IsSourceAllowed(Ip("100.99.151.88")));
        Assert.True(onlyTheCable.IsSourceAllowed(Ip("192.168.1.191")));
    }

    /// <summary>
    /// "Reached through an interface I use" must not come to mean everybody. A router is not a tunnel, so another
    /// network behind the cable's gateway is still outside; and an address of the Internet is outside whatever
    /// the routing table says — a VPN that takes all traffic routes all of it.
    /// </summary>
    [Fact]
    public void WhatComesThroughARouterOrFromTheInternetIsNotBeyondATunnel()
    {
        var all = Selection(Lan, VirtualSwitch, Tunnel, Tailscale);
        Assert.False(all.IsSourceAllowed(Ip("10.20.30.40")));  // private, but through the cable's router
        Assert.False(all.IsSourceAllowed(Ip("8.8.8.8")));

        var everythingThroughTheTunnel = NetworkSelection.Of([Lan, Tunnel], [Lan, Tunnel], includeLoopback: false, _ => Tunnel.Address);
        Assert.False(everythingThroughTheTunnel.IsSourceAllowed(Ip("8.8.8.8")));
        Assert.True(everythingThroughTheTunnel.IsSourceAllowed(Ip("10.20.30.40")));
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("169.254.10.10", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("fe80::1", false)]
    public void APrivateAddressIsOneOfTheRangesNobodyOnTheInternetHas(string address, bool expected) =>
        Assert.Equal(expected, NetworkSelection.IsPrivate(Ip(address)));

    [Theory]
    [InlineData("192.168.1.191", PathKind.Local)]   // a neighbour on the cable
    [InlineData("172.18.20.5", PathKind.Local)]     // a virtual machine on this computer's own switch
    [InlineData("127.0.0.1", PathKind.Local)]
    [InlineData("172.19.0.9", PathKind.Vpn)]        // a neighbour, but on a VPN's network
    [InlineData("100.99.151.88", PathKind.Vpn)]     // through Tailscale, which has no network to be a neighbour on
    [InlineData("10.20.30.40", PathKind.Routed)]    // behind the cable's router
    [InlineData("8.8.8.8", PathKind.Routed)]
    public void WhatLiesBetweenHereAndAnAddress(string address, PathKind expected) =>
        Assert.Equal(expected, Selection(Lan).KindOf(Ip(address)));

    [Fact]
    public void TheRoutingTableIsAskedOncePerAddressNotOncePerBeacon()
    {
        var asked = 0;
        var selection = NetworkSelection.Of([Lan, Tailscale], [Lan, Tailscale], includeLoopback: false, remote =>
        {
            asked++;
            return Routes(remote);
        });

        for (var i = 0; i < 50; i++)
        {
            Assert.True(selection.IsSourceAllowed(Ip("100.99.151.88")));
        }

        Assert.Equal(1, asked);
    }

    /// <summary>By hand, on a machine with Tailscale: what Windows answers when asked the way to a tailnet address.</summary>
    [Fact(Explicit = true)]
    public void WhatThisMachinesRoutingTableSays()
    {
        var text = Environment.GetEnvironmentVariable("WM_ROUTE_PROBE");
        Assert.SkipWhen(string.IsNullOrEmpty(text), "Set WM_ROUTE_PROBE to an address.");
        var selection = NetworkSelection.Resolve([], includeLoopback: false);
        var remote = Ip(text!);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{remote}: leaves by {selection.RouteTo(remote)?.ToString() ?? "nothing"}, is {selection.KindOf(remote)}, listened to: {selection.IsSourceAllowed(remote)}");
    }

    // ---- one device, several addresses -----------------------------------------------------------------------

    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static void See(PeerInfo info, string address, PathKind kind, double atSeconds) =>
        info.SeenAt(new IPEndPoint(Ip(address), 47621), new IPEndPoint(Ip(address), 47620), kind, T0.AddSeconds(atSeconds));

    [Fact]
    public void ADeviceHeardFromTwoWaysIsOneDeviceWithTwoAddressesTheLocalOneFirst()
    {
        var info = new PeerInfo("device");
        See(info, "192.168.1.191", PathKind.Local, 0);
        See(info, "100.119.58.45", PathKind.Vpn, 1); // the later beacon: it used to be "where the device is"
        See(info, "10.20.30.40", PathKind.Routed, 2);

        Assert.Equal(
            ["192.168.1.191", "10.20.30.40", "100.119.58.45"],
            info.FreshPaths(T0.AddSeconds(2)).Select(p => p.Transport.Address.ToString()));
        Assert.Equal(3, info.Clone().Paths.Count);
    }

    [Fact]
    public void AWayThatHasGoneQuietIsNoLongerOneToConnectBy()
    {
        var info = new PeerInfo("device");
        See(info, "192.168.1.191", PathKind.Local, 0);
        See(info, "100.119.58.45", PathKind.Vpn, 0);
        for (var t = 2; t <= 30; t += 2)
        {
            See(info, "100.119.58.45", PathKind.Vpn, t); // it left the house: only the tunnel answers now
        }

        var fresh = info.FreshPaths(T0.AddSeconds(30));
        Assert.Equal("100.119.58.45", Assert.Single(fresh).Transport.Address.ToString());
        Assert.Equal(2, info.Paths.Count); // still known as where it was last
    }

    [Fact]
    public void HowLongAWayHasBeenThereIsCountedFromWhenItCameBackNotFromWhenItWasFirstEverSeen()
    {
        var info = new PeerInfo("device");
        See(info, "192.168.1.191", PathKind.Local, 0);
        See(info, "192.168.1.191", PathKind.Local, 2);
        Assert.Equal(T0, info.Paths[0].FirstSeen);

        See(info, "192.168.1.191", PathKind.Local, 300); // gone for five minutes and back
        Assert.Equal(T0.AddSeconds(300), info.Paths[0].FirstSeen);

        See(info, "192.168.1.191", PathKind.Local, 302);
        Assert.Equal(T0.AddSeconds(300), info.Paths[0].FirstSeen);
        Assert.Single(info.Paths);
    }
}
