using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Picer.Core.Logging;

namespace Picer.App.Services;

// Sample readiness on WPF render ticks. Stop polling when a viewport is replaced or hidden.
internal sealed class ThumbnailViewportTiming<T>(string page, Func<T, bool> ready) where T : class
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
    private T[] _items = [];
    private long _start;
    private int _initial;
    private long _first;
    private FrameworkElement? _owner;
    private bool _waiting;

    public void Observe(FrameworkElement owner, IEnumerable<T> items)
    {
        var next = items.ToArray();
        if (_items.SequenceEqual(next)) return;
        Stop();
        if (next.Length == 0 || !owner.IsVisible) return;
        _owner = owner;
        _items = next;
        _initial = next.Count(ready);
        _start = Stopwatch.GetTimestamp();
        _first = -1;
        _timer.Tick += Check;
        _timer.Start();
        RequestFrame();
    }

    private void RequestFrame()
    {
        if (_waiting) return;
        _waiting = true;
        CompositionTarget.Rendering += Frame;
    }

    private void Check(object? sender, EventArgs args)
    {
        if (_owner?.IsVisible != true) { Stop(); return; }
        if (Stopwatch.GetElapsedTime(_start).TotalSeconds >= 60) { Finish(_items.Count(ready), true); return; }
        if (_first < 0 ? _items.Any(ready) : _items.All(ready)) RequestFrame();
    }

    private void Frame(object? sender, EventArgs args)
    {
        CompositionTarget.Rendering -= Frame;
        _waiting = false;
        var count = _items.Count(ready);
        if (_first < 0 && count > 0) _first = (long)Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        if (count == _items.Length) Finish(count, false);
    }

    private void Finish(int count, bool timeout)
    {
        AppLogger.Info($"Thumbnail frame page={page} visible={_items.Length} initial={_initial} ready={count} firstMs={_first} elapsedMs={Stopwatch.GetElapsedTime(_start).TotalMilliseconds:F0} timeout={timeout}");
        Stop();
    }

    private void Stop()
    {
        if (_waiting) CompositionTarget.Rendering -= Frame;
        _waiting = false;
        _timer.Stop();
        _timer.Tick -= Check;
        _owner = null;
        _items = [];
    }
}
