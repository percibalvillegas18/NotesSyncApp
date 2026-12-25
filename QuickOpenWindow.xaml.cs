using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NotesSyncApp;

public partial class QuickOpenWindow : Window
{
    private readonly LocalStore _store;

    public string? SelectedNoteId { get; private set; }

    public QuickOpenWindow(LocalStore store)
    {
        InitializeComponent();
        _store = store;
        Loaded += (_, _) =>
        {
            SearchInput.Focus();
            ApplyFilter();
        };
    }

    private void ApplyFilter()
    {
        var query = SearchInput.Text.Trim();
        var notes = _store.GetVisibleNotes(query.Length == 0 ? null : query);
        ResultsList.ItemsSource = notes;
        if (notes.Count > 0) ResultsList.SelectedIndex = 0;
    }

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void Accept()
    {
        if (ResultsList.SelectedItem is not NoteItem note) return;
        SelectedNoteId = note.Id;
        DialogResult = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                DialogResult = false;
                e.Handled = true;
                break;
            case Key.Enter:
                Accept();
                e.Handled = true;
                break;
            case Key.Down:
                MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        int count = ResultsList.Items.Count;
        if (count == 0) return;

        int index = ResultsList.SelectedIndex < 0 ? 0 : ResultsList.SelectedIndex + delta;
        index = Math.Max(0, Math.Min(index, count - 1));
        ResultsList.SelectedIndex = index;
        ResultsList.ScrollIntoView(ResultsList.SelectedItem);
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Accept();
}
