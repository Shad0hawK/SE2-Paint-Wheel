using System.Runtime.InteropServices;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Keen.Game2.Client.UI.Library.Controls.QuickMenu;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2PaintWheel.Game;

internal sealed class BuildColorSampler(Scene scene, ColorHSV? aim, PaintSelection selection, Action dismiss, Feature feature)
{
    private const int RightMouseButton = 0x02;
    private readonly object _gate = new();
    private static BuildColorSampler? _rightGesture;
    private readonly Scene _scene = scene;
    private IPointer? _pointer;
    private DispatcherTimer? _releaseRecovery;
    private bool _sampleGesture;
    private bool _rightHeld;
    private bool _applying;
    private bool _closeRequested;

    // Recovery for a lost Avalonia capture. Sampling itself uses only wheel pointer events.
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    internal static bool OwnsRemovalGesture(Scene scene, ControlActivation activation)
    {
        var owner = Volatile.Read(ref _rightGesture);
        if (owner == null || !ReferenceEquals(owner._scene, scene))
            return false;
        if (GetAsyncKeyState(RightMouseButton) < 0)
            return true;

        // A forced close can reactivate placement before a wheel-owned release reaches the UI.
        // Swallow that release only while the ownership fence still exists.
        return activation is ControlActivation.End or ControlActivation.Cancel;
    }

    internal bool DeferClose()
    {
        lock (_gate)
        {
            if (!_rightHeld && !_applying)
                return false;
            _closeRequested = true;
            return true;
        }
    }

    internal void Attach(PaintWheel wheel)
    {
        QuickMenuScreen? screen = null;

        void OnPress(object? sender, PointerPressedEventArgs e)
        {
            var point = e.GetCurrentPoint(wheel);
            if (point.Properties.PointerUpdateKind != PointerUpdateKind.RightButtonPressed ||
                point.Position.X < 0 || point.Position.Y < 0 ||
                point.Position.X > wheel.Bounds.Width || point.Position.Y > wheel.Bounds.Height)
                return;

            e.Handled = true;
            feature.Run(() =>
            {
                lock (_gate)
                    _rightHeld = true;
                Interlocked.Exchange(ref _rightGesture, this);
                StopRecovery();
                _pointer = e.Pointer;
                _sampleGesture = !point.Properties.IsLeftButtonPressed;
            });
        }

        void OnRelease(object? sender, PointerReleasedEventArgs e)
        {
            if (_pointer != e.Pointer ||
                e.GetCurrentPoint(wheel).Properties.PointerUpdateKind != PointerUpdateKind.RightButtonReleased)
                return;

            e.Handled = true;
            feature.Run(() =>
            {
                _pointer = null;
                StopRecovery();
                bool sample = _sampleGesture;
                int revision = wheel.PreviewRevision;
                Dispatcher.UIThread.Post(() => feature.Run(() => Release(wheel, sample, revision)), DispatcherPriority.Background);
            });
        }

        void OnExit(object? sender, PointerEventArgs e)
        {
            if (_pointer == e.Pointer)
                RecoverRelease(wheel);
        }

        wheel.AttachedToVisualTree += (_, _) =>
        {
            screen = wheel.GetVisualAncestors().OfType<QuickMenuScreen>().FirstOrDefault();
            if (screen == null)
                return;
            screen.AddHandler(InputElement.PointerPressedEvent, OnPress, RoutingStrategies.Tunnel);
            screen.AddHandler(InputElement.PointerReleasedEvent, OnRelease, RoutingStrategies.Tunnel);
            screen.PointerExited += OnExit;
        };
        wheel.DetachedFromVisualTree += (_, _) =>
        {
            if (screen != null)
            {
                screen.RemoveHandler(InputElement.PointerPressedEvent, OnPress);
                screen.RemoveHandler(InputElement.PointerReleasedEvent, OnRelease);
                screen.PointerExited -= OnExit;
                screen = null;
            }
            if (_pointer != null)
                RecoverRelease(wheel);
        };
    }

    private void RecoverRelease(PaintWheel wheel)
    {
        if (_releaseRecovery != null)
            return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _releaseRecovery = timer;
        timer.Tick += (_, _) =>
        {
            if (GetAsyncKeyState(RightMouseButton) < 0)
                return;
            StopRecovery();
            _pointer = null;
            Release(wheel, sample: false, wheel.PreviewRevision);
        };
        timer.Start();
    }

    private void StopRecovery()
    {
        _releaseRecovery?.Stop();
        _releaseRecovery = null;
    }

    private void Release(PaintWheel wheel, bool sample, int revision)
    {
        if (_pointer == null)
            Interlocked.CompareExchange(ref _rightGesture, null, this);
        bool apply;
        lock (_gate)
        {
            _rightHeld = _pointer != null;
            apply = sample && aim.HasValue && !_applying && wheel.GetVisualRoot() != null;
            if (apply)
                _applying = true;
        }
        if (!apply || aim is not { } color)
        {
            ResumeClose(wheel);
            return;
        }

        bool queued = selection.Queue(color, applied => Dispatcher.UIThread.Post(() =>
        {
            if (applied && wheel.GetVisualRoot() != null && wheel.PreviewRevision == revision)
                feature.Run(() => wheel.ShowExternalColor(color));
            Finish(wheel, applied);
        }), buildOnly: true);
        if (!queued)
            Finish(wheel, applied: false);
    }

    private void Finish(PaintWheel wheel, bool applied)
    {
        lock (_gate)
            _applying = false;
        if (!applied)
            Log.Write("[BuildColor] Sample could not be applied.");
        ResumeClose(wheel);
    }

    private void ResumeClose(PaintWheel wheel)
    {
        lock (_gate)
        {
            if (!_closeRequested || _rightHeld || _applying)
                return;
            _closeRequested = false;
        }
        // Let the UI finish processing the release before restoring the placement context.
        Dispatcher.UIThread.Post(() =>
        {
            if (wheel.GetVisualRoot() != null)
                feature.Run(dismiss);
        }, DispatcherPriority.Background);
    }
}
