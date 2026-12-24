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
        DiffText.Text = BuildDiffSummary(CopyBox.Text, OriginalBox.Text);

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
        DiffText.Text = "No conflicts. Everything is in sync.";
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

    private static string BuildDiffSummary(string copyText, string originalText)
    {
        static List<string> Lines(string s) => s.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();

        var copyLines = Lines(copyText);
        var originalLines = Lines(originalText);
        var onlyInCopy = copyLines.Except(originalLines).ToList();
        var onlyInOriginal = originalLines.Except(copyLines).ToList();

        if (onlyInCopy.Count == 0 && onlyInOriginal.Count == 0)
            return "The text is the same in both versions. Titles, tags, links or attachments may still differ.";

        var sb = new StringBuilder();
        sb.AppendLine($"Lines only in conflict copy ({onlyInCopy.Count}):");
        foreach (var line in onlyInCopy.Take(5)) sb.AppendLine("  + " + line);
        sb.AppendLine($"Lines only in original ({onlyInOriginal.Count}):");
        foreach (var line in onlyInOriginal.Take(5)) sb.AppendLine("  - " + line);
        return sb.ToString().TrimEnd();
    }
}