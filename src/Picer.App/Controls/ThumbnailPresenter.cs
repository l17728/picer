using System.ComponentModel;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Picer.App.ViewModels;

namespace Picer.App.Controls;

/// <summary>Adapts an image to the same cache, scheduler, decoder and retry policy as PhotoGrid.</summary>
public static class ThumbnailPresenter
{
    private static readonly ConditionalWeakTable<ItemsControl, WindowPrefetch> WindowPrefetchers = new();

    public static readonly DependencyProperty PathProperty = DependencyProperty.RegisterAttached(
        "Path", typeof(string), typeof(ThumbnailPresenter), new PropertyMetadata(null, PathChanged));
    public static void SetPath(DependencyObject target, string? value) => target.SetValue(PathProperty, value);
    public static string? GetPath(DependencyObject target) => (string?)target.GetValue(PathProperty);
    private static void PathChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) => SetItem(target,
        args.NewValue is string { Length: > 0 } path ? new ImageItemViewModel(new Picer.Core.Models.ImageRecord { ThumbPath = path }) : null);
    public static readonly DependencyProperty ItemProperty = DependencyProperty.RegisterAttached(
        "Item", typeof(ImageItemViewModel), typeof(ThumbnailPresenter), new PropertyMetadata(null, Changed));
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(Presentation), typeof(ThumbnailPresenter));
    public static void SetItem(DependencyObject target, ImageItemViewModel? value) => target.SetValue(ItemProperty, value);
    public static ImageItemViewModel? GetItem(DependencyObject target) => (ImageItemViewModel?)target.GetValue(ItemProperty);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Image image) return;
        if (image.GetValue(StateProperty) is Presentation previous) previous.Dispose();
        image.Source = null;
        image.SetValue(StateProperty, args.NewValue is ImageItemViewModel item ? new Presentation(image, item) : null);
    }

    private static void ScheduleWindowPrefetch(Image image)
    {
        if (!AppServices.ServiceMode || FindItemsControl(image) is not { } owner) return;
        WindowPrefetchers.GetValue(owner, value => new WindowPrefetch(value)).Schedule();
    }

    private static ItemsControl? FindItemsControl(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = ParentOf(current))
            if (current is ItemsControl items) return items;
        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject element) =>
        element is FrameworkElement framework && framework.Parent is { } parent
            ? parent
            : System.Windows.Media.VisualTreeHelper.GetParent(element);

    private sealed class WindowPrefetch
    {
        private readonly ItemsControl _owner;
        private readonly HashSet<ImageItemViewModel> _tracked = [];
        private Task? _worker;
        private long _lastRequestTicks;

        public WindowPrefetch(ItemsControl owner)
        {
            _owner = owner;
            _owner.Loaded += OwnerLoaded;
            _owner.Unloaded += OwnerUnloaded;
            _owner.IsVisibleChanged += OwnerVisibilityChanged;
            if (_owner.Items is INotifyCollectionChanged changes) changes.CollectionChanged += ItemsChanged;
        }

        public void Schedule()
        {
            Volatile.Write(ref _lastRequestTicks, DateTime.UtcNow.Ticks);
            if (_worker is null || _worker.IsCompleted) _worker = WarmWindowAsync();
        }

        private void ItemsChanged(object? sender, NotifyCollectionChangedEventArgs args) => Schedule();
        private void OwnerLoaded(object sender, RoutedEventArgs args) => Schedule();
        private void OwnerVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (_owner.IsVisible) Schedule();
            else CancelWindow();
        }
        private void OwnerUnloaded(object sender, RoutedEventArgs args) => CancelWindow();

        private void CancelWindow()
        {
            foreach (var item in _tracked) item.CancelThumbnailPrefetch();
            _tracked.Clear();
        }

        private async Task WarmWindowAsync()
        {
            try
            {
                await Task.Delay(750);
                while (_owner.IsLoaded && _owner.IsVisible)
                {
                    var idleDeadline = Volatile.Read(ref _lastRequestTicks) + TimeSpan.TicksPerMillisecond * 750;
                    var remaining = idleDeadline - DateTime.UtcNow.Ticks;
                    if (remaining > 0) { await Task.Delay(TimeSpan.FromTicks(remaining)); continue; }

                    var items = _owner.Items.Cast<object>().Select(GetPreview).Where(item => item is not null)
                        .Cast<ImageItemViewModel>().Distinct().ToArray();
                    var current = items.ToHashSet();
                    foreach (var item in _tracked.Where(item => !current.Contains(item)).ToArray())
                    {
                        item.CancelThumbnailPrefetch();
                        _tracked.Remove(item);
                    }
                    _tracked.UnionWith(current);

                    var inFlight = items.Count(item => item.IsThumbnailLoading || item.IsThumbnailWarming);
                    var capacity = Math.Max(0, 8 - inFlight);
                    foreach (var item in items.Where(item => !item.HasThumbnail && !item.IsThumbnailCached
                                 && !item.IsThumbnailLoading && !item.IsThumbnailWarming && item.CanRetryThumbnail)
                             .Take(capacity))
                        item.PrefetchThumbnail();

                    var unfinished = items.Any(item => !item.HasThumbnail && !item.IsThumbnailCached);
                    if (!unfinished) return;
                    await Task.Delay(TimeSpan.FromMilliseconds(inFlight >= 8 ? 250 : 100));
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                _worker = null;
                if (_owner.IsLoaded && _owner.IsVisible && _tracked.Any(item => !item.HasThumbnail && !item.IsThumbnailCached))
                    Schedule();
            }
        }

        private static ImageItemViewModel? GetPreview(object value)
        {
            if (value is ImageItemViewModel image) return image;
            try { return value.GetType().GetProperty("Preview", BindingFlags.Instance | BindingFlags.Public)?.GetValue(value) as ImageItemViewModel; }
            catch (TargetInvocationException) { return null; }
        }
    }

    private sealed class Presentation : IDisposable
    {
        private readonly Image _image;
        private readonly ImageItemViewModel _item;
        private readonly DispatcherTimer _retry;
        private bool _subscribed;
        public Presentation(Image image, ImageItemViewModel item)
        {
            _image = image;
            _item = item;
            _retry = new DispatcherTimer(DispatcherPriority.Background, image.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            _retry.Tick += Tick;
            image.Loaded += Loaded;
            image.Unloaded += Unloaded;
            image.IsVisibleChanged += VisibilityChanged;
            Update();
        }
        private void Loaded(object sender, RoutedEventArgs args) => Update();
        private void Unloaded(object sender, RoutedEventArgs args) => Stop();
        private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => Update();
        private void Tick(object? sender, EventArgs args) => Update();
        private void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ImageItemViewModel.Thumbnail)) Update();
        }
        private void Update()
        {
            if (!_image.IsLoaded || !_image.IsVisible) { Stop(); return; }
            ScheduleWindowPrefetch(_image);
            if (!_subscribed) { _item.PropertyChanged += Changed; _subscribed = true; }
            if (_item.HasThumbnail) { _image.Source = _item.Thumbnail; _retry.Stop(); }
            else { _item.EnsureThumbnailLoad(); _retry.Start(); }
        }
        private void Stop()
        {
            _retry.Stop();
            if (_subscribed) { _item.PropertyChanged -= Changed; _subscribed = false; }
            _item.PauseThumbnailLoad();
        }
        public void Dispose()
        {
            Stop();
            _retry.Tick -= Tick;
            _image.Loaded -= Loaded;
            _image.Unloaded -= Unloaded;
            _image.IsVisibleChanged -= VisibilityChanged;
        }
    }
}
