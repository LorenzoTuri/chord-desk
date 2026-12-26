using ChordDesk.App.Features.Sync;

namespace ChordDesk.App.Native.Sync;

/// <summary>
/// Dedicated Sync page: a provider selector persists the user's choice
/// (Off until one is picked) and shows exactly that provider's panel —
/// shared-folder exchange or the Google Drive setup. Selecting a provider
/// never performs Drive IO, and the selector stays disabled while either
/// panel is mid-operation.
/// </summary>
internal sealed class NativeSyncView : ContentView
{
    private static readonly IReadOnlyList<string> ProviderNames =
        new[] { "Off", "Shared folder", "Google Drive" }; // SyncProvider order

    private readonly NativeWorkspaceFeatures _f;
    private readonly Picker _provider = new() { Title = "Sync provider" };
    private readonly ContentView _slot = new();
    private readonly Label _off = new()
    {
        Text = "Sync is off.",
        FontSize = 13,
        Opacity = 0.7,
    };
    private readonly FolderExchangeView _folder;
    private readonly GoogleDriveConnectionView _drive;

    public NativeSyncView(NativeWorkspaceFeatures features, Page dialogOwner)
    {
        _f = features;
        _folder = new FolderExchangeView(features, dialogOwner);
        _drive = new GoogleDriveConnectionView(features, dialogOwner);
        _folder.BusyChanged += UpdateSelector;
        _drive.BusyChanged += UpdateSelector;

        _provider.ItemsSource = ProviderNames.ToList();
        _provider.SelectedIndex = (int)_f.SyncSettings.Provider; // before subscribing — restores without persisting
        _provider.SelectedIndexChanged += (_, _) =>
        {
            if (_provider.SelectedIndex < 0)
                return;
            var provider = (SyncProvider)_provider.SelectedIndex;
            _f.SyncSettings.Provider = provider;
            _f.FolderMonitor.ConfigurationChanged();
            ShowPanel(provider);
        };
        ShowPanel(_f.SyncSettings.Provider);
        UpdateSelector();

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 12,
                Spacing = 12,
                Children =
                {
                    new Label { Text = "Sync", FontSize = 24, FontAttributes = FontAttributes.Bold },
                    _provider,
                    _slot,
                },
            },
        };
    }

    private void UpdateSelector() => _provider.IsEnabled = !_folder.IsBusy && !_drive.IsBusy;

    private void ShowPanel(SyncProvider provider) => _slot.Content = provider switch
    {
        SyncProvider.SharedFolder => _folder,
        SyncProvider.GoogleDrive => _drive,
        _ => _off,
    };
}
