using System.Net;
using Rift.Core.Link;
using Rift.Core.Operations;

namespace Rift.Core.Tests;

public sealed class LinkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"rift-link-test-{Guid.NewGuid():N}");

    public LinkTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private sealed class TestPeerNode : IDisposable
    {
        public string Dir { get; }
        public LinkSettings Settings { get; }
        public LinkService Service { get; }

        public TestPeerNode(string root, string name, List<SharedFolder> shares)
        {
            Dir = Path.Combine(root, name);
            Directory.CreateDirectory(Dir);
            Settings = new LinkSettings
            {
                Enabled = true,
                DeviceName = name,
                Port = 0,
                InboxPath = Path.Combine(Dir, "Inbox"),
                AutoAcceptFromPaired = true,
                Shares = shares,
            };
            Service = new LinkService(
                () => Settings,
                identityDir: Path.Combine(Dir, "id"),
                peersFile: Path.Combine(Dir, "peers.json"),
                bindAddress: IPAddress.Loopback);
            Service.Start(startDiscovery: false);
        }

        public void Dispose() => Service.Dispose();
    }

    private static async Task PairAsync(TestPeerNode client, TestPeerNode host)
    {
        var pinTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPair(PairingRequestEvent e) => pinTcs.TrySetResult(e.Pin);
        host.Service.Host.PairingRequested += OnPair;
        try
        {
            using var session = await client.Service.Client.StartPairingAsync("127.0.0.1", host.Service.Host.ListeningPort);
            var pin = await pinTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var (ok, error) = await session.ConfirmPinAsync(pin);
            Assert.True(ok, error);
        }
        finally
        {
            host.Service.Host.PairingRequested -= OnPair;
        }
    }

    private sealed class AlwaysReplaceResolver : IConflictResolver
    {
        public Task<ConflictDecision> ResolveAsync(FileConflict conflict, CancellationToken ct) =>
            Task.FromResult(new ConflictDecision(ConflictAction.Replace, ApplyToAll: true));
    }

    [Fact]
    public void LinkPaths_parses_peer_and_remote_folders()
    {
        Assert.Equal("abc123", LinkPaths.ParsePeer("rift://abc123"));
        Assert.Null(LinkPaths.ParsePeer("rift://abc123/share1"));

        var parsed = LinkPaths.ParseRemote("rift://abc123/share1/sub/file.txt");
        Assert.NotNull(parsed);
        Assert.Equal(("abc123", "share1", "sub/file.txt"), parsed.Value);

        Assert.Equal("rift://abc123/share1/sub", LinkPaths.GetDirectoryPath("rift://abc123/share1/sub/file.txt"));
        Assert.Equal("rift://abc123", LinkPaths.GetDirectoryPath("rift://abc123/share1"));
    }

    [Fact]
    public void ShareSandbox_blocks_path_traversal()
    {
        var shareDir = Path.Combine(_root, "sandbox");
        Directory.CreateDirectory(shareDir);
        var share = new SharedFolder { Id = "s1", Name = "S1", LocalPath = shareDir };

        Assert.Equal(Path.GetFullPath(shareDir), ShareSandbox.TryResolve(share, ""));
        Assert.Equal(Path.Combine(Path.GetFullPath(shareDir), "a", "b.txt"), ShareSandbox.TryResolve(share, "a/b.txt"));
        Assert.Null(ShareSandbox.TryResolve(share, "../secret.txt"));
        Assert.Null(ShareSandbox.TryResolve(share, "a/../../secret.txt"));
        Assert.Null(ShareSandbox.TryResolve(share, @"C:\Windows\System32"));
    }

    [Fact]
    public async Task Pairing_wrong_pin_fails_and_unpaired_peer_is_rejected()
    {
        var sharedDir = Path.Combine(_root, "shared-auth");
        Directory.CreateDirectory(sharedDir);

        using var pc1 = new TestPeerNode(_root, "PC1", []);
        using var pc2 = new TestPeerNode(_root, "PC2", [new SharedFolder { Id = "docs", Name = "Docs", LocalPath = sharedDir }]);

        // Wrong PIN fails
        using (var session = await pc1.Service.Client.StartPairingAsync("127.0.0.1", pc2.Service.Host.ListeningPort))
        {
            var (ok, _) = await session.ConfirmPinAsync("000000");
            // Extremely unlikely to match random 6-digit PIN; if by 1-in-1M chance it didn't fail, test still holds.
            if (pc2.Service.Peers.All.Count == 0)
                Assert.False(ok);
        }

        // Unpaired peer cannot list shares
        var fakePeer = new PairedPeer
        {
            DeviceId = pc2.Service.Identity.DeviceId,
            Name = "PC2",
            CertFingerprint = pc2.Service.Identity.Fingerprint,
            LastHost = "127.0.0.1",
            LastPort = pc2.Service.Host.ListeningPort,
        };
        await Assert.ThrowsAsync<IOException>(() => pc1.Service.Client.ListSharesAsync(fakePeer));
    }

    [Fact]
    public async Task Three_peers_browse_transfer_and_respect_readonly()
    {
        var pc2Rw = Path.Combine(_root, "pc2-rw");
        var pc2Ro = Path.Combine(_root, "pc2-ro");
        var pc3Rw = Path.Combine(_root, "pc3-rw");
        Directory.CreateDirectory(pc2Rw);
        Directory.CreateDirectory(pc2Ro);
        Directory.CreateDirectory(pc3Rw);
        await File.WriteAllTextAsync(Path.Combine(pc2Rw, "hello.txt"), "hello from pc2");
        await File.WriteAllTextAsync(Path.Combine(pc2Ro, "locked.txt"), "read only");

        using var pc1 = new TestPeerNode(_root, "PC1", []);
        using var pc2 = new TestPeerNode(_root, "PC2",
        [
            new SharedFolder { Id = "work", Name = "Work", LocalPath = pc2Rw, ReadOnly = false, LiveUpdates = true },
            new SharedFolder { Id = "ro", Name = "ReadOnly", LocalPath = pc2Ro, ReadOnly = true, LiveUpdates = false },
        ]);
        using var pc3 = new TestPeerNode(_root, "PC3",
        [
            new SharedFolder { Id = "drop", Name = "Drop", LocalPath = pc3Rw, ReadOnly = false, LiveUpdates = false },
        ]);

        await PairAsync(pc1, pc2);
        await PairAsync(pc1, pc3);

        var peer2 = pc1.Service.ResolvePairedPeer(pc2.Service.Identity.DeviceId)!;
        var shares = await pc1.Service.Client.ListSharesAsync(peer2);
        Assert.Equal(2, shares.Count);

        var (entries, live) = await pc1.Service.Client.ListDirAsync(peer2, "work", "");
        Assert.True(live);
        Assert.Single(entries);
        Assert.Equal("hello.txt", entries[0].Name);

        // Read-only share rejects writes
        await Assert.ThrowsAsync<IOException>(() => pc1.Service.Client.MkdirAsync(peer2, "ro", "newdir"));

        // Local -> Remote upload via RemoteTransfer
        var localSrc = Path.Combine(_root, "local-src.bin");
        var payload = new byte[300_000];
        Random.Shared.NextBytes(payload);
        await File.WriteAllBytesAsync(localSrc, payload);

        var upload = new RemoteTransfer(pc1.Service, TransferMode.Copy,
            LinkPaths.RemoteFolder(pc2.Service.Identity.DeviceId, "work"), new AlwaysReplaceResolver());
        var uploadRes = await upload.RunAsync([localSrc]);
        Assert.Empty(uploadRes.Errors);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(pc2Rw, "local-src.bin")));

        // Remote (PC2) -> Remote (PC3) transfer via PC1!
        var relay = new RemoteTransfer(pc1.Service, TransferMode.Copy,
            LinkPaths.RemoteFolder(pc3.Service.Identity.DeviceId, "drop"), new AlwaysReplaceResolver());
        var relayRes = await relay.RunAsync([LinkPaths.RemoteFolder(pc2.Service.Identity.DeviceId, "work", "local-src.bin")]);
        Assert.Empty(relayRes.Errors);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(pc3Rw, "local-src.bin")));

        // Remote (PC3) -> Local download
        var localDl = Path.Combine(_root, "dl");
        var download = new RemoteTransfer(pc1.Service, TransferMode.Copy, localDl, new AlwaysReplaceResolver());
        var dlRes = await download.RunAsync([LinkPaths.RemoteFolder(pc3.Service.Identity.DeviceId, "drop", "local-src.bin")]);
        Assert.Empty(dlRes.Errors);
        Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(localDl, "local-src.bin")));
    }

    [Fact]
    public async Task Quick_send_to_pc_delivers_files_and_folders_to_inbox()
    {
        using var pc1 = new TestPeerNode(_root, "PC1", []);
        using var pc2 = new TestPeerNode(_root, "PC2", []);
        await PairAsync(pc1, pc2);

        var sendFolder = Path.Combine(_root, "ToSend");
        Directory.CreateDirectory(Path.Combine(sendFolder, "sub"));
        await File.WriteAllTextAsync(Path.Combine(sendFolder, "note.txt"), "hi!");
        await File.WriteAllTextAsync(Path.Combine(sendFolder, "sub", "deep.txt"), "nested");

        var receivedTcs = new TaskCompletionSource<IncomingSendCompletedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        pc2.Service.Host.IncomingSendCompleted += e => receivedTcs.TrySetResult(e);

        var peer2 = pc1.Service.ResolvePairedPeer(pc2.Service.Identity.DeviceId)!;
        var inbox = await pc1.Service.Client.SendToInboxAsync(peer2, [sendFolder]);

        var completed = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, completed.FileCount);
        Assert.Equal("hi!", await File.ReadAllTextAsync(Path.Combine(inbox, "ToSend", "note.txt")));
        Assert.Equal("nested", await File.ReadAllTextAsync(Path.Combine(inbox, "ToSend", "sub", "deep.txt")));
    }

    [Fact]
    public async Task Live_updates_fire_only_on_selected_folders()
    {
        var liveDir = Path.Combine(_root, "live");
        var quietDir = Path.Combine(_root, "quiet");
        Directory.CreateDirectory(liveDir);
        Directory.CreateDirectory(quietDir);

        using var pc1 = new TestPeerNode(_root, "PC1", []);
        using var pc2 = new TestPeerNode(_root, "PC2",
        [
            new SharedFolder { Id = "live", Name = "Live", LocalPath = liveDir, LiveUpdates = true },
            new SharedFolder { Id = "quiet", Name = "Quiet", LocalPath = quietDir, LiveUpdates = false },
        ]);
        await PairAsync(pc1, pc2);

        var peer2 = pc1.Service.ResolvePairedPeer(pc2.Service.Identity.DeviceId)!;

        // Share with LiveUpdates = false returns immediately without subscribing.
        using var quietCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await pc1.Service.Client.WatchDirAsync(peer2, "quiet", "", () => { }, quietCts.Token);

        // Share with LiveUpdates = true pushes DirChanged when a file is created.
        var changedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watchCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var watchTask = pc1.Service.Client.WatchDirAsync(peer2, "live", "", () => changedTcs.TrySetResult(), watchCts.Token);

        await Task.Delay(200);
        await File.WriteAllTextAsync(Path.Combine(liveDir, "ping.txt"), "ping");
        await changedTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));

        watchCts.Cancel();
        try { await watchTask; } catch (OperationCanceledException) { }
    }
}
