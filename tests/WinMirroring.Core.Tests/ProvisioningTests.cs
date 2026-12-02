using System.Text.Json;
using WinMirroring.Core.Settings;

namespace WinMirroring.Core.Tests;

/// <summary>
/// A device an installer set up before its first run: it comes up already paired with the named devices, with the
/// rights it should give them and quiet in the tray, and it never takes on the identity of the device the seed came
/// from. The seed is applied once and moved aside; applying again adds only what is missing.
/// </summary>
public sealed class ProvisioningTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "WinMirroring.ProvisionTests", Guid.NewGuid().ToString("N"));

    public ProvisioningTests() => Directory.CreateDirectory(_directory);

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

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private string WriteProvision(object seed)
    {
        var path = Path.Combine(_directory, "provision.json");
        File.WriteAllText(path, JsonSerializer.Serialize(seed, Json));
        return path;
    }

    [Fact]
    public void AFreshDeviceComesUpPairedWithRightsAndQuiet()
    {
        WriteProvision(new
        {
            quietMode = true,
            manualPeerAddresses = new[] { "100.100.1.1" },
            pairedPeers = new[]
            {
                new { id = "admin", name = "Admin", fingerprint = "AA:BB", permissions = new { rights = new Dictionary<string, bool> { ["Console"] = true } } },
            },
        });

        var store = new SettingsStore(_directory);
        var settings = store.Load();

        Assert.True(settings.QuietMode);
        Assert.Contains("100.100.1.1", settings.ManualPeerAddresses);
        Assert.NotNull(settings.FindPairedById("admin"));
        Assert.True(settings.IsAllowed("admin", PeerRight.Console)); // the granted right, above the off-by-default
        Assert.NotNull(store.Provisioned);
        Assert.Null(store.ProvisionError);
    }

    [Fact]
    public void TheSeededPeerWaitsForTheAdminToTrustBackInsteadOfBeingForgotten()
    {
        // A seeded pairing is one-sided: the administrator device has never paired back (it cannot know this
        // device's id before first run). The record must be marked AwaitingTheirTrust so that first contact with
        // the live administrator — who does not yet know us — keeps the record (NotTheirsYet) rather than deleting
        // it (Forgotten). The seed need not say so itself.
        WriteProvision(new
        {
            pairedPeers = new[] { new { id = "admin", name = "Admin", fingerprint = "AA:BB" } },
        });

        var settings = new SettingsStore(_directory).Load();

        var peer = settings.FindPairedById("admin");
        Assert.NotNull(peer);
        Assert.True(peer!.AwaitingTheirTrust);
    }

    [Fact]
    public void TheSeedNeverGivesTheDeviceSomeoneElsesIdentity()
    {
        // A whole settings.json copied from an admin device: its deviceId/thumbprint must be ignored.
        WriteProvision(new
        {
            deviceId = "ADMIN-ID",
            certificateThumbprint = "ADMINTHUMB",
            quietMode = true,
            pairedPeers = new[] { new { id = "peer", name = "Peer", fingerprint = "CC" } },
        });

        var settings = new SettingsStore(_directory).Load();

        Assert.NotEqual("ADMIN-ID", settings.DeviceId);
        Assert.NotEqual("ADMINTHUMB", settings.CertificateThumbprint);
        Assert.NotNull(settings.FindPairedById("peer"));
    }

    [Fact]
    public void TheSeedIsMovedAsideAndNotAppliedTwice()
    {
        WriteProvision(new { pairedPeers = new[] { new { id = "peer", name = "Peer", fingerprint = "CC" } } });

        var first = new SettingsStore(_directory).Load();
        Assert.NotNull(first.FindPairedById("peer"));
        Assert.False(File.Exists(Path.Combine(_directory, "provision.json")));
        Assert.Single(Directory.GetFiles(_directory, "provision.json.applied-*"));

        // The owner unpairs; a second start must not re-pair, because the seed is spent.
        first.PairedPeers.Clear();
        new SettingsStore(_directory).Save(first);
        var second = new SettingsStore(_directory).Load();
        Assert.Null(second.FindPairedById("peer"));
    }

    [Fact]
    public void AnExistingPairingIsLeftAsItIs()
    {
        var store = new SettingsStore(_directory);
        var settings = store.Load();
        settings.PairedPeers.Add(new PairedPeer { Id = "peer", Name = "Peer", Fingerprint = "REAL" });
        settings.FindPairedById("peer")!.Permissions.Set(PeerRight.Console, false); // owner's own choice
        store.Save(settings);

        // A seed names the same peer with a different fingerprint and a granted console — it must not overwrite.
        WriteProvision(new
        {
            pairedPeers = new[] { new { id = "peer", name = "Renamed", fingerprint = "SEED", permissions = new { rights = new Dictionary<string, bool> { ["Console"] = true } } } },
        });

        var reloaded = new SettingsStore(_directory).Load();
        var peer = reloaded.FindPairedById("peer")!;
        Assert.Equal("REAL", peer.Fingerprint);
        Assert.Equal("Peer", peer.Name);
        Assert.False(reloaded.IsAllowed("peer", PeerRight.Console)); // the owner's deny stood
    }

    [Fact]
    public void ABrokenSeedIsSetAsideAndTheDeviceStillStarts()
    {
        File.WriteAllText(Path.Combine(_directory, "provision.json"), "{ not valid json");

        var store = new SettingsStore(_directory);
        var settings = store.Load();

        Assert.NotNull(settings); // started anyway
        Assert.NotNull(store.ProvisionError);
        Assert.False(File.Exists(Path.Combine(_directory, "provision.json")));
        Assert.Single(Directory.GetFiles(_directory, "provision.json.invalid-*"));
    }
}
