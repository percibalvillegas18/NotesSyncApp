using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace NotesSyncApp;

public partial class ConflictWindow : Window
{
    private readonly LocalStore _store;
    private NoteItem? _copy;
    private NoteItem? _original;

    public bool ChangesMade { get; private set; }

    public ConflictWindow(LocalStore store)
    {
        InitializeComponent();
        _store = store;
        Reload();
    }

    private void Reload()
    {
        var copies = _store.GetConflictCopies();
        ConflictList.ItemsSource = copies;

        if (copies.Count == 0)
            ShowEmptyState();
        else
            ConflictList.SelectedIndex = 0;
    }

    private void ConflictList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _copy = ConflictList.SelectedItem as NoteItem;
        if (_copy == null)
        {
            ShowEmptyState();
            return;
        }

        _original = _copy.ConflictOf != null ? _store.GetNoteById(_copy.ConflictOf) : null;

        CopyInfo.Text = $"Title: {_copy.DisplayTitle}   -   Last edited: {_copy.DisplayUpdated}";
        OriginalInfo.Text = _original == null
            ? "The original note no longer exists."
            : $"Title: {_original.DisplayTitle}   -   Last edited: {_original.DisplayUpdated}";

        CopyBox.Text = _copy.Content;
        OriginalBox.Text = _original?.Content ?? "";
        ShowDiff();

        SetButtonsEnabled(true);
    }

    private void ShowEmptyState()
    {
        _copy = null;
        _original = null;
        CopyInfo.Text = "";
        OriginalInfo.Text = "";
        CopyBox.Text = "";
        OriginalBox.Text = "";
        DiffHeader.Text = "";
        DiffBox.Text = "No conflicts. Everything is in sync.";
        SetButtonsEnabled(false);
    }

    private void SetButtonsEnabled(bool enabled)
    {
        KeepOriginalBtn.IsEnabled = enabled;
        KeepCopyBtn.IsEnabled = enabled;
        KeepBothBtn.IsEnabled = enabled;
    }

    private void KeepOriginal_Click(object sender, RoutedEventArgs e) =>
        Resolve(ConflictChoice.KeepOriginal,
            "Discard this device's edits and keep the version from Google Drive?");

    private void KeepCopy_Click(object sender, RoutedEventArgs e) =>
        Resolve(ConflictChoice.KeepConflictCopy,
            "Replace the original note's text, title, tags and links with this device's version?");

    private void KeepBoth_Click(object sender, RoutedEventArgs e) =>
        Resolve(ConflictChoice.KeepBoth,
            "Keep both versions as separate notes?");

    private void Resolve(ConflictChoice choice, string question)
    {
        if (_copy == null) return;

        if (MessageBox.Show(this, question, "Resolve conflict",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _store.ResolveConflict(_copy.Id, choice);
        ActivityLog.Write($"Conflict resolved ({choice}): {_copy.DisplayTitle}");
        ChangesMade = true;
        Reload();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Line-by-line diff between the Drive version (old) and this device's copy (new):
    /// '-' marks lines only in the Google Drive version, '+' lines only on this device.
    /// Title and tag differences are listed first.
    /// </summary>
    private void ShowDiff()
    {
        if (_copy == null) return;

        var meta = new List<string>();
        if (_original != null)
        {
            if ((_copy.Title ?? "") != _original.Title)
                meta.Add($"Title: \"{_original.Title}\"  ->  \"{_copy.Title}\"");
            if ((_copy.Tags ?? "") != _original.Tags)
                meta.Add($"Tags: \"{_original.Tags}\"  ->  \"{_copy.Tags}\"");
        }

        var diff = TextDiff.Unified(OriginalBox.Text, CopyBox.Text);
        if (diff.Count == 0)
        {
            DiffHeader.Text = meta.Count == 0
                ? "No differences found"
                : "Text is identical - only the title or tags differ";
            DiffBox.Text = meta.Count == 0
                ? "The text, title and tags are the same in both versions. Links or attachments may still differ."
                : string.Join("\n", meta);
            return;
        }

        DiffHeader.Text = "Changes  ( - only in the Google Drive version,  + only on this device )";
        var body = TextDiff.ToText(diff);
        DiffBox.Text = meta.Count > 0 ? string.Join("\n", meta) + "\n\n" + body : body;
    }
}