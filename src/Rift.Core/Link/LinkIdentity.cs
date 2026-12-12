using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Rift.Core.Link;

/// <summary>
/// Persistent LAN identity: a device id + self-signed ECDSA P-256 TLS certificate.
/// Saved in <c>%AppData%\Rift\link\identity.json</c> (or a custom directory for tests).
/// </summary>
public sealed class LinkIdentity : IDisposable
{
    public string DeviceId { get; }
    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }

    private LinkIdentity(string deviceId, X509Certificate2 certificate)
    {
        DeviceId = deviceId;
        Certificate = certificate;
        Fingerprint = ComputeFingerprint(certificate);
    }

    public static string DefaultDirectory => Path.Combine(SessionStore.Folder, "link");

    public static LinkIdentity LoadOrCreate(string? directory = null)
    {
        var dir = directory ?? DefaultDirectory;
        var file = Path.Combine(dir, "identity.json");

        if (File.Exists(file))
        {
            try
            {
                var saved = JsonSerializer.Deserialize(File.ReadAllText(file), LinkJson.Default.IdentityFile);
                if (saved is not null && !string.IsNullOrWhiteSpace(saved.DeviceId) &&
                    !string.IsNullOrWhiteSpace(saved.CertPem) && !string.IsNullOrWhiteSpace(saved.KeyPem))
                {
                    var loaded = LoadForTls(saved.CertPem, saved.KeyPem);
                    if (loaded.NotAfter > DateTime.UtcNow.AddDays(30))
                        return new LinkIdentity(saved.DeviceId, loaded);
                    loaded.Dispose();
                }
            }
            catch (Exception ex) when (ex is IOException or CryptographicException or JsonException)
            {
                // Regenerate below if damaged.
            }
        }

        var deviceId = Guid.NewGuid().ToString("N")[..12];
        var (certPem, keyPem, cert) = GenerateSelfSigned(deviceId);
        Directory.CreateDirectory(dir);
        var temp = file + ".tmp";
        var payload = new IdentityFile(deviceId, certPem, keyPem);
        File.WriteAllText(temp, JsonSerializer.Serialize(payload, LinkJson.Default.IdentityFile));
        File.Move(temp, file, overwrite: true);
        return new LinkIdentity(deviceId, cert);
    }

    public static string ComputeFingerprint(X509Certificate2 cert) =>
        Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));

    private static (string CertPem, string KeyPem, X509Certificate2 Cert) GenerateSelfSigned(string deviceId)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=rift-{deviceId}", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature, critical: false));
        var now = DateTimeOffset.UtcNow;
        using var created = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        var certPem = created.ExportCertificatePem();
        var keyPem = ecdsa.ExportPkcs8PrivateKeyPem();
        var tlsCert = LoadForTls(certPem, keyPem);
        return (certPem, keyPem, tlsCert);
    }

    /// <summary>
    /// On Windows, Schannel requires a PKCS#12-backed CNG key handle for <see cref="System.Net.Security.SslStream"/>;
    /// ephemeral PEM certs fail during TLS handshake unless re-loaded via PKCS#12.
    /// </summary>
    private static X509Certificate2 LoadForTls(string certPem, string keyPem)
    {
        using var ephemeral = X509Certificate2.CreateFromPem(certPem, keyPem);
        var pfx = ephemeral.Export(X509ContentType.Pkcs12);
        return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.Exportable);
    }

    public void Dispose() => Certificate.Dispose();
}

/// <summary>Thread-safe store of paired LAN peers saved to <c>link-peers.json</c>.</summary>
public sealed class PeerStore
{
    private readonly string _file;
    private readonly Lock _lock = new();
    private readonly List<PairedPeer> _peers;

    public event Action? Changed;

    public PeerStore(string? file = null)
    {
        _file = file ?? Path.Combine(LinkIdentity.DefaultDirectory, "link-peers.json");
        _peers = JsonFile.Read(_file, LinkJson.Default.ListPairedPeer) ?? [];
    }

    public IReadOnlyList<PairedPeer> All
    {
        get { lock (_lock) return _peers.ToList(); }
    }

    public PairedPeer? FindById(string deviceId)
    {
        lock (_lock)
            return _peers.FirstOrDefault(p => p.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
    }

    public PairedPeer? FindByFingerprint(string fingerprint)
    {
        lock (_lock)
            return _peers.FirstOrDefault(p => p.CertFingerprint.Equals(fingerprint, StringComparison.OrdinalIgnoreCase));
    }

    public void AddOrUpdate(PairedPeer peer)
    {
        lock (_lock)
        {
            var existing = _peers.FindIndex(p => p.DeviceId.Equals(peer.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
                _peers[existing] = peer;
            else
                _peers.Add(peer);
            SaveLocked();
        }
        Changed?.Invoke();
    }

    public void UpdateEndpoint(string deviceId, string host, int port, string? name = null)
    {
        var changed = false;
        lock (_lock)
        {
            var peer = _peers.FirstOrDefault(p => p.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase));
            if (peer is null)
                return;
            if (peer.LastHost != host || peer.LastPort != port || (!string.IsNullOrWhiteSpace(name) && peer.Name != name))
            {
                peer.LastHost = host;
                peer.LastPort = port;
                if (!string.IsNullOrWhiteSpace(name))
                    peer.Name = name;
                SaveLocked();
                changed = true;
            }
        }
        if (changed)
            Changed?.Invoke();
    }

    public bool Remove(string deviceId)
    {
        bool removed;
        lock (_lock)
        {
            removed = _peers.RemoveAll(p => p.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
                SaveLocked();
        }
        if (removed)
            Changed?.Invoke();
        return removed;
    }

    private void SaveLocked() => JsonFile.Write(_file, _peers, LinkJson.Default.ListPairedPeer);
}
