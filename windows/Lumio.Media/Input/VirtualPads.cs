using Lumio.Core;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Exceptions;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace Lumio.Media;

/// <summary>Virtual Xbox 360 controllers on the ViGEm bus. A controller appears with the first state that arrives for it.</summary>
internal sealed class VirtualPads : IDisposable
{
    private sealed class Pad
    {
        public IXbox360Controller? Controller;
        public PadState Last;
        public bool HasState, Connecting;
    }

    private readonly object _gate = new();
    private readonly Pad[] _pads = [new(), new(), new(), new()];
    private ViGEmClient? _client;
    private bool _missing, _disposed;

    public event Action<int, ushort, ushort>? Rumble;

    /// <summary>Checked once: a bus that gets installed later is found after a restart.</summary>
    public static bool Supported => Checked.Value;

    private static readonly Lazy<bool> Checked = new(() =>
    {
        try
        {
            using var client = new ViGEmClient();
            return true;
        }
        catch (Exception ex) when (IsBusProblem(ex))
        {
            MediaLog.Info("No virtual controllers: " + ex.GetType().Name);
            return false;
        }
    });

    private static bool IsBusProblem(Exception ex) => ex is VigemBusNotFoundException or VigemBusAccessFailedException
        or VigemBusVersionMismatchException or VigemAllocFailedException or DllNotFoundException or System.ComponentModel.Win32Exception;

    public void Apply(int index, in PadState state)
    {
        if (index is < 0 or > 3) return;
        lock (_gate)
        {
            if (_disposed || _missing) return;
            var pad = _pads[index];
            pad.Last = state;
            pad.HasState = true;
            if (pad.Controller != null) Submit(pad);
            else if (!pad.Connecting)
            {
                // Plugging in takes a while; the network thread must not wait for it.
                pad.Connecting = true;
                ThreadPool.QueueUserWorkItem(_ => Connect(index));
            }
        }
    }

    private void Connect(int index)
    {
        IXbox360Controller? controller = null;
        try
        {
            ViGEmClient client;
            lock (_gate)
            {
                if (_disposed) return;
                client = _client ??= new ViGEmClient();
            }

            controller = client.CreateXbox360Controller();
            controller.AutoSubmitReport = false;
            controller.FeedbackReceived += (_, e) => Rumble?.Invoke(index, (ushort)(e.LargeMotor * 257), (ushort)(e.SmallMotor * 257));
            controller.Connect();
            lock (_gate)
            {
                if (!_disposed)
                {
                    _pads[index].Controller = controller;
                    controller = null;
                    Submit(_pads[index]);
                }
            }
        }
        catch (Exception ex) when (IsBusProblem(ex) || ex is VigemNoFreeSlotException or VigemAlreadyConnectedException or InvalidOperationException)
        {
            MediaLog.Warn("Virtual controller", ex);
            lock (_gate) _missing = true;
        }
        finally
        {
            Unplug(controller);
            lock (_gate) _pads[index].Connecting = false;
        }
    }

    private static void Submit(Pad pad)
    {
        var (c, s) = (pad.Controller!, pad.Last);
        try
        {
            c.SetButtonsFull(s.Buttons);
            c.SetSliderValue(Xbox360Slider.LeftTrigger, s.Lt);
            c.SetSliderValue(Xbox360Slider.RightTrigger, s.Rt);
            c.SetAxisValue(Xbox360Axis.LeftThumbX, s.Lx);
            c.SetAxisValue(Xbox360Axis.LeftThumbY, s.Ly);
            c.SetAxisValue(Xbox360Axis.RightThumbX, s.Rx);
            c.SetAxisValue(Xbox360Axis.RightThumbY, s.Ry);
            c.SubmitReport();
        }
        catch (Exception ex) when (ex is VigemInvalidTargetException or VigemBusNotFoundException or System.ComponentModel.Win32Exception)
        {
            MediaLog.Warn("Virtual controller went away", ex);
            pad.Controller = null;
            // The plug-in object is useless after this, but it still holds a client reference until it is let go.
            Unplug(c);
        }
    }

    /// <summary>Lets go of all sticks and buttons, the controllers stay plugged in.</summary>
    public void Centre()
    {
        lock (_gate)
            foreach (var pad in _pads)
            {
                pad.Last = default;
                if (pad.Controller != null) Submit(pad);
            }
    }

    private static void Unplug(IXbox360Controller? controller)
    {
        if (controller == null) return;
        try { controller.Disconnect(); }
        catch (Exception ex) when (ex is VigemTargetNotPluggedInException or VigemTargetUninitializedException) { MediaLog.Debug("Controller was not plugged in"); }
        catch (Exception ex) when (ex is VigemInvalidTargetException or VigemBusNotFoundException or System.ComponentModel.Win32Exception) { MediaLog.Debug("Controller was already gone"); }
        (controller as IDisposable)?.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var pad in _pads)
            {
                Unplug(pad.Controller);
                pad.Controller = null;
            }
        }

        // A connect that is still running holds the client; it unplugs its controller by itself.
        for (var i = 0; i < 200 && Array.Exists(_pads, p => Volatile.Read(ref p.Connecting)); i++) Thread.Sleep(10);
        _client?.Dispose();
    }
}
