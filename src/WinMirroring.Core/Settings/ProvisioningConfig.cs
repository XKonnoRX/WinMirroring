namespace WinMirroring.Core.Settings;

/// <summary>
/// What an installer may put in place for a device before it is first run, so a device looked after from afar comes
/// up already paired with the right devices, with the rights it should give them, and (for network administration)
/// quiet in the tray. Dropped as <c>provision.json</c> in the data directory; <see cref="SettingsStore.Load"/>
/// applies it once and moves it aside.
///
/// Only these three things are read, never the device's own identity: a seed may be a whole <c>settings.json</c>
/// copied from an already-paired administrator device, and its <c>deviceId</c>, certificate and the rest are simply
/// ignored — so no two devices end up sharing one identity. Applying is additive and safe to repeat: a peer already
/// paired here is left as it is, so a device provisioned a second time is not reset.
/// </summary>
public sealed class ProvisioningConfig
{
    /// <summary>Devices to pair with: each needs an id and the certificate fingerprint it is known by (and may carry per-device rights in <see cref="PairedPeer.Permissions"/>).</summary>
    public List<PairedPeer>? PairedPeers { get; set; }

    /// <summary>Whether to start quiet (tray only). Null leaves the setting as it is.</summary>
    public bool? QuietMode { get; set; }

    /// <summary>Addresses to probe for devices that are only reachable over a VPN or by name.</summary>
    public List<string>? ManualPeerAddresses { get; set; }

    /// <summary>
    /// Folds this into <paramref name="settings"/> and returns a short line per thing actually changed (empty when
    /// everything was already as asked). A peer whose id is already paired here is left untouched, so an existing
    /// pairing — and whatever rights the owner has since set on it — is never overwritten.
    /// </summary>
    public List<string> Apply(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var done = new List<string>();

        foreach (var peer in PairedPeers ?? [])
        {
            if (string.IsNullOrEmpty(peer.Id) || settings.FindPairedById(peer.Id) is not null)
            {
                continue;
            }

            // A seeded pairing is always one-sided: the administrator device cannot know this device's identity
            // before its first run, so it has not paired back yet. Mark the record AwaitingTheirTrust, exactly as a
            // device trusted on another's word is, so that the first contact with the (live) administrator — who does
            // not yet know us — is read as NotTheirsYet and the record is kept, not Forgotten and deleted. The flag
            // clears itself on the first Ready session, once the administrator confirms this device. See
            // PeerSessionManager.ForgetIfTheyHaveForgottenUs and docs/features/01-core.md.
            peer.AwaitingTheirTrust = true;

            settings.PairedPeers.Add(peer);
            done.Add($"paired with {(string.IsNullOrEmpty(peer.Name) ? peer.Id : peer.Name)}");
        }

        if (QuietMode is { } quiet && settings.QuietMode != quiet)
        {
            settings.QuietMode = quiet;
            done.Add(quiet ? "quiet mode on" : "quiet mode off");
        }

        foreach (var address in ManualPeerAddresses ?? [])
        {
            if (!string.IsNullOrWhiteSpace(address) && !settings.ManualPeerAddresses.Contains(address, StringComparer.OrdinalIgnoreCase))
            {
                settings.ManualPeerAddresses.Add(address);
                done.Add($"address {address}");
            }
        }

        return done;
    }
}
