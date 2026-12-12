using Rift.Core;
using Rift.Core.Link;

namespace Rift.App.Services;

/// <summary>
/// App-wide Rift Link (LAN peer-to-peer) lifecycle manager.
/// Stays stopped until enabled in Settings so Rift never opens a port unexpectedly.
/// </summary>
public static class AppLink
{
    public static LinkService Service { get; private set; } = null!;

    public static void Initialize()
    {
        if (Service is not null)
            return;

        Service = new LinkService(() => AppSettings.Current.Link);
        Locations.PeerNameResolver = Service.GetPeerDisplayName;
        Locations.ShareNameResolver = Service.GetShareDisplayName;

        AppSettings.Changed += SyncState;
        SyncState();
    }

    public static void SyncState()
    {
        if (Service is null)
            return;
        if (AppSettings.Current.Link.Enabled)
        {
            if (!Service.IsRunning)
                Service.Start();
        }
        else if (Service.IsRunning)
        {
            Service.Stop();
        }
    }

    public static void Shutdown()
    {
        AppSettings.Changed -= SyncState;
        Service?.Dispose();
    }
}
