using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media;
using RadialPath = Avalonia.Controls.Shapes.Path;
using Keen.Game2.Client.GameSystems.Toolbars.PaintTool;
using Keen.Game2.Client.UI.Library.Controls.QuickMenu;
using Keen.Game2.Client.UI.Library.Controls.RadialMenu;
using Keen.Game2.Client.UI.Skins;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.UI.Screens;
using SE2Core;

namespace SE2PaintWheel.Game;

internal static class CostumeColorMenu
{
    // The native color choice normally closes the screen. Apply through the same callback
    // while keeping the shared editor available for the next change.
    private sealed class CustomColor(ColorHSV color) : ColorRadialMenuPanel(color)
    {
        public override bool CloseOnSelect => false;
    }

    private sealed class Selection(SkinColorMenuScreenViewModel screen, SkinComponent skin,
        ReturnRadialMenuPanel back) : IWheelSelection
    {
        private volatile bool _isEditing;

        public bool IsEditing
        {
            get => _isEditing;
            set => _isEditing = value;
        }

        internal bool IsColorLayer(RadialMenuViewModel layer) =>
            ReferenceEquals(screen.ActiveLayer, layer) && ReferenceEquals(layer.RadialMenuPanels.FirstOrDefault(), back);

        internal ColorHSV InitialColor
        {
            get
            {
                var rgb = skin.SuitColor;
                return WheelColorState.FromRgb(rgb.R, rgb.G, rgb.B);
            }
        }

        public bool Queue(ColorHSV color, Action<bool> completed)
        {
            var layer = screen.ActiveLayer;
            if (!IsColorLayer(layer))
                return false;

            // Native SelectionChanged updates both SuitColor and the baseline restored on
            // hover exit/disposal. It retains the game's sync setter and validation path.
            layer.SelectedItem = new CustomColor(color);
            completed(skin.SuitColor.Equals(color.ToSRGB()));
            return true;
        }
    }

    private static readonly ConditionalWeakTable<ReturnRadialMenuPanel, Selection> Menus = new();
    private static FieldInfo _skin = null!;
    private static FieldInfo _frame = null!;
    private static Feature _feature = null!;

    internal static void Declare(Feature paintWheel)
    {
        _feature = Feature.Define("Costume Colors wheel", feature =>
        {
            _skin = feature.NeedField(typeof(SkinColorMenuScreenViewModel), "_skinComponent")!;
            _frame = feature.NeedField(typeof(RadialMenu), "_parent")!;
            feature.Prefix(typeof(SkinColorMenuScreenViewModel), "SelectionChanged", typeof(CostumeColorMenu),
                nameof(Register), args: [typeof(BaseRadialMenuPanel)]);
            feature.Postfix(typeof(RadialMenu), "Draw", typeof(CostumeColorMenu), nameof(ReplaceColors));
            feature.Prefix(typeof(ScreenViewModel), "OnCloseRequested", typeof(CostumeColorMenu), nameof(AllowKeyboardClose));
        }, paintWheel);
    }

    private static void Register(SkinColorMenuScreenViewModel __instance, BaseRadialMenuPanel? panel)
    {
        // Color uses PaintToolColorSubMenu. Skins uses a plain SubmenuRadialMenuPanel
        // made of SkinRadialMenuPanel entries with its own Return instance.
        if (panel is not PaintToolColorSubMenu colors)
            return;
        _feature.Run(() =>
        {
            var panels = colors.SubMenu.Panels.Values;
            if (panels.Length < 2 || panels[0] is not ReturnRadialMenuPanel back ||
                _skin.GetValue(__instance) is not SkinComponent skin)
                return;
            for (int i = 1; i < panels.Length; i++)
            {
                if (panels[i]?.GetType() != typeof(ColorRadialMenuPanel))
                    return;
            }
            Menus.AddOrUpdate(back, new Selection(__instance, skin, back));
            Log.Write("[CostumeColor] Registered native Color submenu.");
        });
    }

    private static void ReplaceColors(RadialMenu __instance)
    {
        if (__instance.DataContext is not RadialMenuViewModel layer ||
            layer.RadialMenuPanels.FirstOrDefault() is not ReturnRadialMenuPanel back ||
            !Menus.TryGetValue(back, out var selection) || !selection.IsColorLayer(layer) ||
            _frame.GetValue(__instance) is not Grid frame)
            return;

        var slices = __instance.Slices.ToArray();
        int start = slices.Length == 0 ? -1 : frame.Children.IndexOf(slices[0]);
        double inner = __instance.InnerRadius;
        double outer = inner + __instance.OuterRadius;
        if (start < 0 || frame.Children.Count != start + slices.Length * 2 + 3 ||
            !ReferenceEquals(slices[0].DataContext, back) ||
            slices.Skip(1).Any(slice => slice.DataContext?.GetType() != typeof(ColorRadialMenuPanel)) ||
            !double.IsFinite(outer) || inner <= 0 || outer <= inner)
        {
            Log.Write("[CostumeColor] Native Color layout did not match. Kept the stock selector.");
            return;
        }

        // Native Draw appends the outer outline, the white inner outline, and the dark center in that order.
        if (frame.Children[^2] is not RadialPath { Stroke: ISolidColorBrush outline } innerOutline ||
            outline.Color != Colors.White ||
            frame.Children[^1] is not RadialPath { Fill: ISolidColorBrush background } centerFill ||
            background.Color != Color.FromArgb(175, 0, 0, 0))
        {
            Log.Write("[CostumeColor] Native inner outline or center fill did not match. Kept the stock selector.");
            return;
        }

        var wheel = new PaintWheel(inner, outer, selection, selection.InitialColor, _feature, showCenterPreview: false);
        Hooks.MountColorsWheel(__instance, frame, slices, start, wheel);
        innerOutline.IsVisible = false;
        centerFill.IsVisible = false;
        Log.Write("[CostumeColor] Shared color wheel added to native Color submenu.");
    }

    private static bool AllowKeyboardClose(ScreenViewModel __instance) =>
        __instance is not SkinColorMenuScreenViewModel screen ||
        screen.ActiveLayer.RadialMenuPanels.FirstOrDefault() is not ReturnRadialMenuPanel back ||
        !Menus.TryGetValue(back, out var selection) || !selection.IsColorLayer(screen.ActiveLayer) || !selection.IsEditing;
}
