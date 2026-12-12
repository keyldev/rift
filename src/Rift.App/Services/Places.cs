using Rift.Core;
using Rift.Core.Link;
using Rift.Core.Localization;
using System.Runtime.Versioning;
using Rift.Shell;

namespace Rift.App.Services;

/// <summary>Listings for the places that aren't folders: Network, a server's shares, Libraries, one library, LAN peers.</summary>
public static class Places
{
    [SupportedOSPlatform("windows")]
    private static readonly Lazy<StaWorker> Worker = new(() => new StaWorker("Rift network"));

    public static Task<IReadOnlyList<FileEntry>> ReadAsync(string path, bool includeHidden, CancellationToken ct) =>
        Locations.KindOf(path) switch
        {
            LocationKind.Peer => ReadPeerAsync(path, ct),
            LocationKind.RemoteFolder => ReadRemoteFolderAsync(path, includeHidden, ct),
            _ => OperatingSystem.IsWindows() ? ReadWindowsAsync(path, includeHidden, ct) : Task.FromResult<IReadOnlyList<FileEntry>>([]),
        };

    private static async Task<IReadOnlyList<FileEntry>> ReadPeerAsync(string path, CancellationToken ct)
    {
        var deviceId = LinkPaths.ParsePeer(path);
        if (deviceId is null || AppLink.Service.ResolvePairedPeer(deviceId) is not { } peer)
            throw new IOException("Peer is not paired or offline.");

        var shares = await AppLink.Service.Client.ListSharesAsync(peer, ct).ConfigureAwait(false);
        AppLink.Service.RememberShareNames(deviceId, shares);
        return shares.Select(s => Place(
            s.Name,
            LinkPaths.RemoteFolder(deviceId, s.Id),
            Strings.KindShare,
            s.ReadOnly ? "Read-only" : (s.LiveUpdates ? "Live" : ""))).ToList();
    }

    private static async Task<IReadOnlyList<FileEntry>> ReadRemoteFolderAsync(string path, bool includeHidden, CancellationToken ct)
    {
        if (LinkPaths.ParseRemote(path) is not { } parsed || AppLink.Service.ResolvePairedPeer(parsed.DeviceId) is not { } peer)
            throw new IOException("Peer is not paired or offline.");

        var (entries, _) = await AppLink.Service.Client.ListDirAsync(peer, parsed.ShareId, parsed.RelPath, includeHidden, ct)
            .ConfigureAwait(false);
        return entries.Select(e => e.ToFileEntry(parsed.DeviceId, parsed.ShareId)).ToList();
    }

    [SupportedOSPlatform("windows")]
    private static Task<IReadOnlyList<FileEntry>> ReadWindowsAsync(string path, bool includeHidden, CancellationToken ct)
    {
        return Locations.KindOf(path) switch
        {
            // Shell enumeration of the network wants an STA thread.
            LocationKind.Network => Worker.Value.Invoke(() => (IReadOnlyList<FileEntry>)ShellPlaces.Computers()
                .Select(c => Place(c.Name, c.Path, Strings.KindComputer)).ToList()),
            LocationKind.Server => Task.Run(() => (IReadOnlyList<FileEntry>)ShellPlaces.Shares(path)
                .Select(s => Place(s.Name, s.Path, Strings.KindShare, s.Comment)).ToList(), ct),
            LocationKind.Libraries => Task.Run(() => (IReadOnlyList<FileEntry>)ReadLibraries()
                .Select(l => Place(l.Name, Locations.Library(l.Name, l.File), Strings.KindLibrary, Strings.LibraryFolders(l.Folders.Count)))
                .ToList(), ct),
            LocationKind.Library => Task.Run(() => Load(path) is { } library ? Libraries.ReadContents(library, includeHidden) : [], ct),
            LocationKind.Tag => Task.Run(() => ReadTag(Locations.ParseTag(path)!.Value.Id), ct),
            _ => Task.FromResult<IReadOnlyList<FileEntry>>([]),
        };
    }

    /// <summary>Everything with the tag that still exists; where it lives shows in the Location column.</summary>
    private static IReadOnlyList<FileEntry> ReadTag(string id)
    {
        var entries = new List<FileEntry>();
        foreach (var path in AppSettings.Tags.PathsWith(id))
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.Exists)
                entries.Add(FileEntry.From(info) with { TypeNote = Path.GetDirectoryName(path) });
        }
        return entries;
    }

    /// <summary>The real folders behind a library tab, to watch for changes.</summary>
    public static IReadOnlyList<string> LibraryFolders(string path) =>
        Load(path)?.Folders.Where(Directory.Exists).ToList() ?? [];

    private static FileEntry Place(string name, string path, string type, string? note = null) =>
        new(name, path, true, null, default, FileKind.Folder, false, FileAttributes.Directory, DateNote: note ?? "", TypeNote: type);

    private static IEnumerable<LibraryInfo> ReadLibraries()
    {
        if (!OperatingSystem.IsWindows() || ShellPlaces.KnownFolderPath(ShellPlaces.LibrariesFolder) is not { } folder || !Directory.Exists(folder))
            return [];
        return Directory.EnumerateFiles(folder, "*.library-ms").Select(Parse).OfType<LibraryInfo>().OrderBy(l => l.Name, NaturalStringComparer.Instance);
    }

    private static LibraryInfo? Load(string path) => Locations.ParseLibrary(path) is { } library ? Parse(library.File) : null;

    private static LibraryInfo? Parse(string file)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            return Libraries.Parse(file, File.ReadAllText(file), ShellPlaces.KnownFolderPath, ShellPlaces.IndirectString);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
