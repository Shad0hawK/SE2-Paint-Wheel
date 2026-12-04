using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using SlicePath = Avalonia.Controls.Shapes.Path;
using Keen.Game2.Client.GameSystems.Toolbars.PaintTool;
using Keen.Game2.Client.UI.Library.Controls.QuickMenu;
using Keen.Game2.Client.UI.Library.Controls.RadialMenu;
using Keen.Game2.Client.WorldObjects.Tools;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.VRage.DCS.Components;

using Keen.VRage.DCS.Scenes;
using Keen.VRage.UI.Screens;
using SE2Core;

namespace SE2PaintWheel.Game;

[FeatureDeclarations]
internal static class Hooks
{
    private static readonly ConditionalWeakTable<ReturnRadialMenuPanel, PaintSelection> ColorMenus = new();
    private static readonly ConditionalWeakTable<PaintToolMenuScreenViewModel, PaintSelection> ActivePaintMenus = new();
    private sealed record ReturnOffset(double Y, SolidColorBrush Ink);
    private static readonly ConditionalWeakTable<RadialSlice, ReturnOffset> ReturnOffsets = new();
    private static FieldInfo _radialContent = null!;
    private static FieldInfo _owner = null!;
    private static FieldInfo _paintTool = null!;
    internal static Feature Main { get; private set; } = null!;

    public static void Declare()
    {
        Main = Feature.Define("Paint Colors wheel", feature =>
        {
            _radialContent = feature.NeedField(typeof(RadialMenu), "_parent")!;
            _owner = feature.NeedField(typeof(PaintToolControllableComponent), "_owner")!;
            _paintTool = feature.NeedField(typeof(PaintToolMenuScreenViewModel), "_paintToolControllable")!;
            feature.Prefix(typeof(PaintToolMenuScreenViewModel), "SelectionChanged", typeof(Hooks), nameof(RegisterColors),
                args: [typeof(BaseRadialMenuPanel)]);
            feature.Postfix(typeof(RadialMenu), "Draw", typeof(Hooks), nameof(DecorateColors));
            feature.Postfix(typeof(RadialSlice), "OnApplyTemplate", typeof(Hooks), nameof(PositionReturn),
                args: [typeof(TemplateAppliedEventArgs)]);
            feature.Prefix(typeof(ScreenViewModel), "OnCloseRequested", typeof(Hooks), nameof(AllowKeyboardClose));
            feature.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(AfterSceneTick), args: [typeof(bool)]);
        });
        BuildColorMenu.Declare(Main);
        CostumeColorMenu.Declare(Main);
    }

    private static void RegisterColors(PaintToolMenuScreenViewModel __instance, BaseRadialMenuPanel? panel)
    {
        string trace = $"[WheelDiag RegisterColors {RuntimeHelpers.GetHashCode(__instance):X8}]";
        Log.Write($"{trace} entered; selected panel={Describe(panel)}.");
        if (panel is not PaintToolColorSubMenu colors)
        {
            Log.Write($"{trace} skipped: selected panel is not PaintToolColorSubMenu.");
            return;
        }

        var panels = colors.SubMenu.Panels.Values;
        Log.Write($"{trace} Colors recognized; submenu panel count={panels.Length}.");
        if (panels.IsEmpty)
        {
            Log.Write($"{trace} skipped: Colors submenu has no panels.");
            return;
        }

        var first = panels[0];
        if (first is not ReturnRadialMenuPanel back)
        {
            Log.Write($"{trace} skipped: first submenu panel is {Describe(first)}, expected ReturnRadialMenuPanel.");
            return;
        }

        Log.Write($"{trace} Return detected: {Describe(back)}.");
        var tool = _paintTool.GetValue(__instance);
        if (tool is not PaintToolControllableComponent paintToolControllable)
        {
            Log.Write($"{trace} skipped: view model paint tool is {Describe(tool)}, expected PaintToolControllableComponent.");
            return;
        }

        var ownerValue = _owner.GetValue(paintToolControllable);
        if (ownerValue is not IOwnerProvider owner)
        {
            Log.Write($"{trace} skipped: paint tool owner is {Describe(ownerValue)}, expected IOwnerProvider.");
            return;
        }

        bool alreadyRegistered = ColorMenus.TryGetValue(back, out _);
        var selection = new PaintSelection(paintToolControllable, owner.Owner);
        ColorMenus.AddOrUpdate(back, selection);
        ActivePaintMenus.AddOrUpdate(__instance, selection);
        Log.Write($"{trace} {(alreadyRegistered ? "refreshed" : "created")} Colors registration with {Describe(back)}.");
    }

    private static void DecorateColors(RadialMenu __instance)
    {
        string trace = $"[WheelDiag DecorateColors {RuntimeHelpers.GetHashCode(__instance):X8}]";
        var context = __instance.DataContext;
        Log.Write($"{trace} entered; data context={Describe(context)}.");
        if (context is not RadialMenuViewModel layer)
        {
            Log.Write($"{trace} skipped: data context is not RadialMenuViewModel.");
            return;
        }

        var first = layer.RadialMenuPanels.FirstOrDefault();
        Log.Write($"{trace} layer panels={layer.RadialMenuPanels.Count}; first={Describe(first)}.");
        if (first is not ReturnRadialMenuPanel back)
        {
            Log.Write($"{trace} skipped: first layer panel is not ReturnRadialMenuPanel.");
            return;
        }
        if (!ColorMenus.TryGetValue(back, out var paint))
        {
            Log.Write($"{trace} skipped: {Describe(back)} has no Colors registration.");
            return;
        }

        var content = _radialContent.GetValue(__instance);
        Log.Write($"{trace} registered Colors recognized; radial content={Describe(content)}.");
        if (content is not Grid frame)
        {
            Log.Write($"{trace} skipped: radial content is not a Grid.");
            return;
        }
        if (frame.Children.OfType<PaintWheel>().Any())
        {
            Log.Write($"{trace} skipped: the frame already contains a PaintWheel.");
            return;
        }

        var slices = __instance.Slices.ToArray();
        // The stock Draw method inserts the slices, one divider per slice, then three frame paths.
        int start = slices.Length == 0 ? -1 : frame.Children.IndexOf(slices[0]);
        int expected = start + slices.Length * 2 + 3;
        Log.Write($"{trace} layout: slices={slices.Length}, first slice child index={start}, frame children={frame.Children.Count}, expected={expected}.");
        if (start < 0)
        {
            Log.Write($"{trace} skipped: {(slices.Length == 0 ? "no slices" : "first slice is absent from frame children")}.");
            return;
        }
        if (frame.Children.Count != expected)
        {
            Log.Write($"{trace} skipped: frame child count mismatch; children: {string.Join(", ", frame.Children.Select(Describe))}.");
            return;
        }
        if (slices[0].DataContext != back)
        {
            Log.Write($"{trace} skipped: first slice context is {Describe(slices[0].DataContext)}, expected {Describe(back)}.");
            return;
        }
        var unexpected = slices.Skip(1).FirstOrDefault(slice => slice.DataContext is not ColorRadialMenuPanel);
        if (unexpected != null)
        {
            Log.Write($"{trace} skipped: slice {Array.IndexOf(slices, unexpected)} context is {Describe(unexpected.DataContext)}, expected ColorRadialMenuPanel.");
            return;
        }

        Log.Write($"{trace} stock layout matched; constructing wheel with inner={__instance.InnerRadius}, outer={__instance.OuterRadius}.");
        var wheel = new PaintWheel(__instance.InnerRadius, __instance.InnerRadius + __instance.OuterRadius,
            paint, paint.InitialColor);
        MountColorsWheel(__instance, frame, slices, start, wheel);
        Log.Write($"{trace} wheel added; {slices.Length - 1} stock color slices hidden.");
    }

    internal static void MountColorsWheel(RadialMenu menu, Grid frame, RadialSlice[] slices, int start, PaintWheel wheel)
    {
        for (int i = 0; i <= slices.Length; i++)
            frame.Children[start + slices.Length + i].IsVisible = false;
        foreach (var slice in slices.Skip(1))
            slice.IsVisible = false;
        wheel.ZIndex = 1;
        PlaceReturn(slices[0], menu, wheel);
        frame.Children.Add(wheel);
    }

    internal static void PlaceReturn(RadialSlice slice, RadialMenu menu, PaintWheel wheel)
    {
        slice.ZIndex = 2;
        ReturnOffsets.Add(slice, new ReturnOffset(menu.InnerRadius + menu.OuterRadius / 2 - 148, wheel.Ink));
        PositionReturn(slice);
    }

    private static string Describe(object? value) => value == null
        ? "null"
        : $"{value.GetType().Name}#{RuntimeHelpers.GetHashCode(value):X8}";

    private static void PositionReturn(RadialSlice __instance)
    {
        if (!ReturnOffsets.TryGetValue(__instance, out var offset))
            return;

        __instance.RenderTransform = new TranslateTransform(0, offset.Y);
        foreach (var path in __instance.GetVisualDescendants().OfType<SlicePath>())
        {
            if (path.Name is "PART_SliceBackground" or "PART_Slice")
            {
                // Transparent brushes keep the stock paths and pointer routing in place.
                path.Fill = Brushes.Transparent;
                path.Stroke = Brushes.Transparent;
            }
        }
        var content = __instance.GetVisualDescendants().OfType<Grid>()
            .FirstOrDefault(grid => grid.Name == "PART_SliceContent");
        if (content == null)
            return;

        void RestoreNativeContent()
        {
            foreach (var image in content.GetVisualDescendants().OfType<Image>())
                image.RenderTransform = new ScaleTransform(0.5, 0.5);
            foreach (var label in content.GetVisualDescendants().OfType<TextBlock>())
            {
                label.Foreground = offset.Ink;
                label.RenderTransform = new TranslateTransform(0, -30);
            }
        }

        RestoreNativeContent();
        // The stock content presenter may instantiate the icon and label on the next layout.
        if (!content.GetVisualDescendants().OfType<Image>().Any())
        {
            void OnLayoutUpdated(object? sender, EventArgs args)
            {
                if (!content.GetVisualDescendants().OfType<Image>().Any())
                    return;
                content.LayoutUpdated -= OnLayoutUpdated;
                RestoreNativeContent();
            }
            content.LayoutUpdated += OnLayoutUpdated;
        }
    }

    private static bool AllowKeyboardClose(ScreenViewModel __instance) =>
        __instance is not PaintToolMenuScreenViewModel menu ||
        !ActivePaintMenus.TryGetValue(menu, out var paint) || !paint.IsEditing;

    private static void AfterSceneTick(Scene __instance) => PaintSelection.Advance(__instance);
}
