using System.Windows;

namespace Picer.App.Views;

public partial class EditPhotoDescriptionWindow : Window
{
    private readonly Func<string, string[], CancellationToken, Task> _save;
    private CancellationTokenSource? _saveCancellation;
    private bool _closeRequested;

    public EditPhotoDescriptionWindow(string description, IReadOnlyList<string> people, Func<string, string[], CancellationToken, Task> save)
    {
        InitializeComponent();
        _save = save;
        DescriptionText.Text = description;
        PeopleText.Text = string.Join(Environment.NewLine, people);
        Loaded += (_, _) => DescriptionText.Focus();
        Closing += (_, args) =>
        {
            if (_saveCancellation is not { } pending) return;
            args.Cancel = true;
            _closeRequested = true;
            SaveError.Text = "正在取消等待。如写入已开始，将等待本次写入结束。";
            pending.Cancel();
        };
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saveCancellation is not null) return;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _saveCancellation = cancellation;
        _closeRequested = false;
        SaveButton.IsEnabled = false;
        DescriptionText.IsReadOnly = true;
        PeopleText.IsReadOnly = true;
        SaveError.Text = "正在保存，可以取消等待。";
        var saved = false;
        try
        {
            await _save(DescriptionText.Text, PeopleText.Text.Split(
                ['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), cancellation.Token);
            saved = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SaveError.Text = "等待写入超时，输入已保留。请重试保存。";
        }
        catch (Exception exception)
        {
            Picer.Core.Logging.AppLogger.Warn("Photo description save failed; errorType=" + exception.GetType().Name);
            SaveError.Text = $"保存失败，输入已保留。{exception.Message}";
        }
        finally
        {
            _saveCancellation = null;
            SaveButton.IsEnabled = true;
            DescriptionText.IsReadOnly = false;
            PeopleText.IsReadOnly = false;
        }
        if (saved) DialogResult = true;
        else if (_closeRequested) Close();
    }
}
