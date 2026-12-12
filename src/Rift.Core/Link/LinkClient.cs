using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Rift.Core.Operations;

namespace Rift.Core.Link;

/// <summary>
/// Active TLS session for 6-digit PIN pairing. Keeps the exact TLS channel open while the user enters the PIN.
/// </summary>
public sealed class PairingSession : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly string _host;
    private readonly int _port;
    private readonly PeerStore _peers;
    private readonly int _localListenPort;

    public string RemoteDeviceId { get; }
    public string RemoteDeviceName { get; }
    public string RemoteFingerprint { get; }

    internal PairingSession(
        TcpClient tcp, SslStream ssl, string host, int port,
        string remoteDeviceId, string remoteDeviceName, string remoteFingerprint,
        PeerStore peers, int localListenPort)
    {
        _tcp = tcp;
        _ssl = ssl;
        _host = host;
        _port = port;
        RemoteDeviceId = remoteDeviceId;
        RemoteDeviceName = remoteDeviceName;
        RemoteFingerprint = remoteFingerprint;
        _peers = peers;
        _localListenPort = localListenPort;
    }

    public async Task<(bool Ok, string? Error)> ConfirmPinAsync(string pin, CancellationToken ct = default)
    {
        await LinkFraming.WriteFrameAsync(_ssl, new LinkRequest("pair_confirm", Pin: pin, Offset: _localListenPort),
            LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
        var resp = await LinkFraming.ReadFrameAsync(_ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
        if (resp is null || !resp.Ok)
            return (false, resp?.Error ?? "Pairing failed");

        _peers.AddOrUpdate(new PairedPeer
        {
            DeviceId = RemoteDeviceId,
            Name = resp.DeviceName ?? RemoteDeviceName,
            CertFingerprint = RemoteFingerprint,
            LastHost = _host,
            LastPort = _port,
            PairedAtUtc = DateTime.UtcNow,
        });
        return (true, null);
    }

    public void Dispose()
    {
        _ssl.Dispose();
        _tcp.Dispose();
    }
}

/// <summary>
/// TLS TCP client for talking to paired Rift Link peers.
/// </summary>
public sealed class LinkClient
{
    private readonly LinkIdentity _identity;
    private readonly PeerStore _peers;
    private readonly Func<string> _deviceName;
    private readonly Func<int> _localListenPort;
    private readonly TimeSpan _connectTimeout;

    public LinkClient(
        LinkIdentity identity,
        PeerStore peers,
        Func<string> deviceName,
        Func<int> localListenPort,
        TimeSpan? connectTimeout = null)
    {
        _identity = identity;
        _peers = peers;
        _deviceName = deviceName;
        _localListenPort = localListenPort;
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5);
    }

    public async Task<PairingSession> StartPairingAsync(string host, int port, string? expectedFingerprint = null, CancellationToken ct = default)
    {
        var (tcp, ssl, serverFingerprint) = await ConnectAsync(host, port, expectedFingerprint, ct).ConfigureAwait(false);
        try
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("pair_request", DeviceId: _identity.DeviceId, DeviceName: _deviceName()),
                LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
            var resp = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            if (resp is null || !resp.Ok || string.IsNullOrWhiteSpace(resp.DeviceId))
                throw new IOException(resp?.Error ?? "Pairing request rejected");

            return new PairingSession(tcp, ssl, host, port, resp.DeviceId, resp.DeviceName ?? resp.DeviceId,
                serverFingerprint, _peers, _localListenPort());
        }
        catch
        {
            ssl.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<ShareSummary>> ListSharesAsync(PairedPeer peer, CancellationToken ct = default)
    {
        var resp = await SendSimpleAsync(peer, new LinkRequest("list_shares"), ct).ConfigureAwait(false);
        return resp.Shares ?? [];
    }

    public async Task<(IReadOnlyList<RemoteEntry> Entries, bool LiveUpdates)> ListDirAsync(
        PairedPeer peer, string shareId, string relPath, bool includeHidden = false, CancellationToken ct = default)
    {
        var resp = await SendSimpleAsync(peer, new LinkRequest("list_dir", ShareId: shareId, RelPath: relPath, IncludeHidden: includeHidden), ct)
            .ConfigureAwait(false);
        return (resp.Entries ?? [], resp.LiveUpdates);
    }

    public async Task<RemoteEntry?> StatAsync(PairedPeer peer, string shareId, string relPath, CancellationToken ct = default)
    {
        var (tcp, ssl, _) = await ConnectAsync(peer.LastHost, peer.LastPort, peer.CertFingerprint, ct).ConfigureAwait(false);
        using (tcp)
        using (ssl)
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("stat", ShareId: shareId, RelPath: relPath),
                LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
            var resp = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return resp is { Ok: true } ? resp.Entry : null;
        }
    }

    public async Task DownloadFileAsync(
        PairedPeer peer,
        string shareId,
        string relPath,
        string localDestination,
        Action<long>? onBytesCopied = null,
        PauseToken pause = default,
        CancellationToken ct = default)
    {
        var (tcp, ssl, _) = await ConnectAsync(peer.LastHost, peer.LastPort, peer.CertFingerprint, ct).ConfigureAwait(false);
        using (tcp)
        using (ssl)
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("download", ShareId: shareId, RelPath: relPath, Offset: 0),
                LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
            var resp = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            if (resp is null || !resp.Ok)
                throw new IOException(resp?.Error ?? "Download failed");

            var parent = Path.GetDirectoryName(localDestination);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            var temp = $"{localDestination}.{Guid.NewGuid():N}.rift.part";
            try
            {
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    LinkFraming.StreamChunkBytes, FileOptions.Asynchronous))
                {
                    await LinkFraming.CopyBytesAsync(ssl, fs, resp.Size, onBytesCopied, pause, ct).ConfigureAwait(false);
                }
                File.Move(temp, localDestination, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
                throw;
            }
        }
    }

    public async Task UploadFileAsync(
        PairedPeer peer,
        string shareId,
        string relPath,
        string localSource,
        bool overwrite,
        Action<long>? onBytesCopied = null,
        PauseToken pause = default,
        CancellationToken ct = default)
    {
        var info = new FileInfo(localSource);
        if (!info.Exists)
            throw new FileNotFoundException("Source file not found", localSource);

        var (tcp, ssl, _) = await ConnectAsync(peer.LastHost, peer.LastPort, peer.CertFingerprint, ct).ConfigureAwait(false);
        using (tcp)
        using (ssl)
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("upload", ShareId: shareId, RelPath: relPath,
                Size: info.Length, Overwrite: overwrite), LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);

            var ready = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            if (ready is null || !ready.Ok)
                throw new IOException(ready?.Error ?? "Upload rejected");

            using (var fs = new FileStream(localSource, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                LinkFraming.StreamChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await LinkFraming.CopyBytesAsync(fs, ssl, info.Length, onBytesCopied, pause, ct).ConfigureAwait(false);
            }

            var done = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            if (done is null || !done.Ok)
                throw new IOException(done?.Error ?? "Upload failed");
        }
    }

    public Task MkdirAsync(PairedPeer peer, string shareId, string relPath, CancellationToken ct = default) =>
        SendSimpleAsync(peer, new LinkRequest("mkdir", ShareId: shareId, RelPath: relPath), ct);

    public Task RenameAsync(PairedPeer peer, string shareId, string relPath, string newName, CancellationToken ct = default) =>
        SendSimpleAsync(peer, new LinkRequest("rename", ShareId: shareId, RelPath: relPath, NewName: newName), ct);

    public Task DeleteAsync(PairedPeer peer, string shareId, string relPath, CancellationToken ct = default) =>
        SendSimpleAsync(peer, new LinkRequest("delete", ShareId: shareId, RelPath: relPath), ct);

    /// <summary>Quick "Send to PC": streams files and folders directly into the peer's Inbox folder.</summary>
    public async Task<string> SendToInboxAsync(
        PairedPeer peer,
        IReadOnlyList<string> localSources,
        IProgress<TransferProgress>? progress = null,
        PauseToken pause = default,
        CancellationToken ct = default)
    {
        var files = new List<(string LocalPath, string RelPath, long Size)>();
        var dirs = new List<string>();
        var topNames = new List<string>();

        foreach (var src in localSources)
        {
            if (File.Exists(src))
            {
                var fi = new FileInfo(src);
                topNames.Add(fi.Name);
                files.Add((fi.FullName, fi.Name, fi.Length));
            }
            else if (Directory.Exists(src))
            {
                var rootName = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                topNames.Add(rootName);
                dirs.Add(rootName);
                foreach (var subDir in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
                {
                    var rel = $"{rootName}/{Path.GetRelativePath(src, subDir).Replace('\\', '/')}";
                    dirs.Add(rel);
                }
                foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
                {
                    var fi = new FileInfo(file);
                    var rel = $"{rootName}/{Path.GetRelativePath(src, file).Replace('\\', '/')}";
                    files.Add((fi.FullName, rel, fi.Length));
                }
            }
        }

        var totalBytes = files.Sum(f => f.Size);
        var (tcp, ssl, _) = await ConnectAsync(peer.LastHost, peer.LastPort, peer.CertFingerprint, ct).ConfigureAwait(false);
        using (tcp)
        using (ssl)
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("send_offer", Size: totalBytes,
                ItemCount: files.Count, FileNames: topNames.ToArray()), LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);

            var offerResp = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            if (offerResp is null || !offerResp.Ok)
                throw new IOException(offerResp?.Error ?? "Transfer declined");

            foreach (var dir in dirs)
            {
                ct.ThrowIfCancellationRequested();
                await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("send_mkdir", RelPath: dir),
                    LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
                var r = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                if (r is null || !r.Ok)
                    throw new IOException(r?.Error ?? "Failed to create inbox folder");
            }

            long bytesDone = 0;
            var itemsDone = 0;
            progress?.Report(new TransferProgress(0, totalBytes, 0, files.Count, null));

            foreach (var (localPath, relPath, size) in files)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(localPath);
                await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("send_file", RelPath: relPath, Size: size),
                    LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
                var ready = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                if (ready is null || !ready.Ok)
                    throw new IOException(ready?.Error ?? "Peer rejected file");

                using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    LinkFraming.StreamChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await LinkFraming.CopyBytesAsync(fs, ssl, size, delta =>
                    {
                        bytesDone += delta;
                        progress?.Report(new TransferProgress(bytesDone, totalBytes, itemsDone, files.Count, name));
                    }, pause, ct).ConfigureAwait(false);
                }

                var fileDone = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                if (fileDone is null || !fileDone.Ok)
                    throw new IOException(fileDone?.Error ?? "Peer failed to save file");

                itemsDone++;
                progress?.Report(new TransferProgress(bytesDone, totalBytes, itemsDone, files.Count, name));
            }

            await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("send_done"), LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
            return offerResp.InboxFolder ?? "";
        }
    }

    /// <summary>
    /// Subscribes to selective live-update push events for a remote folder.
    /// Returns immediately if the host has LiveUpdates disabled on that share.
    /// </summary>
    public async Task WatchDirAsync(PairedPeer peer, string shareId, string relPath, Action onChanged, CancellationToken ct)
    {
        var (tcp, ssl, _) = await ConnectAsync(peer.LastHost, peer.LastPort, peer.CertFingerprint, ct).ConfigureAwait(false);
        using (tcp)
        using (ssl)
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkRequest("watch", ShareId: shareId, RelPath: relPath),
                LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
            var resp = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            if (resp is null || !resp.Ok || !resp.LiveUpdates)
                return;

            while (!ct.IsCancellationRequested)
            {
                var ev = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkEvent, ct).ConfigureAwait(false);
                if (ev is null)
                    break;
                if (ev.Kind == "dir_changed")
                    onChanged();
            }
        }
    }

    private async Task<LinkResponse> SendSimpleAsync(PairedPeer peer, LinkRequest request, CancellationToken ct)
    {
        var (tcp, ssl, _) = await ConnectAsync(peer.LastHost, peer.LastPort, peer.CertFingerprint, ct).ConfigureAwait(false);
        using (tcp)
        using (ssl)
        {
            await LinkFraming.WriteFrameAsync(ssl, request, LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
            var resp = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            if (resp is null)
                throw new IOException("Empty response from peer");
            if (!resp.Ok)
                throw new IOException(resp.Error ?? "Remote operation failed");
            return resp;
        }
    }

    private async Task<(TcpClient Tcp, SslStream Ssl, string ServerFingerprint)> ConnectAsync(
        string host, int port, string? expectedFingerprint, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(_connectTimeout);
        try
        {
            await tcp.ConnectAsync(host, port, connectCts.Token).ConfigureAwait(false);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }

        string? serverFingerprint = null;
        var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            userCertificateValidationCallback: (_, cert, _, _) =>
            {
                if (cert is null)
                    return false;
                using var cert2 = new X509Certificate2(cert);
                serverFingerprint = LinkIdentity.ComputeFingerprint(cert2);
                if (!string.IsNullOrEmpty(expectedFingerprint))
                    return serverFingerprint.Equals(expectedFingerprint, StringComparison.OrdinalIgnoreCase);
                return true;
            });

        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "rift-link",
                ClientCertificates = new X509CertificateCollection { _identity.Certificate },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, connectCts.Token).ConfigureAwait(false);

            if (string.IsNullOrEmpty(serverFingerprint))
                throw new AuthenticationException("Server did not present a certificate.");

            return (tcp, ssl, serverFingerprint);
        }
        catch
        {
            ssl.Dispose();
            tcp.Dispose();
            throw;
        }
    }
}
