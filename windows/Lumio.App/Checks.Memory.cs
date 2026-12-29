using System.Diagnostics;
using System.Runtime.InteropServices;
using Lumio.App.Demo;
using Lumio.Core;
using Microsoft.UI.Xaml;

namespace Lumio.App;

internal sealed partial class Checks
{
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint process, uint flags);
    [DllImport("kernel32.dll")] private static extern bool GetProcessHandleCount(nint process, out uint count);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, nint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, ref uint count, nint items);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhItem
    {
        public nint Name;
        public uint Status;
        public long Value;
    }

    private static long ReadPdhArray(nint counter)
    {
        uint size = 0, count = 0;
        uint result = PdhGetFormattedCounterArrayW(counter, 0x00000400, ref size, ref count, 0);
        if (result == 0x800007D2 && size > 0)
        {
            nint buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                result = PdhGetFormattedCounterArrayW(counter, 0x00000400, ref size, ref count, buffer);
                if (result != 0) return -1;
                long total = 0;
                int stride = Marshal.SizeOf<PdhItem>();
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PdhItem>(buffer + i * stride);
                    if (item.Status is 0 or 1) total += item.Value;
                }
                return total;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return result == 0 && count == 0 ? 0 : -1;
    }

    /// <summary>Dedicated and shared GPU bytes used by this process, read from the Windows GPU Process Memory counters.</summary>
    private static (long Dedicated, long Shared) GpuMemoryOf(int pid)
    {
        if (PdhOpenQueryW(null, 0, out nint query) != 0) return (-1, -1);
        try
        {
            string prefix = $"\\GPU Process Memory(pid_{pid}_";
            if (PdhAddEnglishCounterW(query, prefix + "*)\\Dedicated Usage", 0, out nint dedicated) != 0) return (-1, -1);
            if (PdhAddEnglishCounterW(query, prefix + "*)\\Shared Usage", 0, out nint shared) != 0) return (-1, -1);
            PdhCollectQueryData(query);
            Thread.Sleep(40);
            PdhCollectQueryData(query);
            return (ReadPdhArray(dedicated), ReadPdhArray(shared));
        }
        finally { PdhCloseQuery(query); }
    }

    private static string Mb(long bytes) => bytes < 0 ? "n/a" : $"{bytes / 1048576.0:0.0}";

    /// <summary>One complete resource line for the round-three memory work.</summary>
    private void Metric(string tag, Process p)
    {
        p.Refresh();
        uint handles = 0;
        GetProcessHandleCount(p.Handle, out handles);
        var gpu = GpuMemoryOf(p.Id);
        Line($"metric {tag}: priv={p.PrivateMemorySize64 / 1048576.0:0.0}MB ws={p.WorkingSet64 / 1048576.0:0.0}MB handles={handles} gdi={GetGuiResources(p.Handle, 0)} user={GetGuiResources(p.Handle, 1)} gpuDedicated={Mb(gpu.Dedicated)}MB gpuShared={Mb(gpu.Shared)}MB managed={GC.GetTotalMemory(false) / 1048576.0:0.0}MB threads={p.Threads.Count}");
    }

    private void Mem(string tag, Process p)
    {
        p.Refresh();
        uint handles = 0;
        GetProcessHandleCount(p.Handle, out handles);
        Line($"mem {tag}: priv={p.PrivateMemorySize64 / 1048576.0:0.0} ws={p.WorkingSet64 / 1048576.0:0.0} managed={GC.GetTotalMemory(false) / 1048576.0:0.0} handles={handles} threads={p.Threads.Count} gdi={GetGuiResources(p.Handle, 0)} user={GetGuiResources(p.Handle, 1)}");
    }

    /// <summary>Isolates native resources held by a single presenter or scene.</summary>
    private async Task MemProbeAsync()
    {
        using var p = Process.GetCurrentProcess();
        await Task.Delay(500);
        Mem("start", p);
        for (int i = 1; i <= 6; i++)
        {
            using (var s = new SynthScene(0)) { }
            await Task.Delay(120);
            Mem("scene " + i, p);
        }
        for (int i = 1; i <= 6; i++)
        {
            var d = new DemoPresenter(0);
            d.Configure(new VideoFormat(VideoCodec.Hevc, 1920, 1080, 60, 28000));
            d.Resize(1280, 720, 1, 1);
            d.Play(true);
            await Task.Delay(500);
            d.Dispose();
            await Task.Delay(250);
            Mem("presenter " + i, p);
        }
#if REAL_CORE
        for (int i = 1; i <= 6; i++)
        {
            var v = new Lumio.Media.LumioMediaFactory().CreatePresenter();
            v.Configure(new VideoFormat(VideoCodec.Hevc, 1920, 1080, 60, 28000));
            v.Resize(1280, 720, 1, 1);
            await Task.Delay(400);
            v.Dispose();
            await Task.Delay(250);
            Mem("media presenter " + i, p);
        }
#endif
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(800);
        Mem("end", p);

        await _hub.Node.StartAsync();
        await PerfShowAsync();
        await Task.Delay(600);
        Mem("ui start", p);
        var olds = new List<WeakReference>();
        for (int i = 1; i <= 6; i++)
        {
            _main.Connect("LM-DEM0-4K7Q", StreamMode.Mirror, null);
            Lumio.App.Session.SessionView? view = _main.Session!;
            view.KeepSize = true;
            await Eventually(() => view.Controller.Phase == SessionPhase.Streaming, 6000);
            await Eventually(() => view.Surface.Visibility == Visibility.Visible, 3500);
            await Task.Delay(500);
            var weakView = new WeakReference(view);
            var weakCtl = new WeakReference(view.Controller);
            var weakPresenter = new WeakReference(view.Controller.Session!.Presenter);
            var weakSurface = new WeakReference(view.Surface);
            var weakContent = new WeakReference(view.Content);
            olds.Add(weakCtl);
            olds.Add(weakPresenter);
            Line($"mem ui {i} before close: parent={view.Parent?.GetType().Name ?? "null"} xamlRoot={(view.XamlRoot != null)} sessions={_hub.Sessions.Count}");
            view.RequestClose();
            await Eventually(() => _main.Session == null, 5000);
            Line($"mem ui {i} after close: parent={view.Parent?.GetType().Name ?? "null"} xamlRoot={(view.XamlRoot != null)}");
            await Task.WhenAny(_main.Closing, Task.Delay(5000));
            view = null;
            await Task.Delay(700);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(200);
            Mem($"ui {i} (viewAlive={weakView.IsAlive} ctlAlive={weakCtl.IsAlive} presenterAlive={weakPresenter.IsAlive} surfaceAlive={weakSurface.IsAlive} contentAlive={weakContent.IsAlive} retiredAlive={olds.Count(w => w.IsAlive)}/{olds.Count}) sessions={_hub.Sessions.Count}", p);
        }

        _hub.Settings.ReduceMotion = true;
        _hub.SaveSettings();
        for (int i = 1; i <= 3; i++)
        {
            _main.Connect("LM-DEM0-4K7Q", StreamMode.Mirror, null);
            Lumio.App.Session.SessionView? view = _main.Session!;
            view.KeepSize = true;
            await Eventually(() => view.Controller.Phase == SessionPhase.Streaming, 6000);
            await Eventually(() => view.Surface.Visibility == Visibility.Visible, 3500);
            await Task.Delay(500);
            var weakView = new WeakReference(view);
            view.RequestClose();
            await Eventually(() => _main.Session == null, 5000);
            view = null;
            await Task.Delay(700);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(200);
            Mem($"ui reduced {i} (viewAlive={weakView.IsAlive})", p);
        }
    }
}
