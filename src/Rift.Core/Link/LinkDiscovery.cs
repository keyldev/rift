using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Rift.Core.Link;

/// <summary>
/// UDP broadcast LAN discovery. Announces this Rift instance and tracks nearby Rift PCs.
/// </summary>
public sealed class LinkDiscovery : IDisposable
{
    private readonly LinkIdentity _identity;
    private readonly Func<string> _deviceName;
    private readonly Func<int> _tcpPort;
    private readonly int _discoveryPort;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DiscoveredPeer> _peers = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private UdpClient? _listener;
    private Task? _listenTask;
    private Task? _announceTask;

    public static TimeSpan AnnounceInterval { get; set; } = TimeSpan.FromSeconds(3);
    public static TimeSpan PeerTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public event Action? PeersChanged;

    public LinkDiscovery(LinkIdentity identity, Func<string> deviceName, Func<int> tcpPort, int discoveryPort = LinkDefaults.DiscoveryPort)
    {
        _identity = identity;
        _deviceName = deviceName;
        _tcpPort = tcpPort;
        _discoveryPort = discoveryPort;
    }

    public IReadOnlyList<DiscoveredPeer> OnlinePeers
    {
        get
        {
            lock (_lock)
                return _peers.Values.OrderBy(p => p.Name, NaturalStringComparer.Instance).ToList();
        }
    }

    public DiscoveredPeer? Find(string deviceId)
    {
        lock (_lock)
            return _peers.GetValueOrDefault(deviceId);
    }

    public void Start()
    {
        if (_cts is not null)
            return;

        _cts = new CancellationTokenSource();
        try
        {
            var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.EnableBroadcast = true;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
            _listener = udp;
        }
        catch (SocketException ex)
        {
            Log.Error("LinkDiscovery failed to bind UDP port", ex);
            _cts.Dispose();
            _cts = null;
            return;
        }

        var ct = _cts.Token;
        _listenTask = Task.Run(() => ListenLoopAsync(ct), CancellationToken.None);
        _announceTask = Task.Run(() => AnnounceLoopAsync(ct), CancellationToken.None);
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null)
            return;
        cts.Cancel();
        try { _listener?.Dispose(); } catch { /* shutting down */ }
        _listener = null;
        cts.Dispose();
        lock (_lock)
            _peers.Clear();
        PeersChanged?.Invoke();
    }

    public void Dispose() => Stop();

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { } udp)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                var beacon = JsonSerializer.Deserialize(result.Buffer, LinkJson.Default.DiscoveryBeacon);
                if (beacon is null || beacon.ProtocolVersion != LinkDefaults.ProtocolVersion)
                    continue;
                if (string.IsNullOrWhiteSpace(beacon.DeviceId) ||
                    beacon.DeviceId.Equals(_identity.DeviceId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (beacon.Kind == "probe")
                {
                    await SendBeaconAsync("announce", new IPEndPoint(result.RemoteEndPoint.Address, _discoveryPort), ct).ConfigureAwait(false);
                    continue;
                }

                if (beacon.Kind != "announce" || beacon.TcpPort <= 0)
                    continue;

                var host = result.RemoteEndPoint.Address.ToString();
                var peer = new DiscoveredPeer(beacon.DeviceId, beacon.Name, host, beacon.TcpPort, beacon.CertFingerprint, DateTime.UtcNow);
                var changed = false;
                lock (_lock)
                {
                    if (!_peers.TryGetValue(peer.DeviceId, out var prev) ||
                        prev.Name != peer.Name || prev.Host != peer.Host || prev.Port != peer.Port || prev.CertFingerprint != peer.CertFingerprint)
                    {
                        changed = true;
                    }
                    _peers[peer.DeviceId] = peer;
                }
                if (changed)
                    PeersChanged?.Invoke();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or JsonException)
            {
                if (ct.IsCancellationRequested)
                    break;
            }
        }
    }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        var broadcast = new IPEndPoint(IPAddress.Broadcast, _discoveryPort);
        await SendBeaconAsync("probe", broadcast, ct).ConfigureAwait(false);
        await SendBeaconAsync("announce", broadcast, ct).ConfigureAwait(false);

        using var timer = new PeriodicTimer(AnnounceInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await SendBeaconAsync("announce", broadcast, ct).ConfigureAwait(false);
                PruneStale();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task SendBeaconAsync(string kind, IPEndPoint target, CancellationToken ct)
    {
        if (_listener is not { } udp)
            return;
        var port = _tcpPort();
        if (port <= 0)
            return;
        try
        {
            var beacon = new DiscoveryBeacon(kind, _identity.DeviceId, _deviceName(), port, _identity.Fingerprint, LinkDefaults.ProtocolVersion);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(beacon, LinkJson.Default.DiscoveryBeacon);
            await udp.SendAsync(bytes, target, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Network interface temporarily unavailable or shutting down.
        }
    }

    private void PruneStale()
    {
        var cutoff = DateTime.UtcNow - PeerTimeout;
        var removed = false;
        lock (_lock)
        {
            var stale = _peers.Where(kv => kv.Value.LastSeenUtc < cutoff).Select(kv => kv.Key).ToList();
            foreach (var key in stale)
            {
                _peers.Remove(key);
                removed = true;
            }
        }
        if (removed)
            PeersChanged?.Invoke();
    }
}
