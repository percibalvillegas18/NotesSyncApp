using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace NotesSyncApp;

// Phase 3 (UX): undo delete, quick open, backlinks, Markdown export / import.
public partial class MainWindow
{
    private string? _lastDeletedNoteId;
    private DispatcherTimer? _undoHideTimer;

    // ---- Undo delete ----

    private void ShowUndoDelete(string noteId)
    {
        _lastDeletedNoteId = noteId;
        UndoDeleteBtn.Visibility = Visibility.Visible;

        if (_undoHideTimer == null)
        {
            _undoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _undoHideTimer.Tick += (_, _) => HideUndoDelete();
        }
        _undoHideTimer.Stop();
        _undoHideTimer.Start();
    }

    private void HideUndoDelete()
    {
        _undoHideTimer?.Stop();
        _lastDeletedNoteId = null;
        UndoDeleteBtn.Visibility = Visibility.Collapsed;
    }

    private async void UndoDelete_Click(object sender, RoutedEventArgs e)
    {
        var noteId = _lastDeletedNoteId;
        HideUndoDelete();
        if (noteId == null || !_store.RestoreNote(noteId)) return;

        ActivityLog.Write("Note deletion undone");
        _tagFilter = null;
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        RefreshNotesList(noteId);
        if ((NotesListBox.SelectedItem as NoteItem)?.Id != noteId)
            LoadNoteIntoEditor(noteId);
        UpdateConflictButton();
        await TriggerBackgroundSyncAsync();
    }

    // ---- Nav helpers (quick open, backlinks, wiki links) ----

    private void OpenNote(string noteId)
    {
        var note = _store.GetNoteById(noteId);
        if (note == null || note.IsDeleted) return;

        FlushCurrentNoteToSqlite();

        _tagFilter = null;
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        RefreshNotesList(noteId);

        if ((NotesListBox.SelectedItem as NoteItem)?.Id != noteId)
            LoadNoteIntoEditor(noteId);
    }

    private void OpenNoteByTitle(string title)
    {
        var key = (title ?? "").Trim();
        if (key.Length == 0) return;

        FlushCurrentNoteToSqlite();
        var match = _store.GetVisibleNotes()
            .FirstOrDefault(n => string.Equals(n.Title.Trim(), key, StringComparison.OrdinalIgnoreCase));

        if (match != null)
        {
            OpenNote(match.Id);
            return;
        }

        var create = MessageBox.Show(this,
            $"There is no note titled '{key}' yet.\n\nCreate it now?",
            "Note not found", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (create != MessageBoxResult.Yes) return;

        var note = new NoteItem { Title = key, Content = "" };
        _store.SaveNoteFromUi(note);
        ActivityLog.Write($"Note created from link: {key}");
        OpenNote(note.Id);
    }

    private void QuickOpen_Click(object sender, RoutedEventArgs e) => ShowQuickOpen();

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Control && (key == Key.K || key == Key.P))
        {
            e.Handled = true;
            ShowQuickOpen();
        }
    }

    private void ShowQuickOpen()
    {
        FlushCurrentNoteToSqlite();
        var win = new QuickOpenWindow(_store) { Owner = this };
        if (win.ShowDialog() == true && win.SelectedNoteId != null)
            OpenNote(win.SelectedNoteId);
    }

    // ---- Backlinks ----

    private void UpdateBacklinksButton()
    {
        if (_currentNote == null || _currentNote.IsDeleted)
        {
            BacklinksBtn.Content = "Backlinks";
            BacklinksBtn.IsEnabled = false;
            return;
        }

        int count = WikiLinks.FindBacklinks(_store.GetVisibleNotes(), _currentNote).Count;
        BacklinksBtn.Content = count > 0 ? $"Backlinks ({count})" : "Backlinks";
        BacklinksBtn.IsEnabled = count > 0;
    }

    private void Backlinks_Click(object sender, RoutedEventArgs e)
    {
        if (_currentNote == null) return;
        FlushCurrentNoteToSqlite();

        var current = _store.GetNoteById(_currentNote.Id) ?? _currentNote;
        var win = new BacklinksWindow(_store, current.Id) { Owner = this };
        if (win.ShowDialog() == true && win.SelectedNoteId != null)
            OpenNote(win.SelectedNoteId);
    }

    // ---- Recently deleted ----

    private void RecentlyDeleted_Click(object sender, RoutedEventArgs e)
    {
        FlushCurrentNoteToSqlite();
        var win = new TrashWindow(_store) { Owner = this };
        win.ShowDialog();
        if (!win.ChangesMade) return;

        var targetId = win.LastRestoredNoteId ?? _currentNote?.Id;
        RefreshNotesList(targetId);
        if (targetId != null && (NotesListBox.SelectedItem as NoteItem)?.Id != targetId)
            LoadNoteIntoEditor(targetId);
        UpdateConflictButton();
        _ = TriggerBackgroundSyncAsync();
    }

    // ---- Markdown export / import ----

    private void ExportMarkdown_Click(object sender, RoutedEventArgs e)
    {
        FlushCurrentNoteToSqlite();

        var notes = _store.GetVisibleNotes();
        if (notes.Count == 0)
        {
            MessageBox.Show(this, "There are no notes to export.", "Export notes",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        using var dialog = new WinForms.FolderBrowserDialog
        {
            Description = $"Choose a folder for {notes.Count} Markdown file(s)",
            UseDescriptionForTitle = true
        };
        if (dialog.ShowDialog() != WinForms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;

        try
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var note in notes)
            {
                var name = MarkdownExchange.MakeUnique(MarkdownExchange.FileNameFor(note), taken);
                taken.Add(name);
                File.WriteAllText(Path.Combine(dialog.SelectedPath, name), MarkdownExchange.ToMarkdown(note), Encoding.UTF8);
            }

            ActivityLog.Write($"Exported {notes.Count} note(s) as Markdown to {dialog.SelectedPath}");
            MessageBox.Show(this, $"Exported {notes.Count} note(s) to:\n{dialog.SelectedPath}",
                "Export complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ActivityLog.Write($"Markdown export failed: {ex.Message}");
            MessageBox.Show(this, $"Export failed:\n{ex.Message}", "Export error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ImportMarkdown_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Import Markdown files",
            Filter = "Markdown files (*.md;*.markdown)|*.md;*.markdown|Text files (*.txt)|*.txt|All files (*.*)|*.*",
            Multiselect = true
        };
        if (ofd.ShowDialog(this) != true || ofd.FileNames.Length == 0) return;

        FlushCurrentNoteToSqlite();

        var imported = new List<NoteItem>();
        var failures = new List<string>();
        foreach (var file in ofd.FileNames)
        {
            try
            {
                var text = File.ReadAllText(file);
                var note = MarkdownExchange.FromMarkdown(Path.GetFileNameWithoutExtension(file), text);
                _store.SaveNoteFromUi(note);
                imported.Add(note);
            }
            catch (Exception ex)
            {
                failures.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        if (imported.Count == 0)
        {
            MessageBox.Show(this, "No notes were imported.\n\n" + string.Join("\n", failures), "Import failed",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ActivityLog.Write($"Imported {imported.Count} Markdown note(s)");
        _tagFilter = null;
        if (SearchBox.Text.Length > 0) SearchBox.Text = "";
        RefreshNotesList(imported[0].Id);
        if ((NotesListBox.SelectedItem as NoteItem)?.Id != imported[0].Id)
            LoadNoteIntoEditor(imported[0].Id);
        await TriggerBackgroundSyncAsync();

        var message = $"Imported {imported.Count} note(s).";
        if (failures.Count > 0) message += "\n\nCould not import:\n" + string.Join("\n", failures);
        MessageBox.Show(this, message, "Import complete", MessageBoxButton.OK,
            failures.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }
}
