namespace WinMirroring.Core.Settings;

/// <summary>
/// One thing another device may be allowed to do to this one. The owner here decides it per device, so a device
/// kept for looking after the others can be given the console and the rest while the family laptop is given only
/// the screen. What a device may do is settled on the side that would do the thing, not asked of the other side.
///
/// The order is the order the rights are shown in. New rights go at the end: the value is never stored (the name
/// is), so the numbers may move, but keeping them steady makes a diff easier to read.
/// </summary>
public enum PeerRight
{
    /// <summary>Watch this device's monitors, and the small pictures of them.</summary>
    ViewScreen,

    /// <summary>Move this device's mouse and type on it — through a shared-input edge or through a screen view.</summary>
    ControlInput,

    /// <summary>Have this device make a second monitor (a virtual display) and show it to the other.</summary>
    SecondMonitor,

    /// <summary>Play the other device's sound here.</summary>
    PlaySound,

    /// <summary>Take this device's sound and play it over there.</summary>
    CaptureSound,

    /// <summary>Send a microphone here to be played into a virtual cable.</summary>
    Microphone,

    /// <summary>Read and write this device's clipboard.</summary>
    Clipboard,

    /// <summary>Send files here to be opened, and read files this device offered.</summary>
    TransferFiles,

    /// <summary>Fetch this device's application log.</summary>
    FetchLog,

    /// <summary>Open a command console here (as the signed-in user).</summary>
    Console,

    /// <summary>Open an administrator console here. Needs <see cref="Console"/> as well.</summary>
    ElevatedConsole,

    /// <summary>Push a new build here and have this device install it.</summary>
    Update,

    /// <summary>Have this device trust a new device on this one's word, and pass such word on.</summary>
    Introduce,
}

/// <summary>
/// What a particular device is allowed to do here, where it differs from the default. A right not named follows
/// the default (the matching this-device setting, see <see cref="AppSettings.IsAllowed"/>), so an empty set is a
/// device treated exactly as before there were per-device rights at all. Stored by the right's name, not its
/// number, so the <see cref="PeerRight"/> order can change without rewriting what is saved.
/// </summary>
public sealed class PeerPermissions
{
    private Dictionary<string, bool> _rights = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The allow/deny each named right carries. Re-wrapped on set so it stays case-insensitive after a load too —
    /// the deserializer hands over a plain ordinal dictionary, and a config written by hand at install time may
    /// name a right in any case.
    /// </summary>
    public Dictionary<string, bool> Rights
    {
        get => _rights;
        set => _rights = new Dictionary<string, bool>(value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The explicit allow/deny for a right, or null to follow the default.</summary>
    public bool? Of(PeerRight right) => Rights.TryGetValue(right.ToString(), out var allowed) ? allowed : null;

    /// <summary>Sets a right to allow, deny, or (null) back to following the default.</summary>
    public void Set(PeerRight right, bool? allowed)
    {
        if (allowed is null)
        {
            Rights.Remove(right.ToString());
        }
        else
        {
            Rights[right.ToString()] = allowed.Value;
        }
    }

    public PeerPermissions Clone() => new() { Rights = new Dictionary<string, bool>(Rights, StringComparer.OrdinalIgnoreCase) };
}
