using System.Windows;

namespace NotesSyncApp;

public partial class LogWindow : Window
{
    public LogWindow()
    {
        InitializeComponent();
        LogPathText.Text = $"Log file: {ActivityLog.LogPath}";
        Refresh();
    }

    private void Refresh()
    {
        LogTextBox.Text = ActivityLog.ReadAll();
        LogTextBox.ScrollToEnd();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Clear all log entries?", "Confirm", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes) return;
        ActivityLog.Clear();
        Refresh();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}