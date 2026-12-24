using System.Windows;
using System.Windows.Controls;

namespace NotesSyncApp;

public partial class SettingsWindow : Window
{
    private readonly LocalStore _store;
    private readonly AppSettings _settings;
    private readonly GoogleDriveSyncService _syncService;

    public SettingsWindow(LocalStore store, AppSettings currentSettings, GoogleDriveSyncService syncService)
    {
        InitializeComponent();
        _store = store;
        _settings = currentSettings;
        _syncService = syncService;

        StartWithWindowsCheck.IsChecked = StartupManager.IsEnabled();
        MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
        AutoSyncCheck.IsChecked = _settings.AutoSyncOnStartup;

        foreach (ComboBoxItem item in SyncIntervalCombo.Items)
        {
            if (item.Content?.ToString() == _settings.SyncIntervalSeconds.ToString())
            {
                SyncIntervalCombo.SelectedItem = item;
                break;
            }
        }
        if (SyncIntervalCombo.SelectedIndex < 0) SyncIntervalCombo.SelectedIndex = 1;

        GoogleStatusText.Text = _syncService.IsConnected
            ? "Connected to Google Drive."
            : "Not connected. Use 'Connect Google Drive' in the main window.";
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _settings.AutoSyncOnStartup = AutoSyncCheck.IsChecked == true;
        _settings.SyncIntervalSeconds =
            int.TryParse((SyncIntervalCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var s)
            ? s : 30;
        _settings.Save(_store);

        if (StartWithWindowsCheck.IsChecked == true) StartupManager.Enable();
        else StartupManager.Disable();

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ViewLog_Click(object sender, RoutedEventArgs e)
    {
        new LogWindow { Owner = this }.ShowDialog();
    }
}