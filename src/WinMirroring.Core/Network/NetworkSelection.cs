using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace WinMirroring.Core.Network;

/// <summary>The interfaces this node binds to and advertises on, resolved from settings against the live adapter list.</summary>
public sealed class NetworkSelection
{
    /// <summary>How long what the routing table said about an address is taken as still true.</summary>
    private static readonly TimeSpan RouteKeptFor = TimeSpan.FromSeconds(30);

    private readonly Func<IPAddress, IPAddress?> _routeSource;
    private readonly ConcurrentDictionary<IPAddress, (NetworkInterfaceInfo? Through, long Ticks)> _routes = new();

    private NetworkSelection(
        IReadOnlyList<NetworkInterfaceInfo> all,
        IReadOnlyList<NetworkInterfaceInfo> selected,
        bool includeLoopback,
        Func<IPAddress, IPAddress?>? routeSource = null)
    {
        AllInterfaces = all;
        SelectedInterfaces = selected;
        IncludeLoopback = includeLoopback;
        _routeSource = routeSource ?? SystemRouteSource;
    }

    /// <summary>A selection made of given parts, with a given routing table: for tests, which have no adapters to count on.</summary>
    internal static NetworkSelection Of(
        IReadOnlyList<NetworkInterfaceInfo> all,
        IReadOnlyList<NetworkInterfaceInfo> selected,
        bool includeLoopback,
        Func<IPAddress, IPAddress?> routeSource) => new(all, selected, includeLoopback, routeSource);

    public IReadOnlyList<NetworkInterfaceInfo> AllInterfaces { get; }

    public IReadOnlyList<NetworkInterfaceInfo> SelectedInterfaces { get; }

    public bool IncludeLoopback { get; }

    /// <summary>Distinct addresses to bind listeners to.</summary>
    public IReadOnlyList<IPAddress> BindAddresses =>
        SelectedInterfaces.Select(i => i.Address).Distinct().ToList();

    public static NetworkSelection Resolve(IReadOnlyCollection<string> selectedInterfaceIds, bool includeLoopback)
    {
        ArgumentNullException.ThrowIfNull(selectedInterfaceIds);
        var all = NetworkInterfaceCatalog.Enumerate(includeLoopback);
        var selected = selectedInterfaceIds.Count == 0
            ? all.ToList()
            : all.Where(i => (i.IsLoopback && includeLoopback) || selectedInterfaceIds.Contains(i.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        return new NetworkSelection(all, selected, includeLoopback);
    }

    /// <summary>True when <paramref name="address"/> belongs to one of the selected subnets (or loopback when enabled).</summary>
    public bool IsInSelectedSubnet(IPAddress address)
    {
        if (IncludeLoopback && IPAddress.IsLoopback(address))
        {
            return true;
        }

        foreach (var nic in SelectedInterfaces)
        {
            if (nic.Subnet.Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="address"/> is somebody on the far side of a selected tunnel: a private address
    /// that this machine reaches through a selected interface which is a VPN's or a point-to-point one.
    ///
    /// "In a selected subnet" cannot say that. Tailscale gives its interface one address and no network (a /32),
    /// so nobody is ever in its subnet, and everything arriving from the tailnet used to be turned away — unless
    /// this machine had itself been told that address and was probing it. Two devices on a tailnet therefore saw
    /// each other only when each had the other typed in by hand, or each knew the other from a pairing made on a
    /// local network. Asking the routing table is asking the right thing: is this where I would send my answer
    /// through an interface I was told to use.
    ///
    /// Only private addresses, because a VPN that takes all traffic routes the whole Internet through itself, and
    /// "reached through the tunnel" would then be true of anyone at all.
    /// </summary>
    public bool IsBeyondSelectedTunnel(IPAddress address) =>
        IsPrivate(address)
        && RouteTo(address) is { } through
        && (through.IsVpnLike || through.Subnet.IsPointToPoint)
        && SelectedInterfaces.Any(nic => nic.Address.Equals(through.Address) && string.Equals(nic.Id, through.Id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether what arrives from <paramref name="address"/> is listened to at all: a neighbour on a selected network, or somebody beyond a selected tunnel.</summary>
    public bool IsSourceAllowed(IPAddress address) => IsInSelectedSubnet(address) || IsBeyondSelectedTunnel(address);

    /// <summary>
    /// What lies between this machine and <paramref name="address"/>: its own local network, a router, or a VPN.
    /// Judged over every adapter the machine has, selected or not — it is a fact about the address, not a choice.
    /// </summary>
    public PathKind KindOf(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return PathKind.Local;
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return PathKind.Routed;
        }

        var neighbourOnVpn = false;
        foreach (var nic in AllInterfaces)
        {
            if (nic.Subnet.IsPointToPoint || !nic.Subnet.Contains(address))
            {
                continue;
            }

            if (!nic.IsVpnLike)
            {
                return PathKind.Local;
            }

            neighbourOnVpn = true;
        }

        if (neighbourOnVpn)
        {
            return PathKind.Vpn;
        }

        return RouteTo(address) is { } through && (through.IsVpnLike || through.Subnet.IsPointToPoint)
            ? PathKind.Vpn
            : PathKind.Routed;
    }

    /// <summary>The adapter a packet for <paramref name="address"/> would leave by, as the routing table has it now; null when it has no way there.</summary>
    public NetworkInterfaceInfo? RouteTo(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        var now = Environment.TickCount64;
        if (_routes.TryGetValue(address, out var known) && now - known.Ticks < RouteKeptFor.TotalMilliseconds)
        {
            return known.Through;
        }

        if (_routes.Count > 512)
        {
            // Addresses nobody asked about again; whoever is still around is looked up afresh.
            _routes.Clear();
        }

        var source = _routeSource(address);
        var through = source is null ? null : AllInterfaces.FirstOrDefault(nic => nic.Address.Equals(source));
        _routes[address] = (through, now);
        return through;
    }

    /// <summary>
    /// Asks the routing table without sending anything: a UDP socket "connected" to an address is given the local
    /// address it would send from, and that address is the adapter's.
    /// </summary>
    internal static IPAddress? SystemRouteSource(IPAddress remote)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(new IPEndPoint(remote, 9));
            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>Addresses that are somebody's own network and never the Internet: 10/8, 172.16/12, 192.168/16, 169.254/16 and the 100.64/10 that carriers and Tailscale hand out.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var value = IPv4Subnet.ToUInt32(address);
        return (value & 0xFF000000) == 0x0A000000
            || (value & 0xFFF00000) == 0xAC100000
            || (value & 0xFFFF0000) == 0xC0A80000
            || (value & 0xFFFF0000) == 0xA9FE0000
            || (value & 0xFFC00000) == 0x64400000;
    }
}
