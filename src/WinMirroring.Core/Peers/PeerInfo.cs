using System.Net;
using WinMirroring.Core.Network;

namespace WinMirroring.Core.Peers;

/// <summary>
/// One way a device answers: an address of its, what lies between here and there, and since when and until when
/// it has been heard from that way without a gap.
/// </summary>
public sealed record PeerPath(IPEndPoint Transport, IPEndPoint Discovery, PathKind Kind, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);

public enum PeerState
{
    /// <summary>Known (paired, or seen earlier) but not heard on the network now.</summary>
    Offline,

    /// <summary>Beacons arrive, no session. Taken back once they stop (see <see cref="PeerDirectory.ExpireUnseen"/>).</summary>
    Discovered,

    Connecting,

    /// <summary>Session established, not paired on both sides yet.</summary>
    Connected,

    Pairing,

    /// <summary>Paired on both sides; feature channels are open.</summary>
    Ready,
}

/// <summary>Everything the UI shows about one peer. Mutated only through <see cref="PeerDirectory"/>.</summary>
public sealed class PeerInfo
{
    public PeerInfo(string id)
    {
        Id = id;
    }

    public string Id { get; }

    public string Name { get; set; } = string.Empty;

    public string Fingerprint { get; set; } = string.Empty;

    public bool IsPaired { get; set; }

    public PeerState State { get; set; } = PeerState.Offline;

    /// <summary>
    /// Where the device is: the address its session runs over while it has one, and otherwise the best of the
    /// ways it is heard from now (see <see cref="Paths"/>).
    /// </summary>
    public IPEndPoint? TransportEndPoint { get; set; }

    public IPEndPoint? DiscoveryEndPoint { get; set; }

    /// <summary>How long after its last beacon a way to the device is still taken to be there. A few beacons' worth: one lost is nothing.</summary>
    public static readonly TimeSpan PathFreshFor = TimeSpan.FromSeconds(20);

    /// <summary>...and how long it stays on the list after that, to be shown as where the device was last.</summary>
    private static readonly TimeSpan PathKeptFor = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Every way this device has lately been heard from. One device is one entry here however many networks it
    /// is on: at home that is the local network and a VPN both at once, and which beacon happened to come last
    /// used to decide where it "was" — and where it was connected to.
    /// </summary>
    public List<PeerPath> Paths { get; private set; } = [];

    /// <summary>Notes a beacon: the device answers at this address, now.</summary>
    public void SeenAt(IPEndPoint transport, IPEndPoint discovery, PathKind kind, DateTimeOffset at)
    {
        var index = Paths.FindIndex(p => p.Transport.Address.Equals(transport.Address));
        var first = index >= 0 && at - Paths[index].LastSeen <= PathFreshFor ? Paths[index].FirstSeen : at;
        var path = new PeerPath(transport, discovery, kind, first, at);
        if (index >= 0)
        {
            Paths[index] = path;
        }
        else
        {
            Paths.Add(path);
        }

        Paths.RemoveAll(p => at - p.LastSeen > PathKeptFor);
    }

    /// <summary>The ways the device is heard from now, the best first: the local network before a router before a VPN, and of two alike the one heard from last.</summary>
    public IReadOnlyList<PeerPath> FreshPaths(DateTimeOffset now) =>
        Paths.Where(p => now - p.LastSeen <= PathFreshFor).OrderBy(p => p.Kind).ThenByDescending(p => p.LastSeen).ToList();

    public DateTimeOffset? LastSeen { get; set; }

    public string? LastError { get; set; }

    public bool HasSession => State is PeerState.Connected or PeerState.Pairing or PeerState.Ready;

    public PeerInfo Clone() => new(Id)
    {
        Name = Name,
        Fingerprint = Fingerprint,
        IsPaired = IsPaired,
        State = State,
        TransportEndPoint = TransportEndPoint,
        DiscoveryEndPoint = DiscoveryEndPoint,
        Paths = [.. Paths],
        LastSeen = LastSeen,
        LastError = LastError,
    };
}
