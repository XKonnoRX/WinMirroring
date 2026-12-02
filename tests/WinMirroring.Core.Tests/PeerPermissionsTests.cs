using WinMirroring.Core.Settings;

namespace WinMirroring.Core.Tests;

/// <summary>
/// Per-device rights: a paired device with nothing set behaves exactly as before (the this-device setting decides),
/// a device can be told no where the default says yes, and — the point of it for an administered device — told yes
/// where the default says no. The owner's answers survive a save and reload.
/// </summary>
public sealed class PeerPermissionsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "WinMirroring.PermissionTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static AppSettings WithPeer(out PairedPeer peer)
    {
        var settings = new AppSettings();
        peer = new PairedPeer { Id = "peer-1", Name = "Tablet", Fingerprint = "AB" };
        settings.PairedPeers.Add(peer);
        return settings;
    }

    [Fact]
    public void ADeviceWithNothingSetFollowsEveryDefault()
    {
        var settings = WithPeer(out _);

        // What the this-device settings ship as (viewing/control/clipboard/audio on, console off).
        Assert.True(settings.IsAllowed("peer-1", PeerRight.ViewScreen));
        Assert.True(settings.IsAllowed("peer-1", PeerRight.ControlInput));
        Assert.True(settings.IsAllowed("peer-1", PeerRight.Clipboard));
        Assert.True(settings.IsAllowed("peer-1", PeerRight.PlaySound));
        Assert.False(settings.IsAllowed("peer-1", PeerRight.Console));
        Assert.False(settings.IsAllowed("peer-1", PeerRight.ElevatedConsole));
    }

    [Fact]
    public void ADenyOverridesADefaultThatWouldAllow()
    {
        var settings = WithPeer(out var peer);
        peer.Permissions.Set(PeerRight.ControlInput, false);

        Assert.False(settings.IsAllowed("peer-1", PeerRight.ControlInput));
        // Other rights are untouched by one being set.
        Assert.True(settings.IsAllowed("peer-1", PeerRight.ViewScreen));
    }

    [Fact]
    public void AnAllowGrantsARightTheDefaultWithholds()
    {
        var settings = WithPeer(out var peer);
        Assert.False(settings.IsAllowed("peer-1", PeerRight.Console));

        peer.Permissions.Set(PeerRight.Console, true);
        Assert.True(settings.IsAllowed("peer-1", PeerRight.Console));
    }

    [Fact]
    public void ClearingAnOverrideGoesBackToTheDefault()
    {
        var settings = WithPeer(out var peer);
        peer.Permissions.Set(PeerRight.ViewScreen, false);
        Assert.False(settings.IsAllowed("peer-1", PeerRight.ViewScreen));

        peer.Permissions.Set(PeerRight.ViewScreen, null);
        Assert.Null(peer.Permissions.Of(PeerRight.ViewScreen));
        Assert.True(settings.IsAllowed("peer-1", PeerRight.ViewScreen));
    }

    [Fact]
    public void TheThisDeviceSettingMovesOnlyDevicesWithoutTheirOwnAnswer()
    {
        var settings = WithPeer(out var peer);
        peer.Permissions.Set(PeerRight.ControlInput, true); // this device may control whatever the switch says

        settings.Screen.AllowControl = false; // nobody else may

        Assert.False(settings.IsAllowed("other", PeerRight.ControlInput)); // follows the switch
        Assert.True(settings.IsAllowed("peer-1", PeerRight.ControlInput)); // keeps its own yes
    }

    [Fact]
    public void AnUnknownDeviceFallsBackToTheDefault()
    {
        var settings = WithPeer(out _);

        Assert.True(settings.IsAllowed("stranger", PeerRight.ViewScreen));
        Assert.False(settings.IsAllowed("stranger", PeerRight.Console));
    }

    [Fact]
    public void RightsAreKeptCaseInsensitivelyAndSurviveASaveAndReload()
    {
        var store = new SettingsStore(_directory);
        var settings = store.Load();
        settings.PairedPeers.Add(new PairedPeer { Id = "peer-1", Name = "Tablet", Fingerprint = "AB" });
        settings.FindPairedById("peer-1")!.Permissions.Set(PeerRight.Console, true);
        settings.FindPairedById("peer-1")!.Permissions.Set(PeerRight.ControlInput, false);
        store.Save(settings);

        var loaded = new SettingsStore(_directory).Load();
        Assert.True(loaded.IsAllowed("peer-1", PeerRight.Console));
        Assert.False(loaded.IsAllowed("peer-1", PeerRight.ControlInput));
        // The dictionary is case-insensitive, so a right asked for differently still lands on the stored answer.
        Assert.True(loaded.FindPairedById("peer-1")!.Permissions.Rights.ContainsKey("console"));
    }
}
