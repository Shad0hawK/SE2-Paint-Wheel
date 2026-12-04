using System.Globalization;
using Keen.VRage.Library.Mathematics;

namespace SE2PaintWheel;

internal sealed class WheelColorState
{
    private const double EdgeBand = 0.065;
    private bool _showFullSaturationOnOpen;
    internal ColorHSV Selected { get; private set; }
    internal double Position { get; private set; }
    internal double RingSaturation { get; private set; }
    internal double HueDegrees => Selected.H * 360d;
    internal double SaturationPercent => Selected.S * 100d;
    internal double SliderSaturationPercent => _showFullSaturationOnOpen ? 100 : SaturationPercent;
    internal double ValuePercent => Selected.V * 100d;
    internal string Hex
    {
        get
        {
            var rgb = DisplayRgb;
            return $"#{rgb.R:X2}{rgb.G:X2}{rgb.B:X2}";
        }
    }

    internal ColorSRGB DisplayRgb => new ColorHSV(Selected.H,
        Math.Clamp(Selected.S, 0f, 1f), Math.Clamp(Selected.V, 0f, 1f), 1f).ToSRGB();

    internal WheelColorState(ColorHSV initial) => SetColor(initial);

    internal void ShowFullSaturationOnOpen()
    {
        _showFullSaturationOnOpen = true;
        RingSaturation = 1;
    }

    internal void SetColor(ColorHSV color)
    {
        _showFullSaturationOnOpen = false;
        Selected = color;
        double value = Math.Clamp(color.V, 0f, 1f);
        RingSaturation = Math.Clamp(color.S, 0f, 1f);
        Position = value == 0 ? EdgeBand / 2
            : value == 1 && RingSaturation == 0 ? 1 - EdgeBand / 2
            : EdgeBand + value * (0.5 - EdgeBand);
    }

    internal void Pick(double hue, double radius)
    {
        _showFullSaturationOnOpen = false;
        Position = Math.Clamp(radius, 0, 1);
        Selected = ColorAt(hue, Position, RingSaturation);
    }

    internal void PickAt(double x, double y, double inner, double outer)
    {
        double radius = Math.Sqrt(x * x + y * y);
        double hue = radius > 0 ? Math.Atan2(y, x) / Math.Tau + 0.25 : Selected.H;
        Pick(hue, (radius - inner) / (outer - inner));
    }

    internal static ColorHSV ColorAt(double hue, double position, double saturation)
    {
        const double ramp = 0.5 - EdgeBand;
        var value = (float)Math.Clamp((position - EdgeBand) / ramp, 0, 1);
        var chroma = (float)(saturation * Math.Clamp((1 - EdgeBand - position) / ramp, 0, 1));
        return new ColorHSV((float)Wrap(hue), chroma, value, 1);
    }

    internal void SetHue(double degrees)
    {
        var color = new ColorHSV((float)Wrap(degrees / 360), Selected.S, Selected.V, Selected.A);
        if (_showFullSaturationOnOpen)
            SetColor(color);
        else
            Selected = color;
    }

    internal void SetSaturation(double percent) =>
        SetColor(new ColorHSV(Selected.H, (float)(percent / 100), Selected.V, Selected.A));

    internal void SetValue(double percent) =>
        SetColor(new ColorHSV(Selected.H, Selected.S, (float)(percent / 100), Selected.A));

    internal bool SetHex(string? text)
    {
        string hex = (text ?? "").Trim();
        if (hex.StartsWith('#'))
            hex = hex[1..];
        if (hex.Length != 6 || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint packed))
            return false;

        SetColor(FromRgb((byte)(packed >> 16), (byte)(packed >> 8), (byte)packed));
        return true;
    }

    internal static ColorHSV FromRgb(byte red, byte green, byte blue)
    {
        float r = ByteCenter(red);
        float g = ByteCenter(green);
        float b = ByteCenter(blue);
        float maximum = Math.Max(r, Math.Max(g, b));
        float delta = maximum - Math.Min(r, Math.Min(g, b));
        float hue = 0;
        if (delta != 0)
        {
            float sector = maximum == r ? (g - b) / delta
                : maximum == g ? 2 + (b - r) / delta : 4 + (r - g) / delta;
            hue = (float)Wrap(sector / 6);
        }

        return new ColorHSV(hue, maximum == 0 ? 0 : delta / maximum, maximum, 1);
    }

    // Keen truncates during RGB packing. Interior bytes map inside their quantization bin.
    private static float ByteCenter(byte value) => value switch { 0 => 0, 255 => 1, _ => (value + 0.25f) / 255 };
    internal static double Wrap(double hue) => hue - Math.Floor(hue);
}
