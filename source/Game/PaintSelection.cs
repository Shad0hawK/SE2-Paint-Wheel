using System.Runtime.CompilerServices;
using Keen.Game2.Client.WorldObjects.Tools;
using Keen.Game2.Simulation.GameSystems.BlockPlacement;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Multiplayer.NetworkStories;
using SE2Core;

namespace SE2PaintWheel.Game;

internal sealed class PaintSelection : IWheelSelection
{
    private sealed class Slot(int index)
    {
        internal int Index { get; } = index;
    }

    private sealed class Commit(PaintSelection selection, Session client, Session server, ColorHSV color,
        Action<bool> completed, bool buildOnly)
    {
        internal readonly PaintSelection Selection = selection;
        internal readonly Session Client = client;
        internal readonly Session Server = server;
        internal readonly ColorHSV Color = color;
        internal readonly Action<bool> Completed = completed;
        internal readonly bool BuildOnly = buildOnly;
        internal readonly long Deadline = Environment.TickCount64 + 10_000;
        internal volatile int Index = -1;
        internal bool Sent;
        internal bool ReuseExisting;
    }

    private static readonly ConditionalWeakTable<PaintToolPerPlayerData, Slot> Slots = new();
    private static readonly ConditionalWeakTable<PaintToolPerPlayerData, Slot> SamplingSlots = new();
    private static readonly ConditionalWeakTable<PaintToolPerPlayerData, BlockPlacerPerPlayerData> BuildPlacers = new();
    private static Commit? _pending;
    private readonly PaintToolControllableComponent? _tool;
    private readonly BlockPlacerPerPlayerData? _placer;
    private readonly PaintToolPerPlayerData? _buildPaintData;
    private readonly IdentityId _owner;
    private readonly Scene _clientScene;

    internal PaintSelection(PaintToolControllableComponent tool, IdentityId owner)
    {
        _tool = tool;
        _owner = owner;
        _clientScene = tool.Entity.Scene;
        InitialColor = tool.Color;
    }

    internal PaintSelection(Session client, BlockPlacerPerPlayerData placer,
        PaintToolPerPlayerData paintData, IdentityId owner)
    {
        _clientScene = client.Scene;
        _placer = placer;
        _buildPaintData = paintData;
        _owner = owner;
    }

    internal ColorHSV InitialColor { get; }
    internal volatile bool IsEditing;

    bool IWheelSelection.IsEditing
    {
        get => IsEditing;
        set => IsEditing = value;
    }

    bool IWheelSelection.Queue(ColorHSV color, Action<bool> completed) => Queue(color, completed);

    internal bool Queue(ColorHSV color, Action<bool> completed, bool buildOnly = false)
    {
        var client = Sessions.Client;
        var server = Sessions.Server;
        if (client == null || server == null || !ReferenceEquals(client.Scene, _clientScene) ||
            (buildOnly && _placer == null))
            return false;

        var replaced = Interlocked.Exchange(ref _pending, new Commit(this, client, server, color, completed, buildOnly));
        replaced?.Completed(false);
        return true;
    }

    internal static void Advance(Scene scene)
    {
        var request = Volatile.Read(ref _pending);
        if (request == null || !ReferenceEquals(scene, request.Server.Scene) &&
            !ReferenceEquals(scene, request.Client.Scene))
            return;

        if (!ReferenceEquals(request.Client, Sessions.Client) || !ReferenceEquals(request.Server, Sessions.Server) ||
            Environment.TickCount64 > request.Deadline)
        {
            if (Interlocked.CompareExchange(ref _pending, null, request) == request)
            {
                Log.Write("Custom paint selection expired before the palette update completed.");
                request.Completed(false);
            }
            return;
        }

        if (ReferenceEquals(scene, request.Server.Scene))
        {
            if (request.Index < 0)
            {
                var data = request.Server.SessionComponents.Components.OfType<IPerPlayerData>().Single()
                    .GetPerPlayerData<PaintToolPerPlayerData>(request.Selection._owner);
                if (request.Selection._placer != null)
                {
                    for (int i = 0; i < data.Palette.Count; i++)
                    {
                        if (data.Palette[i].Values != request.Color.Values)
                            continue;
                        request.ReuseExisting = true;
                        request.Index = i;
                        return;
                    }
                }
                var slots = request.BuildOnly ? SamplingSlots : Slots;
                if (!slots.TryGetValue(data, out var slot) || (request.BuildOnly &&
                    (slot.Index >= data.Palette.Count || slot.Index == data.PaletteIndex ||
                     slot.Index == request.Selection._buildPaintData!.PaletteIndex)))
                {
                    slot = new Slot(data.Palette.Count);
                    data.Palette.Add(data.Color);
                    slots.AddOrUpdate(data, slot);
                }
                if (slot.Index < data.Palette.Count)
                    request.Index = slot.Index;
            }
            return;
        }

        int index = request.Index;
        var selection = request.Selection;
        var clientData = selection._buildPaintData;
        if (selection._tool is { } tool && ReferenceEquals(tool.Entity.Scene, scene))
            clientData = tool.PaintData;
        if (index < 0 || clientData == null || index >= clientData.Palette.Count)
            return;

        if (!request.Sent && !request.ReuseExisting)
        {
            if (request.BuildOnly && index == clientData.PaletteIndex)
            {
                request.Index = -1;
                return;
            }
            PaintToolPerPlayerData.SetPaintColor(request.Client, request.Color, index).SkipWait();
            request.Sent = true;
        }

        if (clientData.Palette[index].Values == request.Color.Values &&
            Interlocked.CompareExchange(ref _pending, null, request) == request)
        {
            bool paintIndexChanged = clientData.PaletteIndex != index;
            if (!request.BuildOnly)
                clientData.PaletteIndex = index;
            if (selection._placer is { } placer)
            {
                BuildPlacers.AddOrUpdate(clientData, placer);
                BuildColorMenu.ApplyPlacementIndex(placer, index, request.Sent);
            }
            else if (!paintIndexChanged && BuildPlacers.TryGetValue(clientData, out var buildPlacer) &&
                buildPlacer.PaletteIndex == index)
            {
                // The native preview watches index notifications, even when the shared slot is edited in place.
                BuildColorMenu.ApplyPlacementIndex(buildPlacer, index, changedColor: true);
            }
            Log.Write("Custom paint color selected.");
            request.Completed(true);
        }
    }
}
