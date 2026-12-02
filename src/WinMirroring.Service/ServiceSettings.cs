using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;
using WinMirroring.Core.Identity;
using WinMirroring.Core.Protocol;
using WinMirroring.Secure;

namespace WinMirroring.Service;

/// <summary>
/// Everything the service goes by, all of it under HKLM where only administrators of the computer can write:
/// who may come in (from the MSI, and from group policy), the port, and the service's own certificate.
/// </summary>
internal static class ServiceSettings
{
    public const string Key = @"SOFTWARE\WinMirroring\Service";
    public const string PolicyKey = @"SOFTWARE\Policies\WinMirroring\Service";

    /// <summary>One port for every device, so that there is one firewall rule and the administrator's side need not be told it.</summary>
    public static int Port => SecureProtocol.DefaultPort;

    /// <summary>Read afresh every time: a certificate taken off the list stops counting at once.</summary>
    public static HashSet<string> Admins() => AdminList.Parse(new[] { PolicyKey, Key }.SelectMany(Values));

    public static bool IsTrusted(string fingerprint) => Admins().Contains(fingerprint);

    public static X509Certificate2 LoadOrCreateCertificate()
    {
        using var settings = Registry.LocalMachine.CreateSubKey(Key);
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);

        if (settings.GetValue("Thumbprint") is string thumbprint
            && store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false).FirstOrDefault(c => c.HasPrivateKey) is { } existing)
        {
            settings.SetValue("Fingerprint", CertificateFingerprint.Compute(existing));
            return existing;
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN=WinMirroring service {Environment.MachineName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement, critical: false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(ProtocolConstants.TlsTargetHost);
        request.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        using var ephemeral = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
        const string passphrase = "winmirroring-transient"; // carries the key into the store; never written to disk
        var created = X509CertificateLoader.LoadPkcs12(
            ephemeral.Export(X509ContentType.Pfx, passphrase),
            passphrase,
            X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.MachineKeySet); // and not exportable from there
        store.Add(created);
        settings.SetValue("Thumbprint", created.Thumbprint);
        settings.SetValue("Fingerprint", CertificateFingerprint.Compute(created));
        return created;
    }

    private static IEnumerable<string?> Values(string path)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path, writable: false);
        return key?.GetValue("Admins") switch
        {
            string[] many => many,
            string one => [one],
            _ => [],
        };
    }
}
