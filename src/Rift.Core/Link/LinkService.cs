using System.Collections.Concurrent;
using System.Net;

namespace Rift.Core.Link;

/// <summary>
/// Coordinates local Rift Link identity, peer store, UDP discovery, TLS host, and TLS client.
/// </summary>
public sealed class LinkService : IDisposable
{
    private readonly Func<LinkSettings> _getSettings;
    private readonly ConcurrentDictionary<string, string> _shareNames = new(StringComparer.OrdinalIgnoreCase);

    public LinkIdentity Identity { get; }
    public PeerStore Peers { get; }
    public LinkHost Host { get; }
    public LinkClient Client { get; }
    public LinkDiscovery Discovery { get; }

    public event Action? PeersChanged;

    public LinkService(
        Func<LinkSettings> getSettings,
        string? identityDir = null,
        string? peersFile = null,
        IPAddress? bindAddress = null,
        int discoveryPort = LinkDefaults.DiscoveryPort)
    {
        _getSettings = getSettings;
        Identity = LinkIdentity.LoadOrCreate(identityDir);
        Peers = new PeerStore(peersFile);
        Host = new LinkHost(Identity, Peers, getSettings, bindAddress);
        Client = new LinkClient(Identity, Peers, () => DeviceName, () => Host.ListeningPort);
        Discovery = new LinkDiscovery(Identity, () => DeviceName, () => Host.ListeningPort, discoveryPort);

        Peers.Changed += () => PeersChanged?.Invoke();
        Discovery.PeersChanged += OnDiscoveryChanged;
    }

    public string DeviceName
    {
        get
        {
            var configured = _getSettings().DeviceName;
            return string.IsNullOrWhiteSpace(configured) ? Environment.MachineName : configured;
        }
    }

    public bool IsRunning => Host.IsRunning;

    public void Start(bool startDiscovery = true)
    {
        var settings = _getSettings();
        Host.Start(settings.Port);
        if (startDiscovery)
            Discovery.Start();
        PeersChanged?.Invoke();
    }

    public void Stop()
    {
        Discovery.Stop();
        Host.Stop();
        PeersChanged?.Invoke();
    }

    /// <summary>Combined list of paired peers (online or offline) and newly discovered unpaired nearby PCs.</summary>
    public IReadOnlyList<PeerStatus> GetPeers()
    {
        var discovered = Discovery.OnlinePeers.ToDictionary(p => p.DeviceId, StringComparer.OrdinalIgnoreCase);
        var result = new List<PeerStatus>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var paired in Peers.All)
        {
            seen.Add(paired.DeviceId);
            if (discovered.TryGetValue(paired.DeviceId, out var online))
            {
                result.Add(new PeerStatus(paired.DeviceId, online.Name, online.Host, online.Port,
                    paired.CertFingerprint, IsPaired: true, IsOnline: true));
            }
            else
            {
                result.Add(new PeerStatus(paired.DeviceId, paired.Name, paired.LastHost, paired.LastPort,
                    paired.CertFingerprint, IsPaired: true, IsOnline: false));
            }
        }

        foreach (var nearby in discovered.Values)
        {
            if (seen.Contains(nearby.DeviceId))
                continue;
            result.Add(new PeerStatus(nearby.DeviceId, nearby.Name, nearby.Host, nearby.Port,
                nearby.CertFingerprint, IsPaired: false, IsOnline: true));
        }

        return result
            .OrderByDescending(p => p.IsPaired)
            .ThenByDescending(p => p.IsOnline)
            .ThenBy(p => p.Name, NaturalStringComparer.Instance)
            .ToList();
    }

    /// <summary>Resolves a paired peer with its latest discovered LAN address if online.</summary>
    public PairedPeer? ResolvePairedPeer(string deviceId)
    {
        var paired = Peers.FindById(deviceId);
        if (paired is null)
            return null;
        if (Discovery.Find(deviceId) is { } online)
        {
            return new PairedPeer
            {
                DeviceId = paired.DeviceId,
                Name = online.Name,
                CertFingerprint = paired.CertFingerprint,
                LastHost = online.Host,
                LastPort = online.Port,
                PairedAtUtc = paired.PairedAtUtc,
            };
        }
        return paired;
    }

    public string GetPeerDisplayName(string deviceId)
    {
        if (Discovery.Find(deviceId) is { } online)
            return online.Name;
        if (Peers.FindById(deviceId) is { } paired)
            return paired.Name;
        return deviceId;
    }

    public void RememberShareNames(string deviceId, IEnumerable<ShareSummary> shares)
    {
        foreach (var share in shares)
            _shareNames[$"{deviceId}/{share.Id}"] = share.Name;
    }

    public string GetShareDisplayName(string deviceId, string shareId) =>
        _shareNames.TryGetValue($"{deviceId}/{shareId}", out var name) ? name : shareId;

    private void OnDiscoveryChanged()
    {
        foreach (var peer in Discovery.OnlinePeers)
            Peers.UpdateEndpoint(peer.DeviceId, peer.Host, peer.Port, peer.Name);
        PeersChanged?.Invoke();
    }

    public void Dispose()
    {
        Stop();
        Discovery.Dispose();
        Host.Dispose();
        Identity.Dispose();
    }
}
