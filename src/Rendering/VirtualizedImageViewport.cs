using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlowViewer.Core.Decoding;
using FlowViewer.Core.Layout;

namespace FlowViewer.Rendering;

public readonly record struct ViewportRange(int First, int Last, int Direction, int PixelWidth, bool Fast);
public readonly record struct ViewportImage(BitmapSource? Bitmap, string? Error);

public sealed class VirtualizedImageViewport : Grid
{
    private readonly ImageSurface _surface;
    private readonly ScrollBar _scrollBar;
    private readonly DispatcherTimer _settleTimer;
    private readonly Dictionary<int, ImageSize> _deferredSizes = [];
    private LayoutModel? _layout;
    private Func<int, ViewportImage>? _getImage;
    private double _offset;
    private int _direction = 1;
    private bool _fast;
    private bool _dragging;
    private bool _synchronizingBar;
    private long _lastScroll;

    public VirtualizedImageViewport()
    {
        Focusable = true;
        ClipToBounds = true;
        _surface = new ImageSurface(this) { ClipToBounds = true };
        _surface.SizeChanged += (_, _) => ResizeContent();
        Children.Add(_surface);
        _scrollBar = new ScrollBar
        {
            Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Right,
            Width = 12, SmallChange = 64,
            Focusable = false, Visibility = Visibility.Hidden
        };
        _scrollBar.ValueChanged += ScrollBarChanged;
        _scrollBar.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => StartDrag()), true);
        _scrollBar.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => EndDrag()), true);
        Children.Add(_scrollBar);
        _settleTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _settleTimer.Tick += (_, _) => Settle();
        Unloaded += (_, _) => _settleTimer.Stop();
    }

    public event Action<ViewportRange>? ViewportChanged;

    public ViewportRange Range
    {
        get
        {
            int first = _layout?.FindIndexAt(_offset) ?? -1;
            int last = _layout?.FindIndexAt(_offset + Math.Max(0, _surface.ActualHeight - 0.001)) ?? -1;
            if (_layout is not null && first >= 0 && first < last && _layout.TopOf(first) + _layout.HeightAt(first) <= _offset)
                first++;
            double pixels = (_layout?.Width ?? 1) * VisualTreeHelper.GetDpi(this).DpiScaleX;
            return new ViewportRange(first, last, _direction, Math.Max(1, (int)Math.Ceiling(pixels)), _fast);
        }
    }

    public ScrollAnchor ReadingPosition => _layout?.Capture(_offset) ?? new ScrollAnchor(-1, 0, 0);

    public void SetContent(LayoutModel? layout, Func<int, ViewportImage>? getImage, ScrollAnchor? position = null)
    {
        _settleTimer.Stop();
        _deferredSizes.Clear();
        _fast = false;
        _dragging = false;
        _lastScroll = 0;
        _layout = layout;
        _getImage = getImage;
        if (_layout is not null)
            _layout.SetWidth(ContentWidth);
        _offset = layout is not null && position is { } saved ? layout.Restore(saved, scaleInsideItem: true) : 0;
        Synchronize();
    }

    public void JumpTo(int index)
    {
        if (_layout is not null && index >= 0 && index < _layout.Count)
        {
            SetOffset(_layout.TopOf(index), user: false);
            Focus();
        }
    }

    public void ApplySizes(IEnumerable<(int Index, ImageSize Size)> sizes)
    {
        if (_layout is null)
            return;
        if (_fast)
        {
            foreach (var (index, size) in sizes)
                _deferredSizes[index] = size;
            return;
        }
        var anchor = _layout.Capture(_offset);
        foreach (var (index, size) in sizes)
            _layout.SetSize(index, size);
        _offset = _layout.Restore(anchor);
        Synchronize();
    }

    public void Redraw() => _surface.InvalidateVisual();

    private double ContentWidth => Math.Max(1, _surface.ActualWidth);
    private double MaxOffset => Math.Max(0, (_layout?.Extent ?? 0) - _surface.ActualHeight);

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Synchronize();
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_layout is null)
            return;
        int lines = SystemParameters.WheelScrollLines;
        double step = lines < 0 ? _surface.ActualHeight : Math.Max(1, lines) * 52;
        SetOffset(_offset - e.Delta / 120.0 * step, user: true);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_layout is null)
            return;
        double page = Math.Max(64, _surface.ActualHeight * 0.92);
        double? next = e.Key switch
        {
            Key.PageUp => _offset - page,
            Key.PageDown => _offset + page,
            Key.Home => 0,
            Key.End => MaxOffset,
            Key.Up => _offset - 64,
            Key.Down => _offset + 64,
            _ => null
        };
        if (next is double value)
        {
            SetOffset(value, user: true);
            e.Handled = true;
        }
    }

    private void ScrollBarChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_synchronizingBar)
            SetOffset(e.NewValue, user: true);
    }

    private void StartDrag()
    {
        _dragging = true;
        _fast = true;
        _settleTimer.Stop();
        Publish();
    }

    private void EndDrag()
    {
        _dragging = false;
        _settleTimer.Start();
    }

    private void SetOffset(double value, bool user)
    {
        double next = Math.Clamp(value, 0, MaxOffset);
        double distance = next - _offset;
        if (Math.Abs(distance) < 0.001)
            return;
        _direction = Math.Sign(distance);
        if (user)
        {
            double delay = _lastScroll == 0 ? 1000 : Stopwatch.GetElapsedTime(_lastScroll).TotalMilliseconds;
            _lastScroll = Stopwatch.GetTimestamp();
            _fast |= _dragging || Math.Abs(distance) > _surface.ActualHeight * 1.25 ||
                     delay < 65 && Math.Abs(distance) > 70;
            if (_fast && !_dragging)
            {
                _settleTimer.Stop();
                _settleTimer.Start();
            }
        }
        _offset = next;
        Synchronize();
    }

    private void Settle()
    {
        _settleTimer.Stop();
        _fast = false;
        if (_deferredSizes.Count > 0)
        {
            ApplySizes(_deferredSizes.Select(pair => (pair.Key, pair.Value)));
            _deferredSizes.Clear();
        }
        else
        {
            Publish();
        }
    }

    private void ResizeContent()
    {
        if (_layout is not null)
        {
            var anchor = _layout.Capture(_offset);
            _layout.SetWidth(ContentWidth);
            _offset = _layout.Restore(anchor, scaleInsideItem: true);
        }
        Synchronize();
    }

    private void Synchronize()
    {
        _offset = Math.Clamp(_offset, 0, MaxOffset);
        _synchronizingBar = true;
        try
        {
            _scrollBar.ViewportSize = _surface.ActualHeight;
            _scrollBar.LargeChange = Math.Max(1, _surface.ActualHeight * 0.92);
            _scrollBar.Maximum = MaxOffset;
            _scrollBar.Value = _offset;
            _scrollBar.Visibility = MaxOffset > 0 ? Visibility.Visible : Visibility.Hidden;
        }
        finally { _synchronizingBar = false; }
        Publish();
    }

    private void Publish()
    {
        Redraw();
        ViewportChanged?.Invoke(Range);
    }

    private sealed class ImageSurface(VirtualizedImageViewport owner) : FrameworkElement
    {
        private static readonly Brush Placeholder = FrozenBrush(25, 29, 39);
        private static readonly Brush Failed = FrozenBrush(51, 33, 42);
        private static readonly Brush MutedText = FrozenBrush(165, 171, 191);
        private static readonly Typeface Typeface = new("Segoe UI");

        protected override void OnRender(DrawingContext drawing)
        {
            drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            var layout = owner._layout;
            if (layout is null || layout.Count == 0 || ActualHeight <= 0)
                return;
            var range = owner.Range;
            double x = (ActualWidth - layout.Width) / 2;
            double y = layout.TopOf(range.First) - owner._offset;
            for (int i = range.First; i <= range.Last; i++)
            {
                double height = layout.HeightAt(i);
                ViewportImage tile = owner._getImage?.Invoke(i) ?? default;
                var bounds = new Rect(x, y, layout.Width, height);
                if (tile.Bitmap is { } bitmap)
                {
                    if (range.Fast)
                    {
                        double imageHeight = bounds.Width * bitmap.PixelHeight / bitmap.PixelWidth;
                        drawing.PushClip(new RectangleGeometry(bounds));
                        drawing.DrawImage(bitmap, new Rect(x, y + (height - imageHeight) / 2, bounds.Width, imageHeight));
                        drawing.Pop();
                    }
                    else
                    {
                        drawing.DrawImage(bitmap, bounds);
                    }
                }
                else
                {
                    var visible = Rect.Intersect(bounds, new Rect(RenderSize));
                    if (!visible.IsEmpty)
                    {
                        drawing.DrawRoundedRectangle(tile.Error is not null ? Failed : Placeholder, null, visible, 6, 6);
                        if (visible.Height >= 34)
                        {
                            string label = tile.Error is { } error ? $"第 {i + 1:N0} 张 · {error}" : $"第 {i + 1:N0} 张";
                            var text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                                Typeface, 13, MutedText, VisualTreeHelper.GetDpi(this).PixelsPerDip)
                            {
                                MaxTextWidth = Math.Max(1, visible.Width - 12),
                                MaxLineCount = 1,
                                Trimming = TextTrimming.CharacterEllipsis
                            };
                            drawing.DrawText(text, new Point(visible.Left + (visible.Width - text.Width) / 2,
                                visible.Top + (visible.Height - text.Height) / 2));
                        }
                    }
                }
                y += height + layout.Gap;
            }
        }

        private static Brush FrozenBrush(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }
    }
}
