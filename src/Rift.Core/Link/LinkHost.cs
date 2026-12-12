using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Rift.Core.Link;

public sealed record PairingRequestEvent(string DeviceId, string DeviceName, string CertFingerprint, string Pin);

public sealed record IncomingSendEvent(string FromDeviceId, string FromName, IReadOnlyList<string> FileNames, long TotalBytes);

public sealed record IncomingSendCompletedEvent(string FromName, string InboxFolder, int FileCount);

/// <summary>
/// TLS TCP server for Rift Link. Serves shared folders, file transfers, Send-to-PC Inbox drops,
/// PIN pairing, and selective live-update <see cref="FolderWatcher"/> subscriptions.
/// </summary>
public sealed class LinkHost : IDisposable
{
    private readonly LinkIdentity _identity;
    private readonly PeerStore _peers;
    private readonly Func<LinkSettings> _getSettings;
    private readonly IPAddress _bindAddress;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;

    /// <summary>Raised when a nearby PC initiates pairing; the UI displays the 6-digit PIN.</summary>
    public event Action<PairingRequestEvent>? PairingRequested;

    /// <summary>Optional confirmation callback when AutoAcceptFromPaired is false.</summary>
    public Func<IncomingSendEvent, Task<bool>>? ConfirmIncomingSend { get; set; }

    /// <summary>Raised after an incoming Quick Send completes into the Inbox folder.</summary>
    public event Action<IncomingSendCompletedEvent>? IncomingSendCompleted;

    public int ListeningPort { get; private set; }
    public bool IsRunning => _listener is not null;

    public LinkHost(LinkIdentity identity, PeerStore peers, Func<LinkSettings> getSettings, IPAddress? bindAddress = null)
    {
        _identity = identity;
        _peers = peers;
        _getSettings = getSettings;
        _bindAddress = bindAddress ?? IPAddress.Any;
    }

    public int Start(int preferredPort = LinkDefaults.TcpPort)
    {
        if (_listener is not null)
            return ListeningPort;

        TcpListener listener;
        try
        {
            listener = new TcpListener(_bindAddress, preferredPort);
            listener.Start();
        }
        catch (SocketException) when (preferredPort != 0)
        {
            listener = new TcpListener(_bindAddress, 0);
            listener.Start();
        }

        _listener = listener;
        ListeningPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _acceptTask = Task.Run(() => AcceptLoopAsync(listener, ct), CancellationToken.None);
        return ListeningPort;
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        var listener = Interlocked.Exchange(ref _listener, null);
        ListeningPort = 0;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
        try { listener?.Stop(); } catch { /* shutting down */ }
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        using (tcp)
        {
            tcp.NoDelay = true;
            var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
            string? clientFingerprint = null;

            using var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (_, cert, _, _) =>
                {
                    if (cert is null)
                        return false;
                    using var cert2 = new X509Certificate2(cert);
                    clientFingerprint = LinkIdentity.ComputeFingerprint(cert2);
                    return true;
                });

            try
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _identity.Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, ct).ConfigureAwait(false);

                if (string.IsNullOrEmpty(clientFingerprint))
                    return;

                var req = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
                if (req is null)
                    return;

                if (req.Op == "pair_request")
                {
                    await HandlePairingAsync(ssl, req, clientFingerprint, remoteIp, ct).ConfigureAwait(false);
                    return;
                }

                // Every other operation requires a paired peer certificate.
                var peer = _peers.FindByFingerprint(clientFingerprint);
                if (peer is null)
                {
                    await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Unauthorized peer"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                    return;
                }

                switch (req.Op)
                {
                    case "list_shares":
                        await HandleListSharesAsync(ssl, ct).ConfigureAwait(false);
                        break;
                    case "list_dir":
                        await HandleListDirAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    case "stat":
                        await HandleStatAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    case "download":
                        await HandleDownloadAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    case "upload":
                        await HandleUploadAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    case "mkdir":
                        await HandleMkdirAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    case "rename":
                        await HandleRenameAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    case "delete":
                        await HandleDeleteAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    case "send_offer":
                        await HandleSendOfferAsync(ssl, req, peer, ct).ConfigureAwait(false);
                        break;
                    case "watch":
                        await HandleWatchAsync(ssl, req, ct).ConfigureAwait(false);
                        break;
                    default:
                        await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, $"Unknown op: {req.Op}"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
            {
                // Client disconnected or TLS handshake failed.
            }
        }
    }

    private async Task HandlePairingAsync(SslStream ssl, LinkRequest req, string clientFingerprint, string remoteIp, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.DeviceId))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Missing device id"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }

        var pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var peerName = string.IsNullOrWhiteSpace(req.DeviceName) ? req.DeviceId : req.DeviceName;
        PairingRequested?.Invoke(new PairingRequestEvent(req.DeviceId, peerName, clientFingerprint, pin));

        var settings = _getSettings();
        await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, DeviceId: _identity.DeviceId, DeviceName: settings.DeviceName),
            LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);

        using var pinCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pinCts.CancelAfter(TimeSpan.FromSeconds(60));

        var confirm = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkRequest, pinCts.Token).ConfigureAwait(false);
        if (confirm is null || confirm.Op != "pair_confirm" || string.IsNullOrEmpty(confirm.Pin))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Pairing canceled"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(pin);
        var actualBytes = Encoding.UTF8.GetBytes(confirm.Pin.Trim());
        if (expectedBytes.Length != actualBytes.Length || !CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Invalid PIN"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }

        _peers.AddOrUpdate(new PairedPeer
        {
            DeviceId = req.DeviceId,
            Name = peerName,
            CertFingerprint = clientFingerprint,
            LastHost = remoteIp,
            LastPort = confirm.Offset > 0 ? (int)confirm.Offset : LinkDefaults.TcpPort,
            PairedAtUtc = DateTime.UtcNow,
        });

        await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, DeviceId: _identity.DeviceId, DeviceName: settings.DeviceName),
            LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
    }

    private Task HandleListSharesAsync(SslStream ssl, CancellationToken ct)
    {
        var shares = _getSettings().Shares
            .Where(s => !string.IsNullOrWhiteSpace(s.LocalPath) && Directory.Exists(s.LocalPath))
            .Select(s => new ShareSummary(s.Id, string.IsNullOrWhiteSpace(s.Name) ? PathCrumbs.Title(s.LocalPath) : s.Name, s.ReadOnly, s.LiveUpdates))
            .ToArray();
        return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, Shares: shares), LinkJson.Default.LinkResponse, ct);
    }

    private Task HandleListDirAsync(SslStream ssl, LinkRequest req, CancellationToken ct)
    {
        if (!TryResolveSharePath(req.ShareId, req.RelPath, out var share, out var fullPath, out var error))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, error), LinkJson.Default.LinkResponse, ct);

        if (!Directory.Exists(fullPath))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Folder not found"), LinkJson.Default.LinkResponse, ct);

        try
        {
            var baseRel = LinkPaths.NormalizeRelPath(req.RelPath);
            var entries = DirectoryReader.Read(fullPath, req.IncludeHidden, ct)
                .Select(e => RemoteEntry.From(e, string.IsNullOrEmpty(baseRel) ? e.Name : $"{baseRel}/{e.Name}"))
                .ToArray();
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, Entries: entries, LiveUpdates: share!.LiveUpdates),
                LinkJson.Default.LinkResponse, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, ex.Message), LinkJson.Default.LinkResponse, ct);
        }
    }

    private Task HandleStatAsync(SslStream ssl, LinkRequest req, CancellationToken ct)
    {
        if (!TryResolveSharePath(req.ShareId, req.RelPath, out _, out var fullPath, out var error))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, error), LinkJson.Default.LinkResponse, ct);

        var rel = LinkPaths.NormalizeRelPath(req.RelPath);
        if (File.Exists(fullPath))
        {
            var entry = RemoteEntry.From(FileEntry.From(new FileInfo(fullPath)), rel);
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, Entry: entry), LinkJson.Default.LinkResponse, ct);
        }
        if (Directory.Exists(fullPath))
        {
            var entry = RemoteEntry.From(FileEntry.From(new DirectoryInfo(fullPath)), rel);
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, Entry: entry), LinkJson.Default.LinkResponse, ct);
        }
        return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Not found"), LinkJson.Default.LinkResponse, ct);
    }

    private async Task HandleDownloadAsync(SslStream ssl, LinkRequest req, CancellationToken ct)
    {
        if (!TryResolveSharePath(req.ShareId, req.RelPath, out _, out var fullPath, out var error))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, error), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }
        if (!File.Exists(fullPath))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "File not found"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                LinkFraming.StreamChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var offset = Math.Clamp(req.Offset, 0, fs.Length);
            fs.Position = offset;
            var remaining = fs.Length - offset;
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, Size: remaining), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            await LinkFraming.CopyBytesAsync(fs, ssl, remaining, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Stream may already be partially written; caller will observe disconnect/error.
            Log.Error("LinkHost download error", ex);
        }
    }

    private async Task HandleUploadAsync(SslStream ssl, LinkRequest req, CancellationToken ct)
    {
        if (!TryResolveSharePath(req.ShareId, req.RelPath, out var share, out var fullPath, out var error))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, error), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }
        if (share!.ReadOnly)
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Share is read-only"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }
        if (!req.Overwrite && (File.Exists(fullPath) || Directory.Exists(fullPath)))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "File already exists"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }
        if (req.Size < 0)
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Invalid file size"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.rift.part";
        await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                LinkFraming.StreamChunkBytes, FileOptions.Asynchronous))
            {
                await LinkFraming.CopyBytesAsync(ssl, fs, req.Size, ct: ct).ConfigureAwait(false);
            }
            File.Move(tempPath, fullPath, overwrite: req.Overwrite);
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
            if (ex is not OperationCanceledException)
                Log.Error("LinkHost upload error", ex);
        }
    }

    private Task HandleMkdirAsync(SslStream ssl, LinkRequest req, CancellationToken ct)
    {
        if (!TryResolveSharePath(req.ShareId, req.RelPath, out var share, out var fullPath, out var error))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, error), LinkJson.Default.LinkResponse, ct);
        if (share!.ReadOnly)
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Share is read-only"), LinkJson.Default.LinkResponse, ct);
        try
        {
            Directory.CreateDirectory(fullPath);
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true), LinkJson.Default.LinkResponse, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, ex.Message), LinkJson.Default.LinkResponse, ct);
        }
    }

    private Task HandleRenameAsync(SslStream ssl, LinkRequest req, CancellationToken ct)
    {
        if (!TryResolveSharePath(req.ShareId, req.RelPath, out var share, out var fullPath, out var error))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, error), LinkJson.Default.LinkResponse, ct);
        if (share!.ReadOnly)
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Share is read-only"), LinkJson.Default.LinkResponse, ct);
        if (!ShareSandbox.IsValidSingleName(req.NewName))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Invalid name"), LinkJson.Default.LinkResponse, ct);

        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Cannot rename share root"), LinkJson.Default.LinkResponse, ct);

        var target = Path.Combine(parent, req.NewName!);
        try
        {
            if (Directory.Exists(fullPath))
                Directory.Move(fullPath, target);
            else if (File.Exists(fullPath))
                File.Move(fullPath, target);
            else
                return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Not found"), LinkJson.Default.LinkResponse, ct);

            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true), LinkJson.Default.LinkResponse, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, ex.Message), LinkJson.Default.LinkResponse, ct);
        }
    }

    private Task HandleDeleteAsync(SslStream ssl, LinkRequest req, CancellationToken ct)
    {
        if (!TryResolveSharePath(req.ShareId, req.RelPath, out var share, out var fullPath, out var error))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, error), LinkJson.Default.LinkResponse, ct);
        if (share!.ReadOnly)
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Share is read-only"), LinkJson.Default.LinkResponse, ct);
        if (string.IsNullOrEmpty(LinkPaths.NormalizeRelPath(req.RelPath)))
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Cannot delete share root"), LinkJson.Default.LinkResponse, ct);

        try
        {
            if (Directory.Exists(fullPath))
                Directory.Delete(fullPath, recursive: true);
            else if (File.Exists(fullPath))
                File.Delete(fullPath);
            else
                return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Not found"), LinkJson.Default.LinkResponse, ct);

            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true), LinkJson.Default.LinkResponse, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, ex.Message), LinkJson.Default.LinkResponse, ct);
        }
    }

    private async Task HandleSendOfferAsync(SslStream ssl, LinkRequest req, PairedPeer peer, CancellationToken ct)
    {
        var settings = _getSettings();
        var names = req.FileNames ?? [];
        if (!settings.AutoAcceptFromPaired && ConfirmIncomingSend is not null)
        {
            var accepted = await ConfirmIncomingSend(new IncomingSendEvent(peer.DeviceId, peer.Name, names, req.Size)).ConfigureAwait(false);
            if (!accepted)
            {
                await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Declined by recipient"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                return;
            }
        }

        var inbox = string.IsNullOrWhiteSpace(settings.InboxPath) ? LinkDefaults.DefaultInboxPath() : settings.InboxPath;
        Directory.CreateDirectory(inbox);
        var inboxShare = new SharedFolder { Id = "inbox", Name = "Inbox", LocalPath = inbox, ReadOnly = false };

        await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, InboxFolder: inbox), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);

        var receivedCount = 0;
        while (!ct.IsCancellationRequested)
        {
            var fileReq = await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkRequest, ct).ConfigureAwait(false);
            if (fileReq is null || fileReq.Op == "send_done")
                break;

            if (fileReq.Op == "send_mkdir")
            {
                var dirPath = ShareSandbox.TryResolve(inboxShare, fileReq.RelPath);
                if (dirPath is not null)
                    Directory.CreateDirectory(dirPath);
                await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(dirPath is not null), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                continue;
            }

            if (fileReq.Op != "send_file" || fileReq.Size < 0)
            {
                await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Invalid send frame"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                return;
            }

            var targetPath = ShareSandbox.TryResolve(inboxShare, fileReq.RelPath);
            if (targetPath is null)
            {
                await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Invalid path"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
                return;
            }

            targetPath = UniqueInboxPath(targetPath);
            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            var tempPath = $"{targetPath}.{Guid.NewGuid():N}.rift.part";
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    LinkFraming.StreamChunkBytes, FileOptions.Asynchronous))
                {
                    await LinkFraming.CopyBytesAsync(ssl, fs, fileReq.Size, ct: ct).ConfigureAwait(false);
                }
                File.Move(tempPath, targetPath, overwrite: false);
                receivedCount++;
                await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
                throw;
            }
        }

        if (receivedCount > 0)
            IncomingSendCompleted?.Invoke(new IncomingSendCompletedEvent(peer.Name, inbox, receivedCount));
    }

    private async Task HandleWatchAsync(SslStream ssl, LinkRequest req, CancellationToken ct)
    {
        if (!TryResolveSharePath(req.ShareId, req.RelPath, out var share, out var fullPath, out var error))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, error), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }
        if (!share!.LiveUpdates)
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Live updates disabled for this share", LiveUpdates: false),
                LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }
        if (!Directory.Exists(fullPath))
        {
            await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(false, "Folder not found"), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);
            return;
        }

        await LinkFraming.WriteFrameAsync(ssl, new LinkResponse(true, LiveUpdates: true), LinkJson.Default.LinkResponse, ct).ConfigureAwait(false);

        var rel = LinkPaths.NormalizeRelPath(req.RelPath);
        using var watcher = new FolderWatcher(fullPath);
        using var signal = new SemaphoreSlim(0, 1);
        watcher.Changed += () =>
        {
            if (signal.CurrentCount == 0)
                signal.Release();
        };

        // Keep reading for disconnect/unwatch in parallel with pushing DirChanged events.
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var disconnectTask = Task.Run(async () =>
        {
            try
            {
                await LinkFraming.ReadFrameAsync(ssl, LinkJson.Default.LinkRequest, watchCts.Token).ConfigureAwait(false);
            }
            catch { /* disconnected */ }
            finally
            {
                watchCts.Cancel();
            }
        }, CancellationToken.None);

        try
        {
            while (!watchCts.IsCancellationRequested)
            {
                await signal.WaitAsync(watchCts.Token).ConfigureAwait(false);
                var ev = new LinkEvent("dir_changed", share.Id, rel);
                await LinkFraming.WriteFrameAsync(ssl, ev, LinkJson.Default.LinkEvent, watchCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Watch ended cleanly.
        }
        finally
        {
            watchCts.Cancel();
            await disconnectTask.ConfigureAwait(false);
        }
    }

    private bool TryResolveSharePath(string? shareId, string? relPath, out SharedFolder? share, out string fullPath, out string? error)
    {
        share = null;
        fullPath = "";
        error = null;
        if (string.IsNullOrWhiteSpace(shareId))
        {
            error = "Missing share id";
            return false;
        }
        share = _getSettings().Shares.FirstOrDefault(s => s.Id.Equals(shareId, StringComparison.OrdinalIgnoreCase));
        if (share is null)
        {
            error = "Share not found";
            return false;
        }
        var resolved = ShareSandbox.TryResolve(share, relPath);
        if (resolved is null)
        {
            error = "Access denied";
            return false;
        }
        fullPath = resolved;
        return true;
    }

    private static string UniqueInboxPath(string path)
    {
        if (!File.Exists(path))
            return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
        return Path.Combine(dir, $"{stem}-{Guid.NewGuid():N}{ext}");
    }
}
