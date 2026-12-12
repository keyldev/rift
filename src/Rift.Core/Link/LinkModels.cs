using System.Text.Json.Serialization;

namespace Rift.Core.Link;

/// <summary>User configuration for Rift Link (LAN peer-to-peer sharing). Saved inside SettingsState.</summary>
public sealed class LinkSettings
{
    public bool Enabled { get; set; }
    public string DeviceName { get; set; } = Environment.MachineName;
    public int Port { get; set; } = LinkDefaults.TcpPort;
    public string InboxPath { get; set; } = LinkDefaults.DefaultInboxPath();
    public bool AutoAcceptFromPaired { get; set; } = true;
    public List<SharedFolder> Shares { get; set; } = [];
}

public static class LinkDefaults
{
    public const int ProtocolVersion = 1;
    public const int DiscoveryPort = 47831;
    public const int TcpPort = 47832;

    public static string DefaultInboxPath()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(profile, "Downloads", "Rift Inbox");
    }
}

public sealed class SharedFolder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public bool ReadOnly { get; set; }
    public bool LiveUpdates { get; set; }
}

public sealed class PairedPeer
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string CertFingerprint { get; set; } = "";
    public string LastHost { get; set; } = "";
    public int LastPort { get; set; }
    public DateTime PairedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed record DiscoveredPeer(
    string DeviceId,
    string Name,
    string Host,
    int Port,
    string CertFingerprint,
    DateTime LastSeenUtc);

public sealed record PeerStatus(
    string DeviceId,
    string Name,
    string? Host,
    int Port,
    string CertFingerprint,
    bool IsPaired,
    bool IsOnline);

public sealed record ShareSummary(
    string Id,
    string Name,
    bool ReadOnly,
    bool LiveUpdates);

public sealed record RemoteEntry(
    string Name,
    string RelPath,
    bool IsDirectory,
    long? Size,
    DateTime ModifiedUtc,
    DateTime CreatedUtc,
    bool IsHidden,
    int Attributes)
{
    public FileEntry ToFileEntry(string deviceId, string shareId)
    {
        var ext = IsDirectory ? "" : Path.GetExtension(Name);
        return new FileEntry(
            Name,
            LinkPaths.RemoteFolder(deviceId, shareId, RelPath),
            IsDirectory,
            Size,
            ModifiedUtc.ToLocalTime(),
            IsDirectory ? FileKind.Folder : FileKinds.FromExtension(ext),
            IsHidden,
            (FileAttributes)Attributes,
            Created: CreatedUtc.ToLocalTime());
    }

    public static RemoteEntry From(FileEntry entry, string relPath) => new(
        entry.Name,
        relPath,
        entry.IsDirectory,
        entry.Size,
        entry.Modified.ToUniversalTime(),
        entry.Created.ToUniversalTime(),
        entry.IsHidden,
        (int)entry.Attributes);
}

// ---------- Wire protocol envelopes ----------

internal sealed record DiscoveryBeacon(
    string Kind,
    string DeviceId,
    string Name,
    int TcpPort,
    string CertFingerprint,
    int ProtocolVersion);

internal sealed record LinkRequest(
    string Op,
    string? DeviceId = null,
    string? DeviceName = null,
    string? ShareId = null,
    string? RelPath = null,
    string? NewName = null,
    string? Pin = null,
    bool IncludeHidden = false,
    bool Overwrite = false,
    long Offset = 0,
    long Size = 0,
    int ItemCount = 0,
    string[]? FileNames = null);

internal sealed record LinkResponse(
    bool Ok,
    string? Error = null,
    string? DeviceId = null,
    string? DeviceName = null,
    long Size = 0,
    bool LiveUpdates = false,
    string? InboxFolder = null,
    ShareSummary[]? Shares = null,
    RemoteEntry[]? Entries = null,
    RemoteEntry? Entry = null);

internal sealed record LinkEvent(
    string Kind,
    string ShareId,
    string RelPath);

internal sealed record IdentityFile(
    string DeviceId,
    string CertPem,
    string KeyPem);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DiscoveryBeacon))]
[JsonSerializable(typeof(LinkRequest))]
[JsonSerializable(typeof(LinkResponse))]
[JsonSerializable(typeof(LinkEvent))]
[JsonSerializable(typeof(IdentityFile))]
[JsonSerializable(typeof(List<PairedPeer>))]
internal sealed partial class LinkJson : JsonSerializerContext;
