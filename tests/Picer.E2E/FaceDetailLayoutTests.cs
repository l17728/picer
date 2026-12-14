using System.IO;
using System.Windows;
using System.Windows.Controls;
using Picer.App.Views;
using Picer.Core.Data;
using Picer.Core.Models;
using Picer.Core.People;
using Picer.Core.Vision;

namespace Picer.E2E;

public sealed class FaceDetailLayoutTests
{
    [Fact]
    public async Task OriginalPhotoFitsAvailableAreaAndDisplaysSourceFileName()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var database = new PicerDatabase(":memory:");
                var image = new ImageRecord { Path = @"\\Picer-test\G$\照片\合照 01.jpg" };
                var window = new FaceDetailWindow(image, new VisionAnalysisRepository(database), new PeopleService(database));
                try
                {
                    var content = (FrameworkElement)window.Content;
                    var stage = (FrameworkElement)window.FindName("ImageStage");
                    var fileName = (TextBox)window.FindName("FileName");
                    stage.Width = 400;
                    stage.Height = 200;
                    Assert.Equal(Path.GetFileName(image.Path), fileName.Text);
                    Assert.True(fileName.IsReadOnly);

                    var small = Arrange(800, 520);
                    var large = Arrange(1200, 760);
                    Assert.True(small.Width > stage.Width);
                    Assert.True(large.Width > small.Width);
                    Assert.Equal(2, large.Width / large.Height, 6);
                    Assert.True(large.Width <= 1200 && large.Height <= 760);

                    Rect Arrange(double width, double height)
                    {
                        content.Measure(new Size(width, height));
                        content.Arrange(new Rect(0, 0, width, height));
                        return stage.TransformToAncestor(content).TransformBounds(new Rect(stage.RenderSize));
                    }
                }
                finally { window.Close(); }
                completion.SetResult();
            }
            catch (Exception exception) { completion.SetException(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
