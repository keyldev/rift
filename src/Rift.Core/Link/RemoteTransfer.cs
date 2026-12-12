using Rift.Core.Localization;
using Rift.Core.Operations;

namespace Rift.Core.Link;

/// <summary>
/// Copies or moves files and folders across LAN peers (Local ↔ Remote or Remote ↔ Remote)
/// using the same progress, pause, cancel, and conflict contracts as <see cref="FileTransfer"/>.
/// </summary>
public sealed class RemoteTransfer(
    LinkService link,
    TransferMode mode,
    string destinationDirectory,
    IConflictResolver resolver,
    IProgress<TransferProgress>? progress = null,
    PauseToken pause = default,
    CancellationToken ct = default)
{
    private readonly List<OperationError> _errors = [];
    private readonly List<string> _targets = [];
    private ConflictAction? _always;
    private long _bytesDone;
    private long _bytesTotal;
    private int _itemsDone;
    private int _itemsTotal;
    private long _lastReport;

    public int ReportIntervalMs { get; init; } = 100;

    public async Task<TransferResult> RunAsync(IReadOnlyList<string> sources)
    {
        var canceled = false;
        var destIsRemote = LinkPaths.IsLinkPath(destinationDirectory);

        try
        {
            var destRemote = destIsRemote ? LinkPaths.ParseRemote(destinationDirectory) : null;
            PairedPeer? destPeer = null;
            if (destIsRemote)
            {
                if (destRemote is null || (destPeer = link.ResolvePairedPeer(destRemote.Value.DeviceId)) is null)
                {
                    _errors.Add(new OperationError(destinationDirectory, Strings.ErrorFolderNotFound));
                    return Result(false);
                }
            }
            else
            {
                Directory.CreateDirectory(destinationDirectory);
            }

            // Build transfer plan and total byte count.
            var items = new List<TransferItem>();
            foreach (var source in sources.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (LinkPaths.IsLinkPath(source))
                {
                    await PlanRemoteSourceAsync(source, items).ConfigureAwait(false);
                }
                else
                {
                    PlanLocalSource(source, items);
                }
            }

            _itemsTotal = items.Count(i => !i.IsDirectory);
            _bytesTotal = items.Sum(i => i.Size);
            Report(null, force: true);

            // Execute transfers.
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                await pause.WaitWhilePausedAsync(ct).ConfigureAwait(false);

                try
                {
                    if (destIsRemote)
                    {
                        await ExecuteToRemoteAsync(item, destPeer!, destRemote!.Value.ShareId, destRemote.Value.RelPath).ConfigureAwait(false);
                    }
                    else
                    {
                        await ExecuteToLocalAsync(item, destinationDirectory).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _errors.Add(new OperationError(item.SourcePath, ex.Message));
                }
            }

            // For Move mode: delete successfully transferred top-level sources when there were no errors.
            if (mode == TransferMode.Move && _errors.Count == 0)
            {
                foreach (var source in sources)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (LinkPaths.ParseRemote(source) is { } r && link.ResolvePairedPeer(r.DeviceId) is { } peer)
                            await link.Client.DeleteAsync(peer, r.ShareId, r.RelPath, ct).ConfigureAwait(false);
                        else if (Directory.Exists(source))
                            Directory.Delete(source, recursive: true);
                        else if (File.Exists(source))
                            File.Delete(source);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _errors.Add(new OperationError(source, ex.Message));
                    }
                }
            }

            Report(null, force: true);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }

        return Result(canceled);
    }

    private async Task PlanRemoteSourceAsync(string source, List<TransferItem> items)
    {
        if (LinkPaths.ParseRemote(source) is not { } parsed || link.ResolvePairedPeer(parsed.DeviceId) is not { } peer)
        {
            _errors.Add(new OperationError(source, Strings.ErrorFolderNotFound));
            return;
        }

        var stat = await link.Client.StatAsync(peer, parsed.ShareId, parsed.RelPath, ct).ConfigureAwait(false);
        if (stat is null)
        {
            _errors.Add(new OperationError(source, Strings.ErrorFolderNotFound));
            return;
        }

        if (!stat.IsDirectory)
        {
            items.Add(new TransferItem(source, stat.Name, IsRemote: true, IsDirectory: false, stat.Size ?? 0, peer, parsed.ShareId, parsed.RelPath, TopLevel: true));
            return;
        }

        items.Add(new TransferItem(source, stat.Name, IsRemote: true, IsDirectory: true, 0, peer, parsed.ShareId, parsed.RelPath, TopLevel: true));
        await WalkRemoteDirAsync(peer, parsed.ShareId, parsed.RelPath, stat.Name, items).ConfigureAwait(false);
    }

    private async Task WalkRemoteDirAsync(PairedPeer peer, string shareId, string remoteRel, string relToDest, List<TransferItem> items)
    {
        var (entries, _) = await link.Client.ListDirAsync(peer, shareId, remoteRel, includeHidden: true, ct).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var childRelToDest = $"{relToDest}/{entry.Name}";
            var fullRemote = LinkPaths.RemoteFolder(peer.DeviceId, shareId, entry.RelPath);
            items.Add(new TransferItem(fullRemote, childRelToDest, IsRemote: true, entry.IsDirectory, entry.Size ?? 0, peer, shareId, entry.RelPath, TopLevel: false));
            if (entry.IsDirectory)
                await WalkRemoteDirAsync(peer, shareId, entry.RelPath, childRelToDest, items).ConfigureAwait(false);
        }
    }

    private void PlanLocalSource(string source, List<TransferItem> items)
    {
        if (File.Exists(source))
        {
            var fi = new FileInfo(source);
            items.Add(new TransferItem(fi.FullName, fi.Name, IsRemote: false, IsDirectory: false, fi.Length, null, null, null, TopLevel: true));
            return;
        }
        if (Directory.Exists(source))
        {
            var rootName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            items.Add(new TransferItem(source, rootName, IsRemote: false, IsDirectory: true, 0, null, null, null, TopLevel: true));
            foreach (var subDir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                var rel = $"{rootName}/{Path.GetRelativePath(source, subDir).Replace('\\', '/')}";
                items.Add(new TransferItem(subDir, rel, IsRemote: false, IsDirectory: true, 0, null, null, null, TopLevel: false));
            }
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var fi = new FileInfo(file);
                var rel = $"{rootName}/{Path.GetRelativePath(source, file).Replace('\\', '/')}";
                items.Add(new TransferItem(fi.FullName, rel, IsRemote: false, IsDirectory: false, fi.Length, null, null, null, TopLevel: false));
            }
            return;
        }
        _errors.Add(new OperationError(source, Strings.ErrorFolderNotFound));
    }

    private async Task ExecuteToRemoteAsync(TransferItem item, PairedPeer destPeer, string destShareId, string destBaseRel)
    {
        var targetRel = string.IsNullOrEmpty(destBaseRel) ? item.RelToDest : $"{destBaseRel}/{item.RelToDest}";
        var targetLinkPath = LinkPaths.RemoteFolder(destPeer.DeviceId, destShareId, targetRel);

        if (item.IsDirectory)
        {
            await link.Client.MkdirAsync(destPeer, destShareId, targetRel, ct).ConfigureAwait(false);
            if (item.TopLevel)
                _targets.Add(targetLinkPath);
            return;
        }

        var existing = await link.Client.StatAsync(destPeer, destShareId, targetRel, ct).ConfigureAwait(false);
        var overwrite = false;
        if (existing is not null)
        {
            var action = await ResolveConflictAsync(item.SourcePath, targetLinkPath, item.Size, existing.Size ?? 0).ConfigureAwait(false);
            if (action == ConflictAction.Cancel)
                throw new OperationCanceledException(ct);
            if (action == ConflictAction.Skip)
            {
                _bytesDone += item.Size;
                _itemsDone++;
                Report(Path.GetFileName(item.RelToDest), force: false);
                return;
            }
            if (action == ConflictAction.KeepBoth)
            {
                targetRel = await UniqueRemoteRelAsync(destPeer, destShareId, targetRel).ConfigureAwait(false);
                targetLinkPath = LinkPaths.RemoteFolder(destPeer.DeviceId, destShareId, targetRel);
            }
            else
            {
                overwrite = true;
            }
        }

        var displayName = Path.GetFileName(item.RelToDest);
        if (!item.IsRemote)
        {
            await link.Client.UploadFileAsync(destPeer, destShareId, targetRel, item.SourcePath, overwrite,
                delta => { _bytesDone += delta; Report(displayName, force: false); }, pause, ct).ConfigureAwait(false);
        }
        else
        {
            // Remote -> Remote: stream via temporary file locally.
            var temp = Path.Combine(Path.GetTempPath(), $"rift-relay-{Guid.NewGuid():N}.tmp");
            try
            {
                await link.Client.DownloadFileAsync(item.SourcePeer!, item.SourceShareId!, item.SourceRelPath!, temp,
                    delta => { _bytesDone += delta / 2; Report(displayName, force: false); }, pause, ct).ConfigureAwait(false);
                await link.Client.UploadFileAsync(destPeer, destShareId, targetRel, temp, overwrite,
                    delta => { _bytesDone += delta / 2; Report(displayName, force: false); }, pause, ct).ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
            }
        }

        _itemsDone++;
        if (item.TopLevel)
            _targets.Add(targetLinkPath);
        Report(displayName, force: false);
    }

    private async Task ExecuteToLocalAsync(TransferItem item, string localDestDir)
    {
        var targetLocal = Path.Combine(localDestDir, item.RelToDest.Replace('/', Path.DirectorySeparatorChar));
        if (item.IsDirectory)
        {
            Directory.CreateDirectory(targetLocal);
            if (item.TopLevel)
                _targets.Add(targetLocal);
            return;
        }

        if (File.Exists(targetLocal))
        {
            var destSize = new FileInfo(targetLocal).Length;
            var action = await ResolveConflictAsync(item.SourcePath, targetLocal, item.Size, destSize).ConfigureAwait(false);
            if (action == ConflictAction.Cancel)
                throw new OperationCanceledException(ct);
            if (action == ConflictAction.Skip)
            {
                _bytesDone += item.Size;
                _itemsDone++;
                Report(Path.GetFileName(targetLocal), force: false);
                return;
            }
            if (action == ConflictAction.KeepBoth)
                targetLocal = UniqueLocalPath(targetLocal);
        }

        var displayName = Path.GetFileName(targetLocal);
        await link.Client.DownloadFileAsync(item.SourcePeer!, item.SourceShareId!, item.SourceRelPath!, targetLocal,
            delta => { _bytesDone += delta; Report(displayName, force: false); }, pause, ct).ConfigureAwait(false);

        _itemsDone++;
        if (item.TopLevel)
            _targets.Add(targetLocal);
        Report(displayName, force: false);
    }

    private async Task<ConflictAction> ResolveConflictAsync(string source, string dest, long srcSize, long dstSize)
    {
        if (_always is { } remembered)
            return remembered;
        var choice = await resolver.ResolveAsync(new FileConflict(source, dest, srcSize, DateTime.Now, dstSize, DateTime.Now), ct)
            .ConfigureAwait(false);
        if (choice.ApplyToAll && choice.Action != ConflictAction.Cancel)
            _always = choice.Action;
        return choice.Action;
    }

    private async Task<string> UniqueRemoteRelAsync(PairedPeer peer, string shareId, string targetRel)
    {
        var slash = targetRel.LastIndexOf('/');
        var dir = slash >= 0 ? targetRel[..slash] : "";
        var fileName = slash >= 0 ? targetRel[(slash + 1)..] : targetRel;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = string.IsNullOrEmpty(dir) ? $"{stem} ({i}){ext}" : $"{dir}/{stem} ({i}){ext}";
            if (await link.Client.StatAsync(peer, shareId, candidate, ct).ConfigureAwait(false) is null)
                return candidate;
        }
        return $"{targetRel}.{Guid.NewGuid():N}";
    }

    private static string UniqueLocalPath(string path)
    {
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

    private void Report(string? currentName, bool force)
    {
        if (progress is null)
            return;
        var now = Environment.TickCount64;
        if (!force && now - _lastReport < ReportIntervalMs)
            return;
        _lastReport = now;
        progress.Report(new TransferProgress(_bytesDone, _bytesTotal, _itemsDone, _itemsTotal, currentName));
    }

    private TransferResult Result(bool canceled) => new()
    {
        Journal = new OperationJournal(),
        Errors = _errors,
        Targets = _targets,
        Canceled = canceled,
    };

    private sealed record TransferItem(
        string SourcePath,
        string RelToDest,
        bool IsRemote,
        bool IsDirectory,
        long Size,
        PairedPeer? SourcePeer,
        string? SourceShareId,
        string? SourceRelPath,
        bool TopLevel);
}
