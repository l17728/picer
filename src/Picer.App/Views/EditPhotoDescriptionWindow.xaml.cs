using System.Windows;

namespace Picer.App.Views;

public partial class EditPhotoDescriptionWindow : Window
{
    private readonly Func<string, string[], Task> _save;
    private bool _saving;

    public EditPhotoDescriptionWindow(string description, IReadOnlyList<string> people, Func<string, string[], Task> save)
    {
        InitializeComponent();
        _save = save;
        DescriptionText.Text = description;
        PeopleText.Text = string.Join(Environment.NewLine, people);
        Loaded += (_, _) => DescriptionText.Focus();
        Closing += (_, args) => { if (_saving) args.Cancel = true; };
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving) return;
        _saving = true;
        IsEnabled = false;
        SaveError.Text = "";
        try
        {
            await _save(DescriptionText.Text, PeopleText.Text.Split(
                ['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            _saving = false;
            DialogResult = true;
        }
        catch (Exception exception)
        {
            SaveError.Text = $"保存失败，输入已保留。{exception.Message}";
        }
        finally
        {
            _saving = false;
            IsEnabled = true;
        }
    }
}
