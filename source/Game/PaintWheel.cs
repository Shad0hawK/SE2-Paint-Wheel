using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2PaintWheel.Game;

internal interface IWheelSelection
{
    bool IsEditing { get; set; }
    bool Queue(ColorHSV color, Action<bool> completed);
}

internal sealed class PaintWheel : Canvas
{
    private const int TextureSize = 512;
    private const double Inset = 16;
    private const double SliderLeft = -20;
    private const double SliderWidth = 130;
    private static (double Ratio, double Saturation, WriteableBitmap Bitmap)? _texture;

    private readonly IWheelSelection _paint;
    private readonly Feature _feature;
    private readonly double _inner;
    private readonly double _outer;
    private readonly double _center;

    private readonly Image _ring;
    private readonly Ellipse _marker;
    private readonly Ellipse _swatch;
    private readonly (Ellipse Shape, SolidColorBrush Brush)[] _swatchEdge = new (Ellipse, SolidColorBrush)[3];
    private sealed record Track(double Y, Rectangle Marker, Func<double> Read, Action<double> Write, double Maximum);
    private readonly List<Track> _tracks = new();
    private Track? _activeTrack;
    internal SolidColorBrush Ink { get; } = new(Colors.White);
    private static readonly IBrush FixedInputBackground = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(25, 25, 25));
    private readonly SolidColorBrush _fieldBackground = new(Color.FromRgb(25, 25, 25));
    private readonly TextBlock _status;
    private IPointer? _pointer;

    private int _previewRevision;
    internal int PreviewRevision => _previewRevision;
    private readonly WheelColorState _color;
    private readonly List<EditBox> _fields = new();

    internal PaintWheel(double innerRadius, double outerRadius, IWheelSelection paint, ColorHSV initialColor,
        Feature? feature = null, bool showCenterPreview = true)
    {
        _paint = paint;
        _feature = feature ?? Hooks.Main;
        _center = outerRadius;
        _inner = (innerRadius + Inset) * 1.15;
        _outer = outerRadius - Inset;

        _color = new WheelColorState(initialColor);
        _color.ShowFullSaturationOnOpen();

        Width = Height = 2 * _center;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Background = Brushes.Transparent;
        Focusable = true;

        // Layer coverage inward from the original radius; the center remains fully opaque.
        for (int i = 0; i < _swatchEdge.Length; i++)
        {
            double radius = innerRadius - i * 0.4;
            var edge = new Ellipse { Width = 2 * radius, Height = 2 * radius, IsVisible = showCenterPreview };
            var edgeBrush = new SolidColorBrush(Colors.Transparent);
            edge.Fill = edgeBrush;
            _swatchEdge[i] = (edge, edgeBrush);
            Place(edge, _center - radius, _center - radius);
        }
        double solidRadius = innerRadius - 1.2;
        _swatch = new Ellipse { Width = 2 * solidRadius, Height = 2 * solidRadius, IsVisible = showCenterPreview };
        Place(_swatch, _center - solidRadius, _center - solidRadius);
        _ring = new Image { Source = RingTexture(_inner / _outer, _color.RingSaturation), Width = 2 * _outer, Height = 2 * _outer };
        Place(_ring, _center - _outer, _center - _outer);
        _marker = new Ellipse { Width = 17, Height = 17, Stroke = Brushes.White, StrokeThickness = 2 };
        Place(_marker, 0, 0);
        AddFields();
        _status = new TextBlock
        {
            Width = 250,
            TextAlignment = TextAlignment.Center,
            Foreground = Ink,
            FontSize = 15
        };
        Place(_status, _center - 125, _center + 121);
        RefreshPreview();
    }

    private void Place(Control child, double x, double y, bool interactive = false)
    {
        child.IsHitTestVisible = interactive;
        SetLeft(child, x);
        SetTop(child, y);
        Children.Add(child);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _feature.Run(() =>
        {
            if (_pointer != null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;

            var point = e.GetPosition(this);
            double radius = Radius(point);
            _activeTrack = _tracks.FirstOrDefault(track =>
                point.X >= _center + SliderLeft && point.X <= _center + SliderLeft + SliderWidth &&
                point.Y >= _center + track.Y && point.Y <= _center + track.Y + 26);
            if (_activeTrack == null && (radius < _inner || radius > _outer))
                return;

            Focus();
            _pointer = e.Pointer;
            _previewRevision++;
            e.Pointer.Capture(this);
            UpdateSelection(point);
            e.Handled = true;
        });
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_pointer == e.Pointer)
            _feature.Run(() => UpdateSelection(e.GetPosition(this)));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left)
            return;

        var point = e.GetPosition(this);
        _pointer = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        _feature.Run(() =>
        {
            UpdateSelection(point);
            CommitColor();
            // VRage uploads a fresh bitmap asynchronously. Keep the swatch live during the drag
            // and replace the ring once, on release, to avoid rebuilding it on every pointer move.
            if ((_activeTrack != null))
                RefreshRing();
        });
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_pointer == e.Pointer && (_activeTrack != null))
            _feature.Run(RefreshRing);
        _pointer = null;
    }

    private void RefreshRing() => _ring.Source = RingTexture(_inner / _outer, _color.RingSaturation);

    internal void ShowExternalColor(ColorHSV color)
    {
        _previewRevision++;
        _color.SetColor(color);
        RefreshPreview();
        RefreshRing();
    }

    private double Radius(Point point)
    {
        double x = point.X - _center;
        double y = point.Y - _center;
        return Math.Sqrt(x * x + y * y);
    }

    private void UpdateSelection(Point point)
    {
        if (_activeTrack is { } track)
            track.Write(track.Maximum * Math.Clamp((point.X - _center - SliderLeft) / SliderWidth, 0, 1));
        else
        {
            _color.PickAt(point.X - _center, point.Y - _center, _inner, _outer);
        }

        _status.Text = string.Empty;
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        double angle = (_color.Selected.H - 0.25) * Math.Tau;
        double radius = _inner + _color.Position * (_outer - _inner);
        SetLeft(_marker, _center + radius * Math.Cos(angle) - 8.5);
        SetTop(_marker, _center + radius * Math.Sin(angle) - 8.5);
        var rgb = _color.DisplayRgb;
        var brush = new SolidColorBrush(Color.FromArgb(255, rgb.R, rgb.G, rgb.B));
        _swatch.Fill = brush;
        _swatchEdge[0].Brush.Color = Color.FromArgb(64, rgb.R, rgb.G, rgb.B);
        _swatchEdge[1].Brush.Color = Color.FromArgb(85, rgb.R, rgb.G, rgb.B);
        _swatchEdge[2].Brush.Color = Color.FromArgb(128, rgb.R, rgb.G, rgb.B);
        Ink.Color = PreferDarkInk(rgb.R, rgb.G, rgb.B) ? Colors.Black : Colors.White;
        _fieldBackground.Color = Ink.Color == Colors.Black ? Color.FromRgb(238, 238, 238) : Color.FromRgb(25, 25, 25);
        foreach (var track in _tracks)
            SetLeft(track.Marker, _center + SliderLeft + Math.Clamp(track.Read() / track.Maximum, 0, 1) * SliderWidth - 2.5);
        _marker.Fill = brush;
        foreach (var field in _fields)
            field.Refresh();
    }


    private void CommitColor()
    {
        int revision = ++_previewRevision;
        bool queued = _paint.Queue(_color.Selected, applied => Dispatcher.UIThread.Post(() =>
            _feature.Run(() =>
            {
                if (revision == _previewRevision)
                    _status.Text = applied ? string.Empty : "Color could not be applied";
            })));
        _status.Text = queued ? "Applying color..." : "Local world required";
    }

    private static bool PreferDarkInk(byte red, byte green, byte blue)
    {
        static double Linear(byte channel)
        {
            double srgb = channel / 255d;
            return srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(red) + 0.7152 * Linear(green) + 0.0722 * Linear(blue) >= 0.179;
    }

    private void AddFields()
    {
        AddField("Hue", -11, () => _color.HueDegrees, _color.SetHue, 359, wraps: true);
        AddTrack("Hue", -106, () => _color.HueDegrees, _color.SetHue, 359,
            fraction => new ColorHSV((float)(fraction * (359d / 360)), 0.45f, 0.78f, 1).ToSRGB());
        AddField("Saturation", 19, () => _color.SaturationPercent, _color.SetSaturation, 100);
        AddTrack("Saturation", -77, () => _color.SliderSaturationPercent, _color.SetSaturation, 100,
            fraction => new ColorSRGB((float)(1 - fraction)));
        AddField("Value", 49, () => _color.ValuePercent, _color.SetValue, 100);
        AddTrack("Value", -48, () => _color.ValuePercent, _color.SetValue, 100,
            fraction => new ColorSRGB((float)fraction));
        AddEditor("Hex", 79, () => _color.Hex, _color.SetHex, null, width: 108);
    }

    private void AddTrack(string label, double y, Func<double> read, Action<double> write, double maximum, Func<double, ColorSRGB> gradient)
    {
        PlaceLabel(label, y);
        const int width = 128;
        const int height = 8;
        var pixels = new byte[width * height * 4];
        for (int x = 0; x < width; x++)
        {
            var rgb = gradient(x / (double)(width - 1));
            for (int row = 0; row < height; row++)
            {
                int i = (row * width + x) * 4;
                pixels[i] = rgb.R;
                pixels[i + 1] = rgb.G;
                pixels[i + 2] = rgb.B;
                pixels[i + 3] = 255;
            }
        }

        Place(new Border { Width = SliderWidth + 2, Height = 12, BorderThickness = new Thickness(1), BorderBrush = Ink },
            _center + SliderLeft - 1, _center + y + 7);
        Place(new Image { Source = Bitmap(pixels, width, height), Width = SliderWidth, Height = 10, Stretch = Stretch.Fill },
            _center + SliderLeft, _center + y + 8);
        var marker = new Rectangle { Width = 5, Height = 18, Fill = Ink, Stroke = _fieldBackground, StrokeThickness = 1 };
        Place(marker, 0, _center + y + 4);
        _tracks.Add(new Track(y, marker, read, write, maximum));
    }

    private void AddField(string label, double y, Func<double> read, Action<double> write, int max, bool wraps = false)
    {
        bool Parse(string? text)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                !double.IsFinite(value) || value < 0 || (wraps ? value >= 360 : value > max))
                return false;
            write(value);
            return true;
        }

        void Step(int direction)
        {
            double value = Math.Round(read()) + direction;
            write(wraps ? (value + 360) % 360 : Math.Clamp(value, 0, max));
        }

        string Format()
        {
            double value = Math.Round(read(), 1);
            // A value close to the hue seam can round to 360, which the editor cannot accept.
            if (wraps && value >= 360)
                value = 359.9;
            return value.ToString("0.#", CultureInfo.InvariantCulture);
        }

        var box = AddEditor(label, y, Format, Parse, Step);
        AddArrow(box, y, -1);
        AddArrow(box, y, 1);
    }

    private void PlaceLabel(string label, double y) =>
        Place(new TextBlock { Text = label, Foreground = Ink, FontSize = 15 }, _center - 110, _center + y + 4);

    private EditBox AddEditor(string label, double y, Func<string> read, Func<string?, bool> write, Action<int>? step, double width = 76)
    {
        PlaceLabel(label, y);
        var field = new EditBox(read)
        {
            Width = width,
            Height = 26,
            FontSize = 15,
            Padding = new Thickness(4, 0),
            Background = FixedInputBackground,
            Foreground = Brushes.White
        };
        field.GotFocus += (_, _) => _paint.IsEditing = true;
        field.LostFocus += (_, _) =>
        {
            _paint.IsEditing = false;
            field.Commit();
        };
        field.DetachedFromVisualTree += (_, _) => _paint.IsEditing = false;
        field.Apply = direction => _feature.Run(() =>
        {
            if (direction != 0)
            {
                if (field.Text != field.Formatted)
                    write(field.Text);
                step?.Invoke(direction);
            }
            else if (field.Text == field.Formatted || !write(field.Text))
            {
                field.Refresh();
                return;
            }
            RefreshPreview();
            CommitColor();
            RefreshRing();
        });
        field.CanStep = step != null;
        _fields.Add(field);
        Place(field, _center + SliderLeft, _center + y, interactive: true);
        return field;
    }

    private void AddArrow(EditBox box, double y, int direction)
    {
        var arrow = new Button
        {
            Width = 20,
            Height = 25,
            Focusable = false,
            Template = new FuncControlTemplate<Button>((_, _) => new Border
            {
                Background = Brushes.Transparent,
                Child = new TextBlock
                {
                    Text = direction < 0 ? "\u25BC" : "\u25B2",
                    Foreground = Ink,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            })
        };
        arrow.Click += (_, _) => box.Apply(direction);
        Place(arrow, _center + (direction < 0 ? 63 : 90), _center + y, interactive: true);
    }

    private sealed class EditBox(Func<string> read) : TextBox
    {
        protected override Type StyleKeyOverride => typeof(TextBox);
        internal string Formatted { get; private set; } = "";
        internal Action<int> Apply { get; set; } = null!;
        internal bool CanStep { get; set; }

        internal void Refresh() => Text = Formatted = read();
        internal void Commit() => Apply(0);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
                Commit();
            else if (e.Key == Key.Escape)
                Refresh();
            else if (CanStep && e.Key is Key.Up or Key.Down)
                Apply(e.Key == Key.Up ? 1 : -1);
            else if (e.Key == Key.Tab)
            {
                Commit();
                base.OnKeyDown(e);
                return;
            }
            else
                base.OnKeyDown(e);

            e.Handled = true;
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            e.Handled = true;
        }
    }

    private static WriteableBitmap RingTexture(double ratio, double saturation)
    {
        if (_texture is { } cached && cached.Ratio == ratio && cached.Saturation == saturation)
            return cached.Bitmap;

        var result = CreateRingTexture(ratio, saturation);
        _texture = (ratio, saturation, result);
        return result;
    }

    internal static WriteableBitmap CreateRingTexture(double ratio, double saturation)
    {
        var pixels = new byte[TextureSize * TextureSize * 4];
        for (int y = 0; y < TextureSize; y++)
        for (int x = 0; x < TextureSize; x++)
        {
            double dx = (x + 0.5) / TextureSize * 2 - 1;
            double dy = (y + 0.5) / TextureSize * 2 - 1;
            double radius = Math.Sqrt(dx * dx + dy * dy);
            // Signed distance to the nearest boundary, in texture pixels.
            double coverage = Math.Clamp(0.5 + Math.Min(radius - ratio, 1 - radius) * TextureSize / 2, 0, 1);
            if (coverage == 0)
                continue;

            int i = (y * TextureSize + x) * 4;
            double position = Math.Clamp((radius - ratio) / (1 - ratio), 0, 1);
            double hue = Math.Atan2(dy, dx) / Math.Tau + 0.25;
            var rgb = WheelColorState.ColorAt(hue, position, saturation).ToSRGB();
            pixels[i] = rgb.R;
            pixels[i + 1] = rgb.G;
            pixels[i + 2] = rgb.B;
            pixels[i + 3] = (byte)Math.Round(255 * coverage);
        }

        return Bitmap(pixels);
    }

    private static WriteableBitmap Bitmap(byte[] pixels, int width = TextureSize, int height = TextureSize)
    {
        var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
            PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var buffer = bitmap.Lock();
        // Keen's Avalonia backend reports stride in bits. Its bitmap upload consumes packed RGBA.
        Marshal.Copy(pixels, 0, buffer.Address, pixels.Length);
        return bitmap;
    }
}
