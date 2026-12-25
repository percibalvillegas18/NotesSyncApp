using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace NotesSyncApp;

public partial class MainWindow : Window
{
    private readonly LocalStore _store = new();
    private readonly GoogleDriveSyncService _syncService;
    private readonly DispatcherTimer _autoSaveTimer;
    private readonly DispatcherTimer _periodicSyncTimer;

    private NoteItem? _currentNote;
    private bool _suppressEditorEvents;
    private bool _suppressTagFilterEvents;
    private bool _hasUnsavedUiEdits;
    private string? _tagFilter;
    private int _idlePollCount;
    private const int MaxPollIntervalSeconds = 300;

    private WinForms.NotifyIcon? _trayIcon;
    private bool _isExiting;
    private bool _balloonShown;
    private bool _authExpiredNotified;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly bool _startMinimized;
    private AppSettings _settings;

    public MainWindow(bool startMinimized = false)
    {
        ThemeManager.Apply(_store.GetSetting("Theme") ?? "System");

        InitializeComponent();
        PreviewKeyDown += MainWindow_PreviewKeyDown;

        _startMinimized = startMinimized;
        _syncService = new GoogleDriveSyncService(_store);
        _syncService.TransferProgressChanged += OnTransferProgress;
        _settings = AppSettings.Load(_store);
        UpdateConflictButton();

        CommandBindings.Add(new CommandBinding(ApplicationCommands.Save, (_, _) =>
        {
            FlushCurrentNoteToSqlite();
            _ = TriggerBackgroundSyncAsync();
        }));

        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _autoSaveTimer.Tick += async (_, _) =>
        {
            _autoSaveTimer.Stop();
            FlushCurrentNoteToSqlite();
            await TriggerBackgroundSyncAsync();
        };

        _periodicSyncTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(_settings.SyncIntervalSeconds)
        };
        _periodicSyncTimer.Tick += async (_, _) => await TriggerBackgroundSyncAsync(isPeriodicPoll: true);

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        InitializeTrayIcon();
        RefreshNotesList(selectNoteId: null);
        if (NotesListBox.Items.Count > 0) NotesListBox.SelectedIndex = 0;

        if (_startMinimized)
        {
            Hide();
            ShowTrayBalloonOnce();
        }

        if (_settings.AutoSyncOnStartup && _syncService.HasSavedLoginToken())
        {
            var creds = GoogleDriveSyncService.FindCredentialsFile();
            if (creds != null)
            {
                try
                {
                    SyncStatusText.Text = "Connecting to Google Drive...";
                    ActivityLog.Write("Auto-connecting to Google Drive");
                    await _syncService.ConnectAsync(creds, _lifetimeCts.Token);
                    UpdateGoogleUiState();
                    _periodicSyncTimer.Start();
                    await TriggerBackgroundSyncAsync();
                }
                catch (Exception ex)
                {
                    SyncStatusText.Text = $"Offline mode ({ex.Message})";
                    ActivityLog.Write($"Auto-connect failed: {ex.Message}");
                }
            }
        }
    }

    private void InitializeTrayIcon()
    {
        _trayIcon = new WinForms.NotifyIcon { Text = "My Notes App", Visible = true };

        try
        {
            var iconUri = new Uri("pack://application:,,,/app.ico");
            var info = Application.GetResourceStream(iconUri);
            if (info?.Stream != null)
            {
                using var s = info.Stream;
                _trayIcon.Icon = new System.Drawing.Icon(s);
            }
            else
            {
                _trayIcon.Icon = System.Drawing.SystemIcons.Application;
            }
        }
        catch
        {
            _trayIcon.Icon = System.Drawing.SystemIcons.Application;
        }

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open Notes", null, (_, _) => ShowFromTray());
        menu.Items.Add("Sync Now", null, async (_, _) => await TriggerBackgroundSyncAsync());
        menu.Items.Add("View Sync Log", null, (_, _) => ShowLog());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ShowTrayBalloonOnce()
    {
        if (_balloonShown || _trayIcon == null) return;
        _balloonShown = true;
        _trayIcon.ShowBalloonTip(2500, "My Notes App",
            "Still running in the background. Right-click the tray icon to exit.",
            WinForms.ToolTipIcon.Info);
    }

    private void UpdateTrayStatus(string status)
    {
        if (_trayIcon == null) return;
        var text = $"My Notes App - {status}";
        _trayIcon.Text = text.Length > 63 ? text.Substring(0, 63) : text;
    }

    private void CleanupTray()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }

    private void ExitApplication()
    {
        _isExiting = true;
        CancelBackgroundSync();
        FlushCurrentNoteToSqlite();
        CleanupTray();
        ActivityLog.Write("Application exiting");
        Application.Current.Shutdown();
    }

    /// <summary>Stops any in-flight sync or sign-in promptly when the app is shutting down.</summary>
    private void CancelBackgroundSync()
    {
        _periodicSyncTimer?.Stop();
        try
        {
            if (!_lifetimeCts.IsCancellationRequested)
                _lifetimeCts.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        FlushCurrentNoteToSqlite();

        if (!_isExiting && _settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            ShowTrayBalloonOnce();
        }
    }

    private void Window_Closed(object sender, EventArgs e)
    {
        CancelBackgroundSync();
        if (!_isExiting)
        {
            CleanupTray();
            Application.Current.Shutdown();
        }
    }

    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        var sfd = new SaveFileDialog
        {
            Title = "Save backup as",
            Filter = "Zip files (*.zip)|*.zip",
            FileName = $"NotesBackup_{DateTime.Now:yyyyMMdd_HHmmss}.zip"
        };
        if (sfd.ShowDialog() != true) return;

        try
        {
            FlushCurrentNoteToSqlite();
            BackupService.CreateBackupZip(sfd.FileName);
            ActivityLog.Write($"Backup created: {sfd.FileName}");
            MessageBox.Show($"Backup saved to:\n{sfd.FileName}", "Backup Complete",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ActivityLog.Write($"Backup failed: {ex.Message}");
            MessageBox.Show($"Backup failed:\n{ex.Message}", "Backup Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Select a backup zip to restore",
            Filter = "NotesSyncApp backup (*.zip)|*.zip"
        };
        if (ofd.ShowDialog() != true) return;

        var confirm = MessageBox.Show(this,
            "Restoring a backup replaces the notes and attachments currently on this computer.\n\n" +
            "A safety copy of the current data will be saved first.\n\nContinue?",
            "Restore backup", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _autoSaveTimer.Stop();
            _hasUnsavedUiEdits = false;

            var result = BackupService.RestoreFromBackupZip(ofd.FileName);

            _currentNote = null;
            _tagFilter = null;
            RefreshNotesList(selectNoteId: null);
            UpdateConflictButton();
            ResetPollBackoff();
            if (NotesListBox.Items.Count > 0) NotesListBox.SelectedIndex = 0;
            else LoadNoteIntoEditor(null);

            SyncStatusText.Text = $"Restored {result.NotesRestored} notes";
            MessageBox.Show(this,
                $"Restored {result.NotesRestored} note(s) and {result.AttachmentsRestored} attachment(s).\n\n" +
                $"A safety copy of your previous data was saved to:\n{result.SafetyBackupPath}",
                "Restore complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ActivityLog.Write($"Restore failed: {ex.Message}");
            MessageBox.Show(this, $"Restore failed:\n{ex.Message}", "Restore error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.Tag is not string mode) return;
        _store.SetSetting("Theme", mode);
        ThemeManager.Apply(mode);
        RefreshPreviewIfVisible();
        ActivityLog.Write($"Theme changed to {mode}");
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        FlushCurrentNoteToSqlite();
        var win = new SettingsWindow(_store, _settings, _syncService) { Owner = this };
        if (win.ShowDialog() == true)
        {
            _settings = AppSettings.Load(_store);
            ResetPollBackoff();
        }
    }

    private void ViewLog_Click(object sender, RoutedEventArgs e) => ShowLog();

    private void ShowLog()
    {
        var win = new LogWindow();
        if (IsVisible) win.Owner = this;
        win.ShowDialog();
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void UpdateGoogleUiState()
    {
        if (_syncService.IsConnected)
        {
            GoogleBtn.Content = "Disconnect Google Drive";
            SyncNowBtn.IsEnabled = true;
        }
        else
        {
            GoogleBtn.Content = "Connect Google Drive";
            SyncNowBtn.IsEnabled = false;
            SyncStatusText.Text = "Local only (Not signed in)";
        }
    }

    private void RefreshNotesList(string? selectNoteId)
    {
        var search = SearchBox.Text.Trim();

        // Unfiltered list only feeds the tag dropdown so the available tags stay stable while searching.
        RebuildTagFilter(_store.GetVisibleNotes());

        // Single search path: SQLite FTS5 (title, body and tags), then the in-memory tag filter.
        var notes = _store.GetVisibleNotes(search.Length == 0 ? null : search)
            .Where(n => _tagFilter == null || n.TagList.Contains(_tagFilter, StringComparer.OrdinalIgnoreCase))
            .ToList();

        var targetId = selectNoteId ?? _currentNote?.Id;

        NotesListBox.SelectionChanged -= NotesListBox_SelectionChanged;
        NotesListBox.ItemsSource = notes;

        if (targetId != null)
        {
            var match = notes.FirstOrDefault(n => n.Id == targetId);
            if (match != null) NotesListBox.SelectedItem = match;
        }

        NotesListBox.SelectionChanged += NotesListBox_SelectionChanged;
    }

    private void RebuildTagFilter(List<NoteItem> notes)
    {
        var tags = notes.SelectMany(n => n.TagList)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                        .ToList();

        int selectedIndex = 0;
        if (_tagFilter != null)
        {
            int found = tags.FindIndex(t => t.Equals(_tagFilter, StringComparison.OrdinalIgnoreCase));
            if (found >= 0) selectedIndex = found + 1;
            else _tagFilter = null;
        }

        _suppressTagFilterEvents = true;
        try
        {
            TagFilterBox.Items.Clear();
            TagFilterBox.Items.Add("All tags");
            foreach (var tag in tags) TagFilterBox.Items.Add(tag);
            TagFilterBox.SelectedIndex = selectedIndex;
        }
        finally
        {
            _suppressTagFilterEvents = false;
        }
    }

    private void TagFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTagFilterEvents) return;

        _tagFilter = TagFilterBox.SelectedIndex <= 0 ? null : TagFilterBox.SelectedItem as string;
        FlushCurrentNoteToSqlite();
        RefreshNotesList(_currentNote?.Id);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        FlushCurrentNoteToSqlite();
        RefreshNotesList(_currentNote?.Id);
    }

    private void NotesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        FlushCurrentNoteToSqlite();
        var selected = NotesListBox.SelectedItem as NoteItem;
        LoadNoteIntoEditor(selected?.Id);
    }

    private void LoadNoteIntoEditor(string? noteId)
    {
        _suppressEditorEvents = true;
        try
        {
            _currentNote = noteId != null ? _store.GetNoteById(noteId) : null;

            if (_currentNote == null || _currentNote.IsDeleted)
            {
                EditorPanel.IsEnabled = false;
                TitleBox.Text = "";
                TagsBox.Text = "";
                ContentBox.Text = "";
                LinksListBox.ItemsSource = null;
                AttachmentsListBox.ItemsSource = null;
                UpdateBacklinksButton();
                return;
            }

            EditorPanel.IsEnabled = true;
            TitleBox.Text = _currentNote.Title;
            TagsBox.Text = _currentNote.Tags;
            ContentBox.Text = _currentNote.Content;
            LinksListBox.ItemsSource = _currentNote.Links.ToList();
            AttachmentsListBox.ItemsSource = _currentNote.Attachments.ToList();
            UpdateBacklinksButton();
        }
        finally
        {
            _suppressEditorEvents = false;
            _hasUnsavedUiEdits = false;
            RefreshPreviewIfVisible();
        }
    }

    private void CaptureEditorIntoCurrentNote()
    {
        if (_currentNote == null) return;
        _currentNote.Title = TitleBox.Text;
        _currentNote.Content = ContentBox.Text;
        _currentNote.Tags = NoteItem.NormalizeTags(TagsBox.Text);
    }

    private void FlushCurrentNoteToSqlite()
    {
        _autoSaveTimer.Stop();
        if (_currentNote == null || !_hasUnsavedUiEdits) return;

        CaptureEditorIntoCurrentNote();
        _store.SaveNoteFromUi(_currentNote);
        _hasUnsavedUiEdits = false;
        ResetPollBackoff();

        SyncStatusText.Text = _syncService.IsConnected ? "Saved locally (Pending sync...)" : "Saved locally";
        RefreshNotesList(_currentNote.Id);
        UpdateConflictButton();
    }

    private void NoteEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEditorEvents || _currentNote == null) return;

        _hasUnsavedUiEdits = true;
        SyncStatusText.Text = "Editing...";
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private async Task TriggerBackgroundSyncAsync(bool isPeriodicPoll = false)
    {
        FlushCurrentNoteToSqlite();
        if (!_syncService.IsConnected) return;
        if (_lifetimeCts.IsCancellationRequested) return;

        SyncStatusText.Text = "Syncing with Google Drive...";
        UpdateTrayStatus("Syncing...");

        SyncResult result;
        try
        {
            result = await _syncService.SyncNowAsync(isPeriodicPoll, _lifetimeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_lifetimeCts.IsCancellationRequested) return;

        SyncStatusText.Text = result.Message;
        UpdateTrayStatus(result.Success ? "Synced" : "Sync failed");
        TransferBar.Visibility = Visibility.Collapsed;
        TransferText.Text = "";
        UpdateConflictButton();

        if (!result.Success && result.FailureKind == SyncFailureKind.Auth)
        {
            // Sign-in expired or access revoked: polling cannot recover, stop it and tell the user once.
            _periodicSyncTimer.Stop();
            ActivityLog.Write("Google sign-in expired - background sync stopped until you reconnect.");
            if (!isPeriodicPoll && !_authExpiredNotified)
            {
                _authExpiredNotified = true;
                MessageBox.Show(
                    "Your Google Drive sign-in expired or access was revoked.\n\n" +
                    "Click 'Connect Google Drive' to sign in again.",
                    "Google Drive sign-in needed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (isPeriodicPoll)
            ApplyIdleBackoff(result);
        else
            ResetPollBackoff();

        if (result.Success && (result.PulledChanges || result.PushedChanges))
        {
            var selectedId = _currentNote?.Id;
            RefreshNotesList(selectedId);

            if (!_hasUnsavedUiEdits)
            {
                var fresh = selectedId != null ? _store.GetNoteById(selectedId) : null;
                if (fresh != null && !fresh.IsDeleted &&
                    fresh.UpdatedAtUtc == _currentNote?.UpdatedAtUtc &&
                    fresh.Title == TitleBox.Text)
                {
                    _currentNote = fresh;
                    LinksListBox.ItemsSource = fresh.Links;
                    AttachmentsListBox.ItemsSource = fresh.Attachments;
                }
                else if (selectedId != null)
                {
                    LoadNoteIntoEditor(selectedId);
                }
                else if (NotesListBox.Items.Count > 0)
                {
                    NotesListBox.SelectedIndex = 0;
                }
            }
        }
    }

    /// <summary>
    /// Background polling slows down when nothing is happening: after three idle
    /// (or failed) periodic syncs the interval grows by 1.5x per idle poll, up to five
    /// minutes. Any local edit, manual sync or successful change resets it to the user's setting.
    /// </summary>
    private void ApplyIdleBackoff(SyncResult result)
    {
        bool progressed = result.Success && (result.PulledChanges || result.PushedChanges);
        if (progressed)
        {
            ResetPollBackoff();
            return;
        }

        _idlePollCount = Math.Min(_idlePollCount + 1, 10);
        if (_idlePollCount < 3) return;

        var baseSeconds = Math.Max(_settings.SyncIntervalSeconds, 15);
        var seconds = Math.Min(baseSeconds * Math.Pow(1.5, _idlePollCount - 2), MaxPollIntervalSeconds);
        _periodicSyncTimer.Interval = TimeSpan.FromSeconds(seconds);
    }

    private void ResetPollBackoff()
    {
        _idlePollCount = 0;
        if (_periodicSyncTimer != null)
            _periodicSyncTimer.Interval = TimeSpan.FromSeconds(_settings.SyncIntervalSeconds);
    }

    private async void SyncNow_Click(object sender, RoutedEventArgs e) =>
        await TriggerBackgroundSyncAsync();

    private void NewNote_Click(object sender, RoutedEventArgs e)
    {
        FlushCurrentNoteToSqlite();

        var note = new NoteItem { Title = "New Note", Content = "" };
        _store.SaveNoteFromUi(note);

        _tagFilter = null;
        SearchBox.Text = "";
        RefreshNotesList(note.Id);
        LoadNoteIntoEditor(note.Id);
        TitleBox.Focus();
        TitleBox.SelectAll();
        _ = TriggerBackgroundSyncAsync();
    }

    private async void DeleteNote_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNote == null) return;

        var confirm = MessageBox.Show($"Delete '{_currentNote.DisplayTitle}'?",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        _autoSaveTimer.Stop();
        _hasUnsavedUiEdits = false;
        _lastDeletedNoteId = _currentNote.Id;
        _store.SoftDeleteNote(_currentNote.Id);
        _currentNote = null;
        ShowUndoDelete(_lastDeletedNoteId);

        RefreshNotesList(selectNoteId: null);
        UpdateConflictButton();
        if (NotesListBox.Items.Count > 0) NotesListBox.SelectedIndex = 0;
        else LoadNoteIntoEditor(null);

        await TriggerBackgroundSyncAsync();
    }

    private void AddLink_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNote == null) return;

        var rawUrl = LinkUrlBox.Text.Trim();
        if (string.IsNullOrEmpty(rawUrl)) return;

        if (!rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            rawUrl = "https://" + rawUrl;

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show("Please enter a valid http or https URL.", "Invalid Link");
            return;
        }

        CaptureEditorIntoCurrentNote();
        _currentNote.Links.Add(new NoteLink
        {
            NoteId = _currentNote.Id,
            Title = LinkTitleBox.Text.Trim(),
            Url = uri.AbsoluteUri
        });
        _store.SaveNoteFromUi(_currentNote);
        _hasUnsavedUiEdits = false;

        LinkTitleBox.Text = "";
        LinkUrlBox.Text = "";
        LinksListBox.ItemsSource = _currentNote.Links.ToList();
        _ = TriggerBackgroundSyncAsync();
    }

    private void OpenLink_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not NoteLink link) return;
        if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
    }

    private void RemoveLink_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNote == null || (sender as Button)?.Tag is not NoteLink link) return;

        CaptureEditorIntoCurrentNote();
        _currentNote.Links.RemoveAll(l => l.Id == link.Id);
        _store.SaveNoteFromUi(_currentNote);
        _hasUnsavedUiEdits = false;

        LinksListBox.ItemsSource = _currentNote.Links.ToList();
        _ = TriggerBackgroundSyncAsync();
    }

    private void AttachFile_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNote == null) return;

        var dialog = new OpenFileDialog { Title = "Select a file to attach" };
        if (dialog.ShowDialog() != true) return;

        var attId = Guid.NewGuid().ToString();
        var safeName = LocalStore.SanitizeFileName(dialog.FileName);
        var destPath = Path.Combine(LocalStore.AttachmentsFolder, $"{attId}_{safeName}");
        File.Copy(dialog.FileName, destPath, overwrite: true);

        CaptureEditorIntoCurrentNote();
        _currentNote.Attachments.Add(new NoteAttachment
        {
            Id = attId,
            NoteId = _currentNote.Id,
            FileName = safeName,
            LocalPath = destPath
        });
        _store.SaveNoteFromUi(_currentNote);
        _hasUnsavedUiEdits = false;

        AttachmentsListBox.ItemsSource = _currentNote.Attachments.ToList();
        _ = TriggerBackgroundSyncAsync();
    }

    private void OpenAttachment_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not NoteAttachment att) return;

        if (File.Exists(att.LocalPath))
            Process.Start(new ProcessStartInfo(att.LocalPath) { UseShellExecute = true });
        else if (!string.IsNullOrEmpty(att.WebViewLink))
            Process.Start(new ProcessStartInfo(att.WebViewLink) { UseShellExecute = true });
        else
            MessageBox.Show("Attachment is not available locally yet. Click Sync Now.");
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNote == null || (sender as Button)?.Tag is not NoteAttachment att) return;

        CaptureEditorIntoCurrentNote();
        _currentNote.Attachments.RemoveAll(a => a.Id == att.Id);
        _store.SaveNoteFromUi(_currentNote);
        _hasUnsavedUiEdits = false;

        AttachmentsListBox.ItemsSource = _currentNote.Attachments.ToList();
        _ = TriggerBackgroundSyncAsync();
    }

    private async void GoogleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_syncService.IsConnected)
        {
            _periodicSyncTimer.Stop();
            _syncService.Disconnect();
            UpdateGoogleUiState();
            ActivityLog.Write("Disconnected from Google Drive");
            return;
        }

        var credsPath = GoogleDriveSyncService.FindCredentialsFile();
        if (credsPath == null)
        {
            var picker = new OpenFileDialog
            {
                Title = "Select your Google OAuth credentials.json file",
                Filter = "JSON files (*.json)|*.json"
            };
            if (picker.ShowDialog() != true) return;

            var problem = GoogleCredentials.ValidateFile(picker.FileName);
            if (problem != null)
            {
                MessageBox.Show($"That file cannot be used for Google sign-in:\n{problem}",
                    "Google Sign-In", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            File.Copy(picker.FileName, LocalStore.SavedCredentialsPath, overwrite: true);
            credsPath = LocalStore.SavedCredentialsPath;
        }

        try
        {
            GoogleBtn.IsEnabled = false;
            SyncStatusText.Text = "Waiting for Google sign-in in browser...";
            ActivityLog.Write("Connecting to Google Drive");
            await _syncService.ConnectAsync(credsPath, _lifetimeCts.Token);
            _authExpiredNotified = false;
            UpdateGoogleUiState();
            _periodicSyncTimer.Start();
            await TriggerBackgroundSyncAsync();
        }
        catch (OperationCanceledException)
        {
            // App is closing while the sign-in was in progress.
        }
        catch (Exception ex)
        {
            ActivityLog.Write($"Google connect error: {ex.Message}");
            MessageBox.Show($"Google Drive connection failed:\n{ex.Message}", "Google Sign-In Error");
            UpdateGoogleUiState();
        }
        finally
        {
            GoogleBtn.IsEnabled = true;
        }
    }
}