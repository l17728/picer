using System.Windows;
using System.Windows.Controls;
using Picer.App.Views;

namespace Picer.E2E;

public sealed class PhotoDescriptionEditorTests
{
    [Fact]
    public async Task ClosingCancelsASaveWaitingForTheDatabase()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                CancellationToken queued = default;
                var window = new EditPhotoDescriptionWindow("待保存描述", [], (_, _, token) =>
                {
                    queued = token;
                    return Task.Delay(Timeout.InfiniteTimeSpan, token);
                });
                window.Loaded += (_, _) =>
                {
                    ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(window.IsEnabled);
                    window.Close();
                };
                Assert.False(window.ShowDialog());
                Assert.True(queued.IsCancellationRequested);
                completion.TrySetResult();
            }
            catch (Exception exception) { completion.TrySetException(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task SavesEditedDescriptionAndNamesWithoutFaceSelection()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var saved = false;
                var window = new EditPhotoDescriptionWindow("原描述", ["已有人员"], (description, people, _) =>
                {
                    Assert.Equal("手动描述", description);
                    Assert.Equal(new[] { "已有人员", "补充人员" }, people);
                    saved = true;
                    return Task.CompletedTask;
                });
                window.Loaded += (_, _) =>
                {
                    ((TextBox)window.FindName("DescriptionText")).Text = "手动描述";
                    ((TextBox)window.FindName("PeopleText")).Text = "已有人员\r\n补充人员";
                    ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!saved)
                    {
                        var error = ((TextBlock)window.FindName("SaveError")).Text;
                        window.Close();
                        completion.TrySetException(new InvalidOperationException(error));
                    }
                };
                Assert.True(window.ShowDialog());
                Assert.True(saved);
                completion.TrySetResult();
            }
            catch (Exception exception) { completion.TrySetException(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
