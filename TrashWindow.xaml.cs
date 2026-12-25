using System.Windows;
using System.Windows.Controls;

namespace NotesSyncApp;

public partial class TrashWindow : Window
{
    private readonly LocalStore _store;

    /// <summary>True when a note was restored or permanently removed, so the main list must refresh.</summary>
    public bool ChangesMade { get; private set; }

    /// <summary>The most recently restored note, so the main window can select it.</summary>
    public string? LastRestoredNoteId { get; private set; }

    public TrashWindow(LocalStore store)
    {
        InitializeComponent();
        _store = store;
        Reload();
    }

    private void Reload()
    {
        var notes = _store.GetRecentlyDeletedNotes();
        DeletedList.ItemsSource = notes;

        bool any = notes.Count > 0;
        EmptyText.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        DeletedList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;

        if (any) DeletedList.SelectedIndex = 0;
        else ShowPreview(null);
    }

    private void DeletedList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ShowPreview(DeletedList.SelectedItem as NoteItem);

    private void ShowPreview(NoteItem? note)
    {
        RestoreBtn.IsEnabled = note != null;
        PurgeBtn.IsEnabled = note != null;
        PreviewBox.Text = note?.Content ?? "";
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (DeletedList.SelectedItem is not NoteItem note) return;
        if (!_store.RestoreNote(note.Id)) return;

        LastRestoredNoteId = note.Id;
        ChangesMade = true;
        ActivityLog.Write($"Note restored from Recently deleted: {note.DisplayTitle}");
        Reload();
    }

    private void Purge_Click(object sender, RoutedEventArgs e)
    {
        if (DeletedList.SelectedItem is not NoteItem note) return;

        var confirm = MessageBox.Show(this,
            $"Permanently delete '{note.DisplayTitle}' from this computer?\n\nThis cannot be undone.",
            "Delete permanently", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        if (!_store.PurgeNote(note.Id)) return;

        ChangesMade = true;
        ActivityLog.Write($"Note permanently deleted: {note.DisplayTitle}");
        Reload();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
