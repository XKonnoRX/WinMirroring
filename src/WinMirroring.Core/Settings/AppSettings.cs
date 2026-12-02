using WinMirroring.Core.Protocol;

namespace WinMirroring.Core.Settings;

/// <summary>Persisted per-device configuration. Serialized as JSON in the data directory.</summary>
public sealed class AppSettings
{
    public string DeviceId { get; set; } = string.Empty;

    public string DeviceName { get; set; } = string.Empty;

    /// <summary>Thumbprint of the identity certificate in CurrentUser\My.</summary>
    public string CertificateThumbprint { get; set; } = string.Empty;

    public int DiscoveryPort { get; set; } = ProtocolConstants.DefaultDiscoveryPort;

    public int TransportPort { get; set; } = ProtocolConstants.DefaultTransportPort;

    /// <summary>Network interface ids to use. Empty means every interface that is up.</summary>
    public List<string> SelectedInterfaceIds { get; set; } = [];

    /// <summary>
    /// Hold each connection to the network interface its peer is on, so that a VPN switched on or off does not
    /// take it elsewhere and reset it (see Transport.InterfacePin). On by default; here so it can be switched off
    /// in the settings file if it turns out to get in the way on some network.
    /// </summary>
    public bool PinConnectionsToInterface { get; set; } = true;

    /// <summary>
    /// Look for paired devices on the Tailscale network this machine is on, by their names, so that they are found
    /// away from home without an address being entered (see Network.TailscalePeers). Only machines that carry the
    /// name of a device already paired are ever asked. On by default; does nothing where there is no Tailscale.
    /// </summary>
    public bool FindPeersOnTailscale { get; set; } = true;

    /// <summary>Peers that cannot be found by broadcast (VPN): "host" or "host:discoveryPort".</summary>
    public List<string> ManualPeerAddresses { get; set; } = [];

    public List<PairedPeer> PairedPeers { get; set; } = [];

    public bool StartWithWindows { get; set; }

    /// <summary>Check GitHub Releases and install new versions automatically (when the app is idle).</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Floating menu button: its position (−1 means a default corner) and whether the user hid it.</summary>
    public double MenuButtonX { get; set; } = -1;

    public double MenuButtonY { get; set; } = -1;

    public bool MenuButtonHidden { get; set; }

    /// <summary>
    /// Tray-only: the app sits in the notification area and puts nothing else on the screen — no floating button,
    /// no side panel, no window at startup. Only the tray icon opens the main window (devices and settings), and
    /// informational notifications are held back. For a device looked after from afar, where the person at it
    /// should not be bothered. Read by the app (see App.xaml.cs), not by the core.
    /// </summary>
    public bool QuietMode { get; set; }

    public InputSettings Input { get; set; } = new();

    public ClipboardSettings Clipboard { get; set; } = new();

    public AudioSettings Audio { get; set; } = new();

    public ScreenSettings Screen { get; set; } = new();

    public ButtonBarSettings ButtonBar { get; set; } = new();

    public ShellSettings Shell { get; set; } = new();

    public PowerSettings Power { get; set; } = new();

    public PairedPeer? FindPairedById(string peerId) =>
        PairedPeers.FirstOrDefault(p => string.Equals(p.Id, peerId, StringComparison.Ordinal));

    public PairedPeer? FindPairedByFingerprint(string fingerprint) =>
        PairedPeers.FirstOrDefault(p => string.Equals(p.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the device <paramref name="peerId"/> may do <paramref name="right"/> here. Its own allow/deny for
    /// that right if it has one (see <see cref="PairedPeer.Permissions"/>), otherwise the default: the matching
    /// this-device setting, so a device with nothing set is treated exactly as it was before per-device rights.
    ///
    /// A device can be given a right the default withholds — the point of it, for one kept to look after the
    /// others: the console is off by default, and a paired administrator device is the one allowed it.
    /// </summary>
    public bool IsAllowed(string peerId, PeerRight right) =>
        FindPairedById(peerId)?.Permissions.Of(right) ?? DefaultOf(right);

    /// <summary>What a right means for a device that has not been given its own answer: the this-device setting behind it.</summary>
    public bool DefaultOf(PeerRight right) => right switch
    {
        PeerRight.ViewScreen => Screen.AllowViewing,
        PeerRight.ControlInput => Screen.AllowControl,
        PeerRight.SecondMonitor => Screen.AllowViewing,
        PeerRight.PlaySound => Audio.ReceiveEnabled,
        PeerRight.CaptureSound => Audio.SendEnabled,
        PeerRight.Microphone => Audio.AcceptMicrophone,
        PeerRight.Clipboard => Clipboard.Enabled,
        PeerRight.TransferFiles => true,
        PeerRight.FetchLog => true,
        PeerRight.Console => Shell.AllowCommands,
        PeerRight.ElevatedConsole => Shell.AllowElevatedCommands,
        PeerRight.Update => true,
        PeerRight.Introduce => true,
        _ => false,
    };
}
