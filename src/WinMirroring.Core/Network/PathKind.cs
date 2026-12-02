namespace WinMirroring.Core.Network;

/// <summary>
/// What lies between this machine and an address another device answers at. One device can be reached several
/// ways at once — on the local network and through a VPN both, say — and they are not equally good: the order
/// here is the order they are preferred in, best first.
/// </summary>
public enum PathKind
{
    /// <summary>The same local network (or this very machine): nothing in between but a switch or an access point.</summary>
    Local = 0,

    /// <summary>Another network, reached through a router, with no tunnel in the way.</summary>
    Routed = 1,

    /// <summary>Through a VPN (Tailscale, WireGuard and the like): works from anywhere, with a tunnel's overhead.</summary>
    Vpn = 2,
}
