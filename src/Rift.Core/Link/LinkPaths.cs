namespace Rift.Core.Link;

/// <summary>
/// Parses and builds <c>rift://</c> paths for LAN peers:
/// <list type="bullet">
///   <item><c>rift://deviceId</c> — a peer's list of shared folders</item>
///   <item><c>rift://deviceId/shareId</c> — root of a shared folder</item>
///   <item><c>rift://deviceId/shareId/sub/path</c> — folder or file inside a share</item>
/// </list>
/// </summary>
public static class LinkPaths
{
    public const string Scheme = "rift://";

    public static bool IsLinkPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase);

    public static string Peer(string deviceId) => $"{Scheme}{deviceId}";

    public static string RemoteFolder(string deviceId, string shareId, string relPath = "")
    {
        var clean = NormalizeRelPath(relPath);
        return string.IsNullOrEmpty(clean)
            ? $"{Scheme}{deviceId}/{shareId}"
            : $"{Scheme}{deviceId}/{shareId}/{clean}";
    }

    public static string Combine(string remoteFolderPath, string name)
    {
        if (ParseRemote(remoteFolderPath) is not { } parsed)
            throw new ArgumentException($"Not a remote folder path: {remoteFolderPath}", nameof(remoteFolderPath));
        var rel = string.IsNullOrEmpty(parsed.RelPath) ? name : $"{parsed.RelPath}/{name}";
        return RemoteFolder(parsed.DeviceId, parsed.ShareId, rel);
    }

    public static string GetFileName(string remotePath)
    {
        var trimmed = remotePath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
    }

    public static string? GetDirectoryPath(string remotePath)
    {
        if (ParseRemote(remotePath) is not { } parsed)
            return null;
        if (string.IsNullOrEmpty(parsed.RelPath))
            return Peer(parsed.DeviceId);
        var idx = parsed.RelPath.LastIndexOf('/');
        return idx < 0
            ? RemoteFolder(parsed.DeviceId, parsed.ShareId)
            : RemoteFolder(parsed.DeviceId, parsed.ShareId, parsed.RelPath[..idx]);
    }

    /// <summary>Matches <c>rift://deviceId</c> (without a share segment).</summary>
    public static string? ParsePeer(string? path)
    {
        if (!IsLinkPath(path))
            return null;
        var rest = path![Scheme.Length..].TrimEnd('/');
        if (rest.Length == 0 || rest.Contains('/'))
            return null;
        return rest;
    }

    /// <summary>Matches <c>rift://deviceId/shareId[/rel/path]</c>.</summary>
    public static (string DeviceId, string ShareId, string RelPath)? ParseRemote(string? path)
    {
        if (!IsLinkPath(path))
            return null;
        var rest = path![Scheme.Length..].TrimEnd('/');
        var slash1 = rest.IndexOf('/');
        if (slash1 <= 0 || slash1 == rest.Length - 1)
            return null;
        var deviceId = rest[..slash1];
        var afterDevice = rest[(slash1 + 1)..];
        var slash2 = afterDevice.IndexOf('/');
        if (slash2 < 0)
            return (deviceId, afterDevice, "");
        var shareId = afterDevice[..slash2];
        var rel = NormalizeRelPath(afterDevice[(slash2 + 1)..]);
        return string.IsNullOrEmpty(shareId) ? null : (deviceId, shareId, rel);
    }

    public static string NormalizeRelPath(string? relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath))
            return "";
        return relPath.Replace('\\', '/').Trim('/');
    }
}

/// <summary>
/// Resolves relative paths inside a shared folder while blocking any path traversal
/// (e.g. <c>..</c>, rooted paths, drive letters, or symlinks escaping the share root).
/// </summary>
public static class ShareSandbox
{
    public static string? TryResolve(SharedFolder share, string? relPath)
    {
        if (string.IsNullOrWhiteSpace(share.LocalPath))
            return null;

        var rootFull = Path.GetFullPath(share.LocalPath);
        if (!Directory.Exists(rootFull))
            return null;

        var clean = LinkPaths.NormalizeRelPath(relPath);
        if (string.IsNullOrEmpty(clean))
            return rootFull;

        if (Path.IsPathRooted(clean) || clean.Contains(':'))
            return null;

        foreach (var segment in clean.Split('/'))
        {
            if (segment is "" or "." or "..")
                return null;
            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;
        }

        var combined = Path.GetFullPath(Path.Combine(rootFull, clean.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        if (!combined.Equals(rootFull, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            return null;

        return combined;
    }

    public static bool IsValidSingleName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        if (name is "." or "..")
            return false;
        if (name.Contains('/') || name.Contains('\\') || name.Contains(':'))
            return false;
        return name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }
}
