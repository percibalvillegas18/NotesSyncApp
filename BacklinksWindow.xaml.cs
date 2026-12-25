using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NotesSyncApp;

public partial class BacklinksWindow : Window
{
    public string? SelectedNoteId { get; private set; }

    public BacklinksWindow(LocalStore store, string noteId)
    {
        InitializeComponent();

        var target = store.GetNoteById(noteId);
        var links = target == null
            ? new List<NoteItem>()
            : WikiLinks.FindBacklinks(store.GetVisibleNotes(), target);

        BacklinksList.ItemsSource = links;
        HeaderText.Text = target == null
            ? "The note could not be found."
            : links.Count == 0
                ? $"No notes link to \"{target.DisplayTitle}\" yet. Add a [[{target.Title}]] link inside another note."
                : $"{links.Count} note(s) link to \"{target.DisplayTitle}\":";

        OpenBtn.IsEnabled = links.Count > 0;
        if (links.Count > 0) BacklinksList.SelectedIndex = 0;
    }

    private void BacklinksList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        OpenBtn.IsEnabled = BacklinksList.SelectedItem is NoteItem;

    private void BacklinksList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Accept();

    private void Open_Click(object sender, RoutedEventArgs e) => Accept();

    private void Accept()
    {
        if (BacklinksList.SelectedItem is not NoteItem note) return;
        SelectedNoteId = note.Id;
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
