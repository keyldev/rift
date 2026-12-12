using System.Collections.ObjectModel;
using System.Diagnostics;
using System.ComponentModel;
using Avalonia.Threading;
using Rift.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rift.Core;
using Rift.Core.Link;
using Rift.Core.Localization;
using Rift.Core.Operations;
using Rift.Shell;

namespace Rift.App.ViewModels;

public sealed record CrumbItem(string Label, string Path, bool HasSeparator);

public enum ViewMode
{
    Details,
    Tiles,
    Thumbnails,
}

public enum SortState
{
    None,
    Ascending,
    Descending,
}

public partial class TabViewModel : ViewModelBase, IDisposable
{
    private readonly NavigationHistory _history;
    private CancellationTokenSource? _loading;
    private readonly List<FolderWatcher> _watchers = [];
    private CancellationTokenSource? _remoteWatch;
    /// <summary>In the Recycle Bin view: what each row stands for, by its $R path.</summary>
    private Dictionary<string, RecycledItem> _recycled = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The folder whose listing is on screen; reloading it edits the list instead of replacing it.</summary>
    private string? _loadedPath;
    /// <summary>Everything the last read returned; sorting and filtering are views over it, no disk access.</summary>
    private IReadOnlyList<FileEntry> _entries = [];
    /// <summary>
    /// <see cref="_entries"/> in the current sort order. Kept so a filter keystroke or a reload doesn't sort
    /// 100,000 names on the UI thread again; loads and header clicks sort in the background and leave it here.
    /// </summary>
    private SortedView? _sorted;
    /// <summary>More rows than this sort off the UI thread when a column header is clicked.</summary>
    private const int SortInBackground = 2000;
    /// <summary>A reload or a filter that adds or removes more rows than this builds a new list instead of editing it.</summary>
    private const int MaxListEdits = 2000;
    /// <summary>A folder that takes longer than this to read shows the busy bar and an empty list meanwhile.</summary>
    private static readonly TimeSpan SlowLoad = TimeSpan.FromMilliseconds(150);
    /// <summary>Bumped whenever the watched folders change, so watchers still being set up for an old folder are dropped.</summary>
    private int _watchGeneration;

    private sealed record SortedView(IReadOnlyList<FileEntry> From, SortColumn Column, bool Descending, List<FileEntry> Entries)
    {
        public static SortedView Of(IReadOnlyList<FileEntry> entries, SortColumn column, bool descending) =>
            new(entries, column, descending, FileSorter.Sort(entries, column, descending));
    }
    /// <summary>A change on disk arrived while the user was renaming; reload once they're done.</summary>
    private bool _reloadAfterRename;

    public TabViewModel(string path)
    {
        _history = new NavigationHistory(path);
        ViewOptions.Current.PropertyChanged += OnViewOptionsChanged;
        AppSettings.Tags.Changed += OnTagsChanged;
        AppSettings.Changed += OnTagsChanged;
        _ = LoadAsync(path);
    }

    public void Dispose()
    {
        ViewOptions.Current.PropertyChanged -= OnViewOptionsChanged;
        AppSettings.Tags.Changed -= OnTagsChanged;
        AppSettings.Changed -= OnTagsChanged;
        _loading?.Cancel();
        StopWatching();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Crumbs), nameof(DisplayPath), nameof(Location), nameof(IsFileSystem),
        nameof(IsRemote), nameof(CanReceiveFiles), nameof(IsRecycleBin), nameof(IsSearch), nameof(CanEditItems),
        nameof(IsPlaceList), nameof(DateColumn), nameof(TypeColumn), nameof(SearchRoot))]
    private string _path = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Notice))]
    private string? _error;

    [ObservableProperty] private string _status = "";

    public string Title => Locations.Title(Path);
    public string DisplayPath => Locations.IsVirtual(Path) ? Title : Path;
    public IReadOnlyList<CrumbItem> Crumbs =>
        Locations.Crumbs(Path).Select((c, i) => new CrumbItem(c.Label, c.Path, i > 0)).ToList();

    public LocationKind Location => Locations.KindOf(Path);
    /// <summary>A real folder on local disk or UNC share.</summary>
    public bool IsFileSystem => Location == LocationKind.Folder;
    /// <summary>A folder on a paired LAN peer (<c>rift://peer/share/...</c>).</summary>
    public bool IsRemote => Location == LocationKind.RemoteFolder;
    /// <summary>Files can be copied or moved into this tab (local folder or remote LAN share folder).</summary>
    public bool CanReceiveFiles => Location is LocationKind.Folder or LocationKind.RemoteFolder;
    public bool IsRecycleBin => Location == LocationKind.RecycleBin;
    public bool IsSearch => Location == LocationKind.Search;
    /// <summary>The rows are real files that can be copied, moved, renamed, deleted: a folder, remote folder, search results, a library.</summary>
    public bool CanEditItems => Location is LocationKind.Folder or LocationKind.RemoteFolder or LocationKind.Search or LocationKind.Library or LocationKind.Tag;
    /// <summary>The rows are places to open (drives, computers, shares, libraries, LAN peers), not files.</summary>
    public bool IsPlaceList => Location is LocationKind.ThisPc or LocationKind.Network or LocationKind.Server or LocationKind.Libraries or LocationKind.Peer;
    /// <summary>Where Ctrl+F searches from this tab: the folder itself, or the root of the current search.</summary>
    public string? SearchRoot => Location switch
    {
        LocationKind.Folder => Path,
        LocationKind.Search => Locations.ParseSearch(Path)!.Value.Root,
        _ => null,
    };

    /// <summary>Kept in front of the other tabs, spared by "close others" and Ctrl+W.</summary>
    [ObservableProperty] private bool _isPinned;

        [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDetails), nameof(IsTiles), nameof(IsThumbnails))]
    private ViewMode _viewMode = ViewMode.Details;

    /// <summary>A new tab on the same place with the same view and sort; the history starts fresh.</summary>
    public TabViewModel Clone() => FromState(ToState() with { Pinned = false });

    public TabState ToState() => new()
    {
        // A search re-runs from scratch on restore; the folder it searched is the safer thing to bring back.
        Path = IsSearch ? SearchRoot ?? Path : Path,
        View = ViewMode.ToString(),
        Sort = SortColumn,
        Descending = SortDescending,
        Pinned = IsPinned,
    };

    public static TabViewModel FromState(TabState state) => new(state.Path)
    {
        ViewMode = Enum.TryParse<ViewMode>(state.View, out var view) ? view : ViewMode.Details,
        SortColumn = state.Sort,
        SortDescending = state.Descending,
        IsPinned = state.Pinned,
    };

    public bool IsDetails => ViewMode == ViewMode.Details;
    public bool IsTiles => ViewMode == ViewMode.Tiles;
    public bool IsThumbnails => ViewMode == ViewMode.Thumbnails;

    [RelayCommand]
    private void SetView(ViewMode mode) => ViewMode = mode;

    partial void OnViewModeChanged(ViewMode value) => RememberView();

    /// <summary>Settings → "remember view and sort": a folder keeps how it was last shown.</summary>
    private void RememberView()
    {
        if (IsFileSystem && _loadedPath is not null && AppSettings.Current.RememberFolderViews)
            AppSettings.FolderViews.Set(Path, new FolderView(ViewMode.ToString(), SortColumn, SortDescending));
    }

    private void RecallView(string path)
    {
        if (!AppSettings.Current.RememberFolderViews || AppSettings.FolderViews.Get(path) is not { } view)
            return;
        if (Enum.TryParse<ViewMode>(view.View, out var mode))
            ViewMode = mode;
        SortColumn = view.Sort;
        SortDescending = view.Descending;
    }

    /// <summary>Ctrl+wheel: details → tiles → thumbnails and back.</summary>
    public void StepView(int delta) => ViewMode = (ViewMode)Math.Clamp((int)ViewMode + delta, 0, 2);

    /// <summary>A search is walking the disk.</summary>
    [ObservableProperty] private bool _isBusy;
    private string? _searchStatus;

    public string DateColumn => Location switch
    {
        LocationKind.ThisPc => Strings.ColumnFree,
        LocationKind.RecycleBin => Strings.ColumnDeleted,
        _ => Strings.ColumnModified,
    };

    public string TypeColumn => Location switch
    {
        LocationKind.RecycleBin => Strings.ColumnOriginalLocation,
        LocationKind.Search or LocationKind.Tag => Strings.ColumnLocation,
        _ => Strings.ColumnType,
    };

    /// <summary>Centered text over the list: an error, or why it's empty.</summary>
    public string? Notice => Error ?? (Items.Count > 0 || _loadedPath is null || IsBusy ? null : Location switch
    {
        LocationKind.RecycleBin => Strings.BinEmpty,
        LocationKind.Search when !IsFiltered => Strings.SearchNothing,
        LocationKind.Network => Strings.NetworkEmpty,
        LocationKind.Server => Strings.ServerEmpty,
        _ => null,
    });

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameSort), nameof(ModifiedSort), nameof(CreatedSort), nameof(TypeSort), nameof(SizeSort))]
    private SortColumn _sortColumn = SortColumn.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameSort), nameof(ModifiedSort), nameof(CreatedSort), nameof(TypeSort), nameof(SizeSort))]
    private bool _sortDescending;

    // The arrow on each column header.
    public SortState NameSort => StateOf(SortColumn.Name);
    public SortState ModifiedSort => StateOf(SortColumn.Modified);
    public SortState CreatedSort => StateOf(SortColumn.Created);
    public SortState TypeSort => StateOf(SortColumn.Type);
    public SortState SizeSort => StateOf(SortColumn.Size);

    private SortState StateOf(SortColumn column) =>
        column != SortColumn ? SortState.None : SortDescending ? SortState.Descending : SortState.Ascending;

    /// <summary>Header click: sort by that column, or flip the direction if it already is. Dates and sizes start with the largest.</summary>
    public void SortBy(SortColumn column)
    {
        if (column == SortColumn)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            SortDescending = column is SortColumn.Modified or SortColumn.Created or SortColumn.Size;
        }
        RememberView();
        _ = ShowSortedAsync(Selected.Select(i => i.FullPath).ToList());
    }

    private async Task ShowSortedAsync(IReadOnlyCollection<string> select)
    {
        var (entries, column, descending) = (_entries, SortColumn, SortDescending);
        if (entries.Count > SortInBackground)
        {
            var sorted = await Task.Run(() => SortedView.Of(entries, column, descending));
            // A reload or another click got there first and shows its own order.
            if (!ReferenceEquals(entries, _entries) || column != SortColumn || descending != SortDescending)
                return;
            _sorted = sorted;
        }
        ShowEntries(inPlace: false, select);
    }

    /// <summary><see cref="_entries"/> sorted by the current column; sorted here only if nobody did it already.</summary>
    private List<FileEntry> SortedEntries()
    {
        if (_sorted is not { } sorted || !ReferenceEquals(sorted.From, _entries) || sorted.Column != SortColumn || sorted.Descending != SortDescending)
            _sorted = sorted = SortedView.Of(_entries, SortColumn, SortDescending);
        return sorted.Entries;
    }

    /// <summary>Type-to-filter: only names containing this (or matching a * ? pattern) stay visible.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFiltered))]
    private string _filter = "";

    public bool IsFiltered => Filter.Length > 0;

    partial void OnFilterChanged(string value)
    {
        if (_loadedPath is not null)
            ShowEntries(inPlace: true, Selected.Select(i => i.FullPath).ToList());
        UpdateStatus();
    }

    /// <summary>The breadcrumbs turned into a text box (click on the bar, Ctrl+L, Alt+D, F4).</summary>
    [ObservableProperty] private bool _isEditingAddress;
    [ObservableProperty] private string _addressText = "";

    [RelayCommand]
    private void EditAddress()
    {
        AddressText = Path;
        IsEditingAddress = true;
    }

    public void CancelAddress() => IsEditingAddress = false;

    /// <summary>Goes where the typed text points; a file opens its folder with the file selected.</summary>
    /// <returns>False if nothing is there (the box stays open so the text can be fixed).</returns>
    public async Task<bool> CommitAddressAsync(string text)
    {
        var current = Path;
        var (kind, target) = await Task.Run(() => AddressResolver.Resolve(text, current));
        switch (kind)
        {
            case AddressKind.Folder:
                IsEditingAddress = false;
                await NavigateTo(target);
                return true;
            case AddressKind.File when System.IO.Path.GetDirectoryName(target) is { } folder:
                IsEditingAddress = false;
                await NavigateTo(folder);
                await RefreshAsync([target]);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The Recycle Bin entries behind the selected rows.</summary>
    public IReadOnlyList<RecycledItem> SelectedRecycled =>
        Selected.Select(i => _recycled.GetValueOrDefault(i.FullPath)).OfType<RecycledItem>().ToList();
    /// <summary>
    /// Replaced as a whole when navigating (one change notification instead of one per file);
    /// edited in place when the same folder reloads, so scroll, focus and selection survive.
    /// </summary>
    [ObservableProperty] private ObservableCollection<FileItem> _items = [];
    public ObservableCollection<FileItem> Selected { get; } = [];

    public IReadOnlyList<string> SelectedPaths => Selected.Select(i => i.FullPath).ToList();

    /// <summary>Raised after a reload when the view should select these rows (e.g. pasted files).</summary>
    public event Action<IReadOnlyList<FileItem>>? SelectRequested;

    public FileItem? RenamingItem { get; private set; }

    public bool CanGoBack => _history.CanGoBack;
    public bool CanGoForward => _history.CanGoForward;

    [RelayCommand]
    public Task NavigateTo(string path)
    {
        _history.Push(path);
        return LoadAsync(_history.Current);
    }

    [RelayCommand]
    private Task Back() => _history.Back() is { } p ? LoadAsync(p) : Task.CompletedTask;

    [RelayCommand]
    private Task Forward() => _history.Forward() is { } p ? LoadAsync(p) : Task.CompletedTask;

    [RelayCommand]
    private Task Up() => Locations.Parent(Path) is { } p ? NavigateTo(p) : Task.CompletedTask;

    /// <summary>Ctrl+R: reread the folder; in a search tab, run the search again.</summary>
    [RelayCommand]
    private Task Refresh() => LoadAsync(Path, Selected.Select(i => i.FullPath).ToList(), rerun: true);

    /// <summary>Reloads the folder; keeps the current selection unless <paramref name="select"/> names other items.</summary>
    public Task RefreshAsync(IEnumerable<string>? select = null) =>
        LoadAsync(Path, (select ?? Selected.Select(i => i.FullPath)).ToList());

    public void BeginRename()
    {
        CancelRename();
        if (!CanEditItems || Selected.FirstOrDefault() is not { } item)
            return;
        item.EditName = item.Name;
        item.IsRenaming = true;
        RenamingItem = item;
    }

    public void CancelRename()
    {
        if (RenamingItem is { } item)
            item.IsRenaming = false;
        RenamingItem = null;

        if (_reloadAfterRename)
        {
            _reloadAfterRename = false;
            _ = RefreshAsync();
        }
    }

    [RelayCommand]
    public async Task Open(FileItem? item)
    {
        // Deleted files don't open; Restore brings them back first.
        if (item is null || IsRecycleBin)
            return;
        if (item.IsDirectory)
        {
            await NavigateTo(item.Entry.FullPath);
            return;
        }

        try
        {
            var path = item.Entry.FullPath;
            if (LinkPaths.ParseRemote(path) is { } remote && AppLink.Service.ResolvePairedPeer(remote.DeviceId) is { } peer)
            {
                var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rift-remote", remote.DeviceId, remote.ShareId);
                var localTemp = System.IO.Path.Combine(tempDir, item.Name);
                await AppLink.Service.Client.DownloadFileAsync(peer, remote.ShareId, remote.RelPath, localTemp);
                await Task.Run(() => Process.Start(new ProcessStartInfo(localTemp) { UseShellExecute = true }));
                return;
            }
            // ShellExecute may wait on a slow share or on the app's own startup; not on the UI thread.
            await Task.Run(() => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    private async Task LoadAsync(string path, IReadOnlyCollection<string>? select = null, bool rerun = false)
    {
        var sameFolder = string.Equals(path, _loadedPath, StringComparison.OrdinalIgnoreCase);
        if (!sameFolder)
        {
            RenamingItem = null;
            _loadedPath = null;
            Filter = ""; // a filter belongs to the folder it was typed in
            if (Locations.KindOf(path) != Locations.KindOf(Path))
                ResetSort(Locations.KindOf(path));
            if (Locations.KindOf(path) == LocationKind.Folder)
                RecallView(path);
        }
        _loading?.Cancel();
        var cts = _loading = new CancellationTokenSource();

        Path = path;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        if (!sameFolder)
            Watch(path);
        var kind = Locations.KindOf(path);

        if (kind == LocationKind.Search)
        {
            await SearchAsync(path, revalidate: sameFolder && !rerun, select, cts.Token);
            return;
        }

        try
        {
            var watch = Perf.Start();
            var (column, descending) = (SortColumn, SortDescending);
            var showHidden = ViewOptions.Current.ShowHidden;
            var reading = Task.Run(async () =>
            {
                var entries = kind switch
                {
                    LocationKind.ThisPc => Locations.ReadDrives(),
                    LocationKind.RecycleBin => ReadRecycleBin(),
                    LocationKind.Network or LocationKind.Server or LocationKind.Libraries or LocationKind.Library or LocationKind.Tag
                        or LocationKind.Peer or LocationKind.RemoteFolder
                        => await Places.ReadAsync(path, showHidden, cts.Token),
                    _ => DirectoryReader.Read(path, showHidden, cts.Token),
                };
                return (entries, SortedView.Of(entries, column, descending));
            }, cts.Token);

            // A slow drive or a share across the network: say so, and don't leave the last folder's files
            // on screen under the new path, where they could be mistaken for these and acted on.
            if (await Task.WhenAny(reading, Task.Delay(SlowLoad, cts.Token)) != reading && !cts.IsCancellationRequested)
            {
                IsBusy = true;
                if (!sameFolder)
                {
                    _entries = [];
                    Items = [];
                }
                UpdateStatus();
            }
            var (entries, sorted) = await reading;
            if (cts.IsCancellationRequested)
                return;

            var read = watch?.ElapsedMilliseconds;
            _entries = entries;
            _sorted = sorted;
            ShowEntries(sameFolder, select);
            if (watch is not null)
                Perf.Log($"load {path}: {entries.Count} entries, read {read} ms, shown {watch.ElapsedMilliseconds - read} ms on the UI thread");
            if (!sameFolder && kind == LocationKind.Folder)
                RecentPlaces.Visit(path);
            _loadedPath = path;
            Error = null;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // The folder was deleted or renamed under us: step out, like Explorer.
            if (ex is DirectoryNotFoundException && sameFolder && await Task.Run(() => NearestExisting(path)) is { } parent)
            {
                if (cts == _loading)
                    await NavigateTo(parent);
                return;
            }
            if (cts.IsCancellationRequested)
                return;
            _loadedPath = null;
            _entries = [];
            Items = [];
            Error = ex switch
            {
                UnauthorizedAccessException => Strings.ErrorAccessDenied,
                DirectoryNotFoundException => Strings.ErrorFolderNotFound,
                _ => ex.Message,
            };
        }
        finally
        {
            if (cts == _loading)
                IsBusy = false;
        }

        UpdateStatus();
    }

    /// <summary>
    /// Runs a search and shows hits as they come. <paramref name="revalidate"/> instead just drops results
    /// that are gone and updates the rest: after a delete or move there's no need to walk the disk again.
    /// </summary>
    private async Task SearchAsync(string path, bool revalidate, IReadOnlyCollection<string>? select, CancellationToken ct)
    {
        var (root, query) = Locations.ParseSearch(path)!.Value;
        try
        {
            if (revalidate)
            {
                var current = _entries;
                _entries = await Task.Run(() => current.Select(Restat).OfType<FileEntry>().ToList(), ct);
                ShowEntries(inPlace: true, select);
                _searchStatus = Strings.SearchDone(_entries.Count);
                UpdateStatus();
                return;
            }

            _entries = [];
            Items = [];
            Error = null;
            _loadedPath = path;
            IsBusy = true;
            _searchStatus = Strings.SearchRunning(0);
            UpdateStatus();

            var found = new List<FileEntry>();
            var showHidden = ViewOptions.Current.ShowHidden;
            var capped = await Task.Run(() => FileSearch.Run(root, query, showHidden, batch => Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested)
                    return;
                found.AddRange(batch);
                _entries = [.. found];
                ShowEntries(inPlace: true, null);
                _searchStatus = Strings.SearchRunning(found.Count);
                UpdateStatus();
            }), ct), ct);

            // Let the last batch posted above land before the totals.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (ct.IsCancellationRequested)
                return;
            _searchStatus = capped ? Strings.SearchCapped(_entries.Count) : Strings.SearchDone(_entries.Count);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _loadedPath = null;
            _entries = [];
            Items = [];
            Error = ex is DirectoryNotFoundException ? Strings.ErrorFolderNotFound : ex.Message;
            _searchStatus = null;
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                IsBusy = false;
        }
        UpdateStatus();
    }

    /// <summary>Fresh facts for a search hit, or null if it's gone.</summary>
    private static FileEntry? Restat(FileEntry e)
    {
        FileSystemInfo info = e.IsDirectory ? new DirectoryInfo(e.FullPath) : new FileInfo(e.FullPath);
        return info.Exists ? FileEntry.From(info) with { TypeNote = e.TypeNote } : null;
    }

    /// <summary>A search hit was renamed: it keeps its row, under the new name.</summary>
    public void ReplaceEntry(string oldPath, string newPath)
    {
        _entries = _entries
            .Select(e => string.Equals(e.FullPath, oldPath, StringComparison.OrdinalIgnoreCase) && Restat(e with { FullPath = newPath }) is { } fresh
                ? fresh
                : e)
            .ToList();
        ShowEntries(inPlace: true, [newPath]);
    }

    /// <summary>Puts the sorted, filtered entries on screen: edited in place, or as a new list.</summary>
    private void ShowEntries(bool inPlace, IReadOnlyCollection<string>? select)
    {
        var watch = Perf.Start();
        var filter = new NameFilter(Filter);
        var sortedEntries = SortedEntries();
        IReadOnlyList<FileEntry> view = filter.IsEmpty ? sortedEntries : sortedEntries.Where(e => filter.Matches(e.Name)).ToList();
        var sorted = watch?.ElapsedMilliseconds;

        // Editing in place keeps scroll and focus, but each edit is a notification the list handles on its own:
        // past a couple of thousand (the first letter of a filter in a huge folder) a new list is much faster.
        if (!inPlace || !SortedSync.Apply(Items, view, i => i.FullPath, e => e.FullPath, e => new FileItem(e),
                (item, entry) => item.Update(entry), (item, entry) => item.IsDirectory == entry.IsDirectory, MaxListEdits))
        {
            Items = new ObservableCollection<FileItem>(view.Select(e => new FileItem(e)));
        }
        if (RenamingItem is { } renaming && !Items.Contains(renaming))
            RenamingItem = null;
        if (watch is not null)
            Perf.Log($"show {view.Count} of {_entries.Count} ({(inPlace ? "in place" : "new list")}): sorted in {sorted} ms, on screen in {watch.ElapsedMilliseconds - sorted} ms");

        if (select is { Count: > 0 })
        {
            var wanted = new HashSet<string>(select, StringComparer.OrdinalIgnoreCase);
            var found = Items.Where(i => wanted.Contains(i.FullPath)).ToList();
            if (found.Count > 0)
                SelectRequested?.Invoke(found);
        }
        UpdateStatus();
    }

    private void ResetSort(LocationKind kind)
    {
        // The Recycle Bin is most useful newest-deleted first; everything else starts by name.
        SortColumn = kind == LocationKind.RecycleBin ? SortColumn.Modified : SortColumn.Name;
        SortDescending = kind == LocationKind.RecycleBin;
    }

    private IReadOnlyList<FileEntry> ReadRecycleBin()
    {
        var items = OperatingSystem.IsWindows() ? RecycleBinStore.Read(RecycleBin.Folders()) : [];
        var map = new Dictionary<string, RecycledItem>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<FileEntry>(items.Count);
        foreach (var item in items)
        {
            map[item.DataPath] = item;
            entries.Add(new FileEntry(item.Name, item.DataPath, item.IsDirectory, item.IsDirectory ? null : item.Size,
                item.DeletedAt, item.IsDirectory ? FileKind.Folder : FileKinds.FromExtension(System.IO.Path.GetExtension(item.Name)), false,
                item.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
                TypeNote: System.IO.Path.GetDirectoryName(item.OriginalPath)));
        }
        _recycled = map;
        return entries;
    }

    /// <summary>Sets up the watchers in the background: on a share across the network that alone can take seconds.</summary>
    private void Watch(string path)
    {
        StopWatching();
        var generation = _watchGeneration;
        var kind = Locations.KindOf(path);
        if (kind == LocationKind.RemoteFolder)
        {
            WatchRemote(path, generation);
            return;
        }
        if (kind is not (LocationKind.Folder or LocationKind.RecycleBin or LocationKind.Library))
            return;
        _ = Task.Run(() =>
        {
            IEnumerable<string> folders = kind switch
            {
                LocationKind.Folder => Directory.Exists(path) ? [path] : [],
                LocationKind.RecycleBin when OperatingSystem.IsWindows() => RecycleBin.Folders(),
                LocationKind.Library => Places.LibraryFolders(path),
                _ => [],
            };
            return folders.Select(folder => new FolderWatcher(folder)).ToList();
        }).ContinueWith(t => Dispatcher.UIThread.Post(() =>
        {
            if (!t.IsCompletedSuccessfully)
                return;
            foreach (var watcher in t.Result)
            {
                if (generation != _watchGeneration)
                {
                    watcher.Dispose();
                    continue;
                }
                watcher.Changed += () => Dispatcher.UIThread.Post(() => OnDiskChanged(watcher));
                _watchers.Add(watcher);
            }
        }), TaskScheduler.Default);
    }

    private void WatchRemote(string path, int generation)
    {
        if (LinkPaths.ParseRemote(path) is not { } remote || AppLink.Service.ResolvePairedPeer(remote.DeviceId) is not { } peer)
            return;
        var cts = _remoteWatch = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await AppLink.Service.Client.WatchDirAsync(peer, remote.ShareId, remote.RelPath, () =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (generation != _watchGeneration)
                            return;
                        if (RenamingItem is not null)
                        {
                            _reloadAfterRename = true;
                            return;
                        }
                        _ = RefreshAsync();
                    });
                }, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Stopped watching or peer went offline.
            }
        }, CancellationToken.None);
    }

    private void StopWatching()
    {
        _watchGeneration++;
        _remoteWatch?.Cancel();
        _remoteWatch?.Dispose();
        _remoteWatch = null;
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _watchers.Clear();
    }

    private void OnDiskChanged(FolderWatcher source)
    {
        if (!_watchers.Contains(source))
            return;
        // Reloading now would close the rename box under the user's fingers.
        if (RenamingItem is not null)
        {
            _reloadAfterRename = true;
            return;
        }
        _ = RefreshAsync();
    }

    /// <summary>Tags or their colors changed: dots update; a tag's own tab reloads its list.</summary>
    private void OnTagsChanged()
    {
        foreach (var item in Items)
            item.RefreshTags();
        if (Location == LocationKind.Tag)
            _ = RefreshAsync();
    }

    private void OnViewOptionsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewOptions.ShowHidden))
            _ = RefreshAsync();
    }

    private static string? NearestExisting(string path)
    {
        for (var p = PathCrumbs.Parent(path); p is not null; p = PathCrumbs.Parent(p))
        {
            if (Directory.Exists(p))
                return p;
        }
        return null;
    }

    public void UpdateStatus()
    {
        OnPropertyChanged(nameof(Notice));
        var text = IsSearch && _searchStatus is { } search
            ? (IsFiltered ? $"{search} · {Strings.FilteredCount(Items.Count, _entries.Count)}" : search)
            : IsFiltered ? Strings.FilteredCount(Items.Count, _entries.Count) : Strings.ItemsCount(Items.Count);
        if (Selected.Count > 0)
        {
            var bytes = Selected.Sum(i => i.Entry.Size ?? 0);
            text += "  ·  " + Strings.SelectedCount(Selected.Count);
            if (bytes > 0)
                text += $" · {SizeFormatter.Format(bytes)}";
        }
        Status = text;
    }
}
