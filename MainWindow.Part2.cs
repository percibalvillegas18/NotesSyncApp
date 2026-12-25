using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace NotesSyncApp;

public partial class MainWindow
{
    private bool _previewReady;

    private void OnTransferProgress(TransferProgress p)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (p.Completed)
            {
                TransferBar.Visibility = Visibility.Collapsed;
                TransferText.Text = $"Uploaded {p.FileName}";
                return;
            }

            TransferBar.Visibility = Visibility.Visible;
            TransferBar.Value = p.TotalBytes > 0 ? p.BytesDone * 100.0 / p.TotalBytes : 0;
            TransferText.Text = $"Uploading {p.FileName}: {FormatBytes(p.BytesDone)} of {FormatBytes(p.TotalBytes)}";
        }));
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024 * 1024 ? $"{bytes / 1024.0 / 1024 / 1024:0.0} GB"
        : bytes >= 1024L * 1024 ? $"{bytes / 1024.0 / 1024:0.0} MB"
        : bytes >= 1024 ? $"{bytes / 1024.0:0} KB"
        : $"{bytes} B";

    private async void PreviewToggle_Click(object sender, RoutedEventArgs e)
    {
        bool showPreview = PreviewToggle.IsChecked == true;

        if (showPreview)
        {
            PreviewWebView.Visibility = Visibility.Visible;
            ContentBox.Visibility = Visibility.Collapsed;

            try
            {
                await EnsurePreviewReadyAsync();
                RenderPreview();
            }
            catch (Exception ex)
            {
                ActivityLog.Write($"Markdown preview failed: {ex.Message}");
                PreviewToggle.IsChecked = false;
                PreviewWebView.Visibility = Visibility.Collapsed;
                ContentBox.Visibility = Visibility.Visible;

                MessageBox.Show(
                    "The Markdown preview needs the Microsoft Edge WebView2 Runtime.\n\n" +
                    "Download it from https://developer.microsoft.com/microsoft-edge/webview2/\n\n" +
                    ex.Message,
                    "Preview unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        PreviewWebView.Visibility = Visibility.Collapsed;
        ContentBox.Visibility = Visibility.Visible;
        ContentBox.Focus();
    }

    private async Task EnsurePreviewReadyAsync()
    {
        if (_previewReady) return;

        var userData = Path.Combine(LocalStore.AppDataRoot, "WebView2");
        Directory.CreateDirectory(userData);

        var env = await CoreWebView2Environment.CreateAsync(null, userData);
        await PreviewWebView.EnsureCoreWebView2Async(env);

        PreviewWebView.CoreWebView2.NavigationStarting += (_, args) =>
        {
            if (args.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                args.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return;

            args.Cancel = true;

            // [[wiki links]] are rendered as notesync:// links: open the note, never the web.
            var wikiTarget = WikiLinks.TargetFromUri(args.Uri);
            if (wikiTarget != null)
            {
                HandleWikiLink(wikiTarget);
                return;
            }

            OpenInBrowser(args.Uri);
        };

        PreviewWebView.CoreWebView2.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;

            var wikiTarget = WikiLinks.TargetFromUri(args.Uri);
            if (wikiTarget != null)
            {
                HandleWikiLink(wikiTarget);
                return;
            }

            OpenInBrowser(args.Uri);
        };

        _previewReady = true;
    }

    private void HandleWikiLink(string title)
    {
        // Called from a WebView2 event while the preview is still rendering - hop to the dispatcher
        // and only act while the preview is still the visible tab.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (PreviewToggle.IsChecked == true)
                OpenNoteByTitle(title);
        }));
    }

    private void RenderPreview()
    {
        if (!_previewReady || PreviewWebView.CoreWebView2 == null) return;

        var html = MarkdownRenderer.ToHtmlDocument(ContentBox.Text, ThemeManager.IsDark);
        PreviewWebView.NavigateToString(html);
    }

    private void RefreshPreviewIfVisible()
    {
        if (PreviewToggle.IsChecked == true)
            RenderPreview();
    }

    private static void OpenInBrowser(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
    }

    private void ShowConflicts_Click(object sender, RoutedEventArgs e)
    {
        FlushCurrentNoteToSqlite();

        var win = new ConflictWindow(_store) { Owner = this };
        win.ShowDialog();

        if (win.ChangesMade)
        {
            ReloadAfterExternalChange();
            _ = TriggerBackgroundSyncAsync();
        }

        UpdateConflictButton();
    }

    private void UpdateConflictButton()
    {
        int count = _store.GetConflictCopies().Count;
        ConflictsBtn.Content = count > 0 ? $"Conflicts ({count})" : "Conflicts";
    }

    private void ReloadAfterExternalChange()
    {
        RefreshNotesList(_currentNote?.Id);

        if (NotesListBox.SelectedItem is NoteItem selected)
            LoadNoteIntoEditor(selected.Id);
        else if (NotesListBox.Items.Count > 0)
            NotesListBox.SelectedIndex = 0;
        else
            LoadNoteIntoEditor(null);
    }
}