using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Keen.Game2.Client.GameSystems.BlockPlacement.BlockPlacer;
using Keen.Game2.Client.UI.BlockPlacement;
using Keen.Game2.Client.UI.InGame;
using Keen.Game2.Client.UI.Library.Controls.QuickMenu;
using Keen.Game2.Client.UI.Library.Controls.RadialMenu;
using Keen.Game2.Simulation.GameSystems.BlockPlacement;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Input;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.UI;
using Keen.VRage.Library.Utils;
using Keen.VRage.UI.Screens;
using SE2Core;

namespace SE2PaintWheel.Game;

internal static class BuildColorMenu
{
    private sealed record Menu(BlockColorMenuScreenViewModel Screen, BlockPlacerPerPlayerData Placer,
        PaintToolPerPlayerData Paint, PaintSelection Selection, BuildColorSampler Sampler);

    private sealed record Aim(ColorHSV? Color);

    private static readonly ConditionalWeakTable<BaseRadialMenuPanel, Menu> Menus = new();
    private static readonly ConditionalWeakTable<BlockPlacerPerPlayerData, Aim> Aims = new();
    private static FieldInfo _frame = null!;
    private static FieldInfo _placerData = null!;
    private static FieldInfo _activePlacerData = null!;
    private static FieldInfo _openColorMenu = null!;
    private static Type _indexedColorPanel = null!;
    private static MethodBase _notifyChanged = null!;
    private static Feature _feature = null!;

    internal static void Declare(Feature paintWheel)
    {
        _feature = Feature.Define("Build color selector donut", feature =>
        {
            _frame = feature.NeedField(typeof(RadialMenu), "_parent")!;
            _placerData = feature.NeedField(typeof(BlockColorMenuScreenViewModel), "_placerData")!;
            _activePlacerData = feature.NeedField(typeof(BlockPlacerEntityComponent), "_placerData")!;
            _openColorMenu = feature.NeedField(typeof(BlockPlacerEntityComponent), "_colorMenu")!;
            _indexedColorPanel = feature.NeedType(typeof(BlockColorMenuScreenViewModel).FullName + "+IndexedColorRadialMenuPanel")!;
            _notifyChanged = feature.NeedMethod(typeof(ObservableObject), "InvokePropertyChanged", args: [typeof(string)])!;
            feature.Postfix(typeof(BlockColorMenuScreenViewModel), ".ctor", typeof(BuildColorMenu), nameof(ObserveConstructor),
                args: [typeof(QuickMenuDefinition), typeof(BlockPlacerPerPlayerData), typeof(PaintToolPerPlayerData)]);
            feature.Prefix(typeof(SessionInGameUISessionComponent), "OpenQuickMenu", typeof(BuildColorMenu), nameof(Register),
                args: [typeof(QuickMenuScreenViewModel)]);
            feature.Prefix(typeof(BlockPlacerEntityComponent), "OpenColorMenu", typeof(BuildColorMenu), nameof(CaptureAim),
                args: []);
            feature.Prefix(typeof(BlockPlacerEntityComponent), "DeleteBlock", typeof(BuildColorMenu), nameof(AllowNativeRemoval),
                args: [typeof(bool), typeof(ControlActivation)]);
            feature.Postfix(typeof(RadialMenu), "Draw", typeof(BuildColorMenu), nameof(ReplaceSelector));
            feature.Prefix(typeof(ScreenViewModel), "OnCloseRequested", typeof(BuildColorMenu), nameof(AllowKeyboardClose));
            feature.Prefix(typeof(ScreenViewModel), "SignalWantsClose", typeof(BuildColorMenu), nameof(AllowClose));
        }, paintWheel);
    }

    private static bool AllowNativeRemoval(BlockPlacerEntityComponent __instance, ControlActivation activation) =>
        !BuildColorSampler.OwnsRemovalGesture(__instance.Entity.Scene, activation);

    private static bool AllowClose(ScreenViewModel __instance) =>
        __instance is not BlockColorMenuScreenViewModel screen ||
        screen.ActiveLayer.RadialMenuPanels.FirstOrDefault() is not { } first ||
        !Menus.TryGetValue(first, out var menu) || !menu.Sampler.DeferClose();

    private static void CaptureAim(BlockPlacerEntityComponent __instance) => _feature.Run(() =>
    {
        if (_openColorMenu.GetValue(__instance) != null ||
            _activePlacerData.GetValue(__instance) is not BlockPlacerPerPlayerData placer)
            return;

        ColorHSV? color = null;
        if (__instance.IsActive() && __instance.ActivePrefab != null && __instance.Building == null &&
            !__instance.IsPasteMode && !__instance.IsPrecisionMode && __instance.Symmetry?.Setup == null &&
            __instance.AlignedBlock.Target is CubeBlockPlacementTarget target)
            color = target.Block.Color;

        // The native opener immediately passes this placer's data to OpenQuickMenu.
        Aims.AddOrUpdate(placer, new Aim(color));
    });

    private static bool AllowKeyboardClose(ScreenViewModel __instance) =>
        __instance is not BlockColorMenuScreenViewModel screen ||
        screen.ActiveLayer.RadialMenuPanels.FirstOrDefault() is not { } first ||
        !Menus.TryGetValue(first, out var menu) || !menu.Selection.IsEditing;

    private static void ObserveConstructor(BlockColorMenuScreenViewModel __instance) =>
        Log.Write($"[BuildColor] Constructor postfix: screen={Describe(__instance)}, layer={Describe(__instance.ActiveLayer)}.");

    private static void Register(SessionInGameUISessionComponent __instance, QuickMenuScreenViewModel quickMenu)
    {
        if (quickMenu is not BlockColorMenuScreenViewModel screen)
            return;
        _feature.Run(() => RegisterBuildPicker(__instance, screen));
    }

    private static void RegisterBuildPicker(SessionInGameUISessionComponent ui, BlockColorMenuScreenViewModel screen)
    {
        var layer = screen.ActiveLayer;
        var first = layer.RadialMenuPanels.FirstOrDefault();
        string trace = $"[BuildColor Register {Describe(screen)}]";
        Log.Write($"{trace} OpenQuickMenu prefix: layer={Describe(layer)}, first={Describe(first)}.");
        // The shared custom-color slot is available only in the local client/server session.
        var client = Sessions.Client;
        if (client == null || Sessions.Server == null || !ReferenceEquals(client.Scene, ui.Entity.Scene))
        {
            Log.Write($"{trace} skipped: no matching local client/server session.");
            return;
        }

        if (first == null || first.GetType() != _indexedColorPanel ||
            _placerData.GetValue(screen) is not BlockPlacerPerPlayerData placer)
        {
            Log.Write($"{trace} skipped: native first color panel or placer data is missing.");
            return;
        }

        var players = client.TryGet<ClientPlayersSessionComponent>();
        var perPlayer = client.TryGet<IPerPlayerData>();
        if (players == null || perPlayer == null)
        {
            Log.Write($"{trace} skipped: native player services unavailable (players={players != null}, per-player data={perPlayer != null}).");
            return;
        }
        var owner = players.LocalPlayerIdentity;
        if (!ReferenceEquals(perPlayer.GetPerPlayerData<BlockPlacerPerPlayerData>(owner), placer))
        {
            Log.Write($"{trace} skipped: screen placer data does not belong to the local player.");
            return;
        }

        var paint = perPlayer.GetPerPlayerData<PaintToolPerPlayerData>(owner);
        var selection = new PaintSelection(client, placer, paint, owner);
        Aims.TryGetValue(placer, out var aim);
        Aims.Remove(placer);
        var sampler = new BuildColorSampler(client.Scene, aim?.Color, selection, screen.DismissCurrent, _feature);
        Menus.AddOrUpdate(first, new Menu(screen, placer, paint, selection, sampler));
        Log.Write($"{trace} registered first color panel {Describe(first)}.");
    }

    private static void ReplaceSelector(RadialMenu __instance)
    {
        if (__instance.DataContext is BlockColorMenuScreenViewModel screen)
            Log.Write($"[BuildColor Draw {Describe(__instance)}] waiting for layer binding on {Describe(screen)}.");
        if (__instance.DataContext is not RadialMenuViewModel layer)
            return;

        var first = layer.RadialMenuPanels.FirstOrDefault();
        if (first == null || first.GetType() != _indexedColorPanel)
            return;
        string trace = $"[BuildColor Draw {Describe(__instance)}]";
        Log.Write($"{trace} postfix: layer={Describe(layer)}, first={Describe(first)}, panels={layer.RadialMenuPanels.Count}.");
        if (!Menus.TryGetValue(first, out var menu))
        {
            Log.Write($"{trace} skipped: first color panel has no registration.");
            return;
        }
        if (_frame.GetValue(__instance) is not Grid frame)
        {
            Log.Write($"{trace} skipped: native radial frame is not ready.");
            return;
        }

        double inner = __instance.InnerRadius;
        double outer = inner + __instance.OuterRadius;
        if (!double.IsFinite(outer) || inner <= 0 || outer <= inner)
        {
            Log.Write($"{trace} skipped: invalid native radii (inner={inner}, outer={outer}).");
            return;
        }

        int index = menu.Placer.PaletteIndex;
        if ((uint)index >= (uint)menu.Paint.Palette.Count)
        {
            Log.Write($"{trace} skipped: palette index {index} is outside {menu.Paint.Palette.Count} entries.");
            return;
        }

        var slices = __instance.Slices.ToArray();
        int start = slices.Length == 0 ? -1 : frame.Children.IndexOf(slices[0]);
        if (start < 0 || frame.Children.Count != start + slices.Length * 2 + 3 ||
            !ReferenceEquals(slices[0].DataContext, first))
        {
            Log.Write($"{trace} skipped: unexpected native radial layout.");
            return;
        }

        var wheel = new PaintWheel(inner, outer, menu.Selection, menu.Paint.Palette[index]) { ZIndex = 1 };
        var configuration = Singleton<DefinitionManager>.Instance.GetConfiguration<RadialMenuAvaloniaConfiguration>();
        var back = new RadialSlice
        {
            DataContext = new ReturnRadialMenuPanel(configuration.QuickMenuReturnIcon, configuration.QuickMenuReturnHoverIcon),
            Index = 0,
            Angle = 360d / (slices.Length + 1)
        };
        back.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
                _feature.Run(menu.Screen.DismissCurrent);
        }, RoutingStrategies.Bubble);
        Hooks.PlaceReturn(back, __instance, wheel);

        // Match the advanced wheel frame while the build layer keeps its native palette panels.
        for (int i = 0; i <= slices.Length; i++)
            frame.Children[start + slices.Length + i].IsVisible = false;
        foreach (var slice in slices)
            slice.IsVisible = false;
        menu.Sampler.Attach(wheel);
        frame.Children.Add(wheel);
        frame.Children.Add(back);
        Log.Write($"{trace} shared Paint Colors wheel added; hid {slices.Length} native color slices.");
    }

    private static string Describe(object? value) => value == null
        ? "null"
        : $"{value.GetType().Name}#{RuntimeHelpers.GetHashCode(value):X8}";

    internal static void ApplyPlacementIndex(BlockPlacerPerPlayerData placer, int index, bool changedColor)
    {
        if (placer.PaletteIndex != index)
            placer.PaletteIndex = index;
        else if (changedColor)
            _notifyChanged.Invoke(placer, [nameof(BlockPlacerPerPlayerData.PaletteIndex)]);
    }
}
