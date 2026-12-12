using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Rift.App.Services;
using Rift.Core;
using Rift.Core.Link;
using Rift.Core.Localization;
using Rift.Core.Operations;

namespace Rift.App.ViewModels;

public sealed record PeerSidebarItem(
    string DeviceId,
    string Name,
    string? Host,
    int Port,
    string CertFingerprint,
    bool IsPaired,
    bool IsOnline)
{
    public IBrush StatusBrush => IsPaired
        ? (IsOnline ? Brushes.MediumSeaGreen : Brushes.Gray)
        : Brushes.DodgerBlue;

    public string Subtitle => IsPaired
        ? (IsOnline ? Strings.LinkStatusOnline : Strings.LinkStatusOffline)
        : Strings.LinkStatusPair;

    public string Tip => IsPaired
        ? $"{Name} ({Host}:{Port})"
        : $"{Name} — {Strings.LinkPairPrompt}";
}

/// <summary>LAN Link peers in the sidebar, 6-digit PIN pairing dialogs, and Quick "Send to PC".</summary>
public partial class MainWindowViewModel
{
    public ObservableCollection<PeerSidebarItem> NearbyPeers { get; } = [];
    public ObservableCollection<PeerSidebarItem> OnlinePairedPeers { get; } = [];

    public bool HasNearbyPeers => NearbyPeers.Count > 0;
    public bool HasOnlinePairedPeers => OnlinePairedPeers.Count > 0;

    private void InitializeLink()
    {
        if (AppLink.Service is null)
            return;

        AppLink.Service.PeersChanged += OnLinkPeersChanged;
        AppLink.Service.Host.PairingRequested += OnPairingRequested;
        AppLink.Service.Host.ConfirmIncomingSend = ConfirmIncomingSendAsync;
        AppLink.Service.Host.IncomingSendCompleted += OnIncomingSendCompleted;
        RefreshNearbyPeers();
    }

    private void OnLinkPeersChanged() => Dispatcher.UIThread.Post(RefreshNearbyPeers);

    private void RefreshNearbyPeers()
    {
        if (AppLink.Service is null)
            return;

        NearbyPeers.Clear();
        OnlinePairedPeers.Clear();
        foreach (var p in AppLink.Service.GetPeers())
        {
            var item = new PeerSidebarItem(p.DeviceId, p.Name, p.Host, p.Port, p.CertFingerprint, p.IsPaired, p.IsOnline);
            NearbyPeers.Add(item);
            if (p.IsPaired && p.IsOnline)
                OnlinePairedPeers.Add(item);
        }
        OnPropertyChanged(nameof(HasNearbyPeers));
        OnPropertyChanged(nameof(HasOnlinePairedPeers));
    }

    [RelayCommand]
    private async Task OpenOrPairPeer(PeerSidebarItem? peer)
    {
        if (peer is null || AppLink.Service is null)
            return;

        if (peer.IsPaired)
        {
            await ActivePane.SelectedTab.NavigateTo(LinkPaths.Peer(peer.DeviceId));
            return;
        }

        if (string.IsNullOrEmpty(peer.Host) || peer.Port <= 0)
            return;

        await PairWithPeerAsync(peer.Host, peer.Port, peer.Name, peer.CertFingerprint);
    }

    public async Task PairWithPeerAsync(string host, int port, string displayName, string? expectedFingerprint = null)
    {
        PairingSession? session = null;
        try
        {
            session = await AppLink.Service.Client.StartPairingAsync(host, port, expectedFingerprint);
            var dialog = new DialogViewModel
            {
                Title = Strings.LinkPairTitle,
                Message = Strings.LinkEnterPin(displayName),
                Input = "",
                Buttons =
                [
                    new DialogButton(Strings.LinkPairButton, 1, IsPrimary: true),
                    new DialogButton(Strings.CommonCancel, 0),
                ],
            };
            var res = await ShowDialogAsync(dialog);
            if (res.Button != 1 || string.IsNullOrWhiteSpace(res.Input))
                return;

            var (ok, error) = await session.ConfirmPinAsync(res.Input.Trim());
            if (!ok)
            {
                await ShowErrorAsync(Strings.LinkPairTitle, error ?? Strings.LinkPairFailed);
                return;
            }

            RefreshNearbyPeers();
            await ActivePane.SelectedTab.NavigateTo(LinkPaths.Peer(session.RemoteDeviceId));
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException)
        {
            await ShowErrorAsync(Strings.LinkPairTitle, ex.Message);
        }
        finally
        {
            session?.Dispose();
        }
    }

    [RelayCommand]
    private void UnpairPeer(PeerSidebarItem? peer)
    {
        if (peer is null || AppLink.Service is null)
            return;
        AppLink.Service.Peers.Remove(peer.DeviceId);
        RefreshNearbyPeers();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task SendToPeerAsync(PeerSidebarItem? peer)
    {
        if (peer is null || !peer.IsPaired || AppLink.Service is null)
            return;

        var sources = ActiveTab.SelectedPaths.Where(p => !LinkPaths.IsLinkPath(p)).ToList();
        if (sources.Count == 0)
            return;

        var resolved = AppLink.Service.ResolvePairedPeer(peer.DeviceId);
        if (resolved is null)
            return;

        var title = Strings.LinkSendingTitle(Describe(sources), peer.Name);
        var op = Operations.Start(title);
        var errors = new List<OperationError>();
        var canceled = false;

        try
        {
            await AppLink.Service.Client.SendToInboxAsync(
                resolved,
                sources,
                new Progress<TransferProgress>(op.Update),
                op.PauseToken,
                op.Token);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Authentication.AuthenticationException)
        {
            errors.Add(new OperationError(peer.Name, ex.Message));
        }

        op.Complete(canceled, errors);
    }

    private void OnPairingRequested(PairingRequestEvent ev)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _ = ShowDialogAsync(new DialogViewModel
            {
                Title = Strings.LinkPairTitle,
                Message = Strings.LinkShowPin(ev.DeviceName, ev.Pin),
                Buttons = [new DialogButton(Strings.CommonOk, 0, IsPrimary: true)],
            });
        });
    }

    private Task<bool> ConfirmIncomingSendAsync(IncomingSendEvent ev)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            var summary = ev.FileNames.Count == 1 ? ev.FileNames[0] : Strings.ItemsCount(ev.FileNames.Count);
            var dialog = new DialogViewModel
            {
                Title = Strings.LinkIncomingTitle,
                Message = Strings.LinkIncomingMessage(ev.FromName, summary, SizeFormatter.Format(ev.TotalBytes)),
                Buttons =
                [
                    new DialogButton(Strings.LinkAccept, 1, IsPrimary: true),
                    new DialogButton(Strings.LinkDecline, 0),
                ],
            };
            var result = await ShowDialogAsync(dialog);
            tcs.TrySetResult(result.Button == 1);
        });
        return tcs.Task;
    }

    private void OnIncomingSendCompleted(IncomingSendCompletedEvent ev)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var dialog = new DialogViewModel
            {
                Title = Strings.LinkReceivedTitle,
                Message = Strings.LinkReceivedMessage(ev.FileCount, ev.FromName),
                Details = [ev.InboxFolder],
                Buttons =
                [
                    new DialogButton(Strings.LinkOpenInbox, 1, IsPrimary: true),
                    new DialogButton(Strings.CommonOk, 0),
                ],
            };
            var result = await ShowDialogAsync(dialog);
            if (result.Button == 1 && Directory.Exists(ev.InboxFolder))
                ActivePane.OpenTab(ev.InboxFolder);
        });
    }
}
