using Picer.App.Infrastructure;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Picer.Core.Models;
using Picer.Core.People;
using Picer.Core.Vision;

namespace Picer.App.Views;

public partial class FaceDetailWindow : Window
{
    private readonly ImageRecord _image;
    private readonly VisionAnalysisRepository _repository;
    private readonly PeopleService _people;
    private readonly long? _initialFaceId;
    private readonly Dictionary<long, Rectangle> _rectangles = [];
    private readonly CancellationTokenSource _closed = new();

    public FaceDetailWindow(ImageRecord image, VisionAnalysisRepository repository, PeopleService people, long? initialFaceId = null)
    {
        InitializeComponent();
        _image = image;
        FileName.Text = System.IO.Path.GetFileName(image.Path);
        _repository = repository;
        _people = people;
        _initialFaceId = initialFaceId;
        Closed += (_, _) => _closed.Cancel();
        Loaded += async (_, _) =>
        {
            try { await InitializeAsync(); }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
            catch (Exception exception) { Status.Text = "加载失败：" + exception.Message; }
        };
    }

    private void CopyFileName_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(FileName.Text);
            CopyStatus.Text = "已复制";
        }
        catch (ExternalException)
        {
            CopyStatus.Text = "剪贴板暂不可用，请重试";
        }
    }

    private async Task InitializeAsync()
    {
        Status.Text = "正在加载原图…";
        await LoadPhotoAsync();
        Status.Text = "原图已显示，正在加载人物和人脸…";
        var people = await UiWork.ReadSnapshotAsync("FaceDetail.People", _repository.Database,
            reader => new PeopleService(reader).GetAll().ToArray(), _closed.Token);
        PersonPicker.ItemsSource = people;
        await RefreshFacesAsync();
        Status.Text = "就绪";
    }

    private async Task LoadPhotoAsync()
    {
        var path = AppServices.ServiceMode && AppServices.Gateway is Picer.Core.Gateway.IMediaAssetGateway media
            ? await Services.SharedImageAssets.GetAsync(media, _image.Id, _image.Path, _image.ContentSha256 ?? _image.Sha256, false, _closed.Token)
            : _image.Path;
        var bitmap = await Task.Run(() =>
        {
            using var stream = System.IO.File.OpenRead(path);
            var value = new BitmapImage();
            value.BeginInit();
            value.CacheOption = BitmapCacheOption.OnLoad;
            value.DecodePixelWidth = 1600;
            value.StreamSource = stream;
            value.EndInit();
            value.Freeze();
            return value;
        }, _closed.Token);
        _closed.Token.ThrowIfCancellationRequested();
        Photo.Source = bitmap;
        ImageStage.Width = bitmap.PixelWidth;
        ImageStage.Height = bitmap.PixelHeight;
        FaceCanvas.Width = bitmap.PixelWidth;
        FaceCanvas.Height = bitmap.PixelHeight;
    }

    private async Task RefreshFacesAsync()
    {
        var faces = await UiWork.ReadSnapshotAsync("FaceDetail.Faces", _repository.Database,
            reader => new VisionAnalysisRepository(reader).GetFaces(_image.Id).Select(face => new FaceDetailItem(face)).ToArray(), _closed.Token);
        FaceList.ItemsSource = faces;
        FaceCanvas.Children.Clear();
        _rectangles.Clear();
        foreach (var item in faces)
        {
            var box = item.Record.Box;
            var rectangle = new Rectangle
            {
                Width = box.Width * ImageStage.Width,
                Height = box.Height * ImageStage.Height,
                Stroke = item.Record.AssignmentState == "confirmed" ? Brushes.LimeGreen : Brushes.Orange,
                StrokeThickness = Math.Max(2, ImageStage.Width / 600),
                Fill = Brushes.Transparent,
                ToolTip = item.IdentityText
            };
            rectangle.MouseLeftButtonDown += (_, _) => FaceList.SelectedItem = item;
            Canvas.SetLeft(rectangle, box.X * ImageStage.Width);
            Canvas.SetTop(rectangle, box.Y * ImageStage.Height);
            FaceCanvas.Children.Add(rectangle);
            _rectangles[item.Record.FaceId] = rectangle;
        }
        if (faces.Length > 0)
            FaceList.SelectedItem = faces.FirstOrDefault(face => face.Record.FaceId == _initialFaceId) ?? faces[0];
    }

    private void FaceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (var rectangle in _rectangles.Values) rectangle.StrokeThickness = Math.Max(2, ImageStage.Width / 600);
        if (FaceList.SelectedItem is FaceDetailItem item && _rectangles.TryGetValue(item.Record.FaceId, out var selected))
            selected.StrokeThickness = Math.Max(5, ImageStage.Width / 250);
    }

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (FaceList.SelectedItem is not FaceDetailItem face || PersonPicker.SelectedItem is not PersonSummary person)
        {
            Status.Text = "请选择人脸和人物。";
            return;
        }
        try
        {
            await UiWork.RunDatabaseAsync(() => _people.ConfirmFace(face.Record.FaceId, person.Id));
            Status.Text = $"已确认为“{person.DisplayName}”。";
            await RefreshFacesAsync();
        }
        catch (Exception exception) { Status.Text = "确认失败：" + exception.Message; }
    }

    private async void Reject_Click(object sender, RoutedEventArgs e)
    {
        if (FaceList.SelectedItem is not FaceDetailItem face || face.Record.PersonId is not long personId)
        {
            Status.Text = "所选人脸当前没有人物归属或建议。";
            return;
        }
        try
        {
            await UiWork.RunDatabaseAsync(() => _people.MarkNotThisPerson(face.Record.FaceId, personId));
            Status.Text = "已移除错误归属，并记录拒绝约束。";
            await RefreshFacesAsync();
        }
        catch (Exception exception) { Status.Text = "纠错失败：" + exception.Message; }
    }

    private sealed class FaceDetailItem(ImageFaceRecord record)
    {
        public ImageFaceRecord Record { get; } = record;
        public int DisplayOrdinal => Record.Ordinal + 1;
        public string IdentityText => Record.PersonName is null ? "未归类" :
            Record.AssignmentState == "confirmed" ? $"已确认：{Record.PersonName}" : $"可能是：{Record.PersonName}";
        public string ConfidenceText => $"检测置信度 {Record.Confidence:F2}";
    }
}
