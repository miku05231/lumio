using Lumio.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Lumio.App;

/// <summary>Command line. Unknown words are ignored so that newer shortcuts do not break older versions.</summary>
public sealed record Options
{
    public bool Demo { get; init; }
    public string? Theme { get; init; }
    public string? Page { get; init; }
    public (int W, int H)? Size { get; init; }
    public string? Connect { get; init; }
    public bool Extend { get; init; }
    public bool FullScreen { get; init; }
    public bool Minimized { get; init; }
    /// <summary>First start after an update: true when it worked, false when the old version is back.</summary>
    public bool? Updated { get; init; }
    public string? Shot { get; init; }
    public string? State { get; init; }
    /// <summary>Folder for a burst of frames of the transition that leads to State.</summary>
    public string? Burst { get; init; }
    public string? Test { get; init; }
    public bool Contrast { get; init; }
    public bool ReduceMotion { get; init; }
    /// <summary>Where this run keeps its state. Filled in by Main after the folder has been resolved.</summary>
    public string? Folder { get; init; }

    public static Options Parse(string[] a)
    {
        var o = new Options();
        for (int i = 0; i < a.Length; i++)
        {
            string? Next() => i + 1 < a.Length && !a[i + 1].StartsWith("--") ? a[++i] : null;
            switch (a[i])
            {
                case "--demo": o = o with { Demo = true }; break;
                case "--theme": o = o with { Theme = Next() }; break;
                case "--page": o = o with { Page = Next() }; break;
                case "--size":
                    var p = (Next() ?? "").Split('x', 'X');
                    if (p.Length == 2 && int.TryParse(p[0], out int w) && int.TryParse(p[1], out int h) && w > 0 && h > 0) o = o with { Size = (w, h) };
                    break;
                case "--folder": o = o with { Folder = Next() }; break;
            case "--connect": o = o with { Connect = Next() }; break;
                case "--extend": o = o with { Extend = true }; break;
                case "--fullscreen": o = o with { FullScreen = true }; break;
                case "--minimized": o = o with { Minimized = true }; break;
                case "--updated": o = o with { Updated = true }; break;
                case "--update-failed": o = o with { Updated = false }; break;
                case "--shot": o = o with { Shot = Next() }; break;
                case "--state": o = o with { State = Next() }; break;
                case "--burst": o = o with { Burst = Next() }; break;
                case "--test": o = o with { Test = Next() }; break;
                case "--contrast": o = o with { Contrast = true }; break;
                case "--reduce-motion": o = o with { ReduceMotion = true }; break;
            }
        }
        return o;
    }

    /// <summary>Screenshot and test runs stay away from the user's running copy, state and foreground.</summary>
    public bool Detached => Shot != null || Burst != null || Test != null;
}

public static class Program
{
    public static readonly long StartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    public static Options Options { get; private set; } = new();
    public static SingleInstance? Instance { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
#if REAL_CORE
        if (args is ["--test-encoders", var report, var known, var card]) return Lumio.Media.EncoderTests.RunHere(report, known, card);
#endif
        if (args is ["--finish-update", var pid, var place, .. var rest]) return UpdateFinisher.Run(pid, place, rest);
        Options = Options.Parse(args);
        bool demo = AppComposition.IsDemo(Options);
        string folder = Options.Detached
            ? Path.Combine(Path.GetTempPath(), "LumioDemo", "run-" + Environment.ProcessId)
            : demo ? Path.Combine(Path.GetTempPath(), "LumioDemo", "app")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lumio", "app");
        // Lets automated runs keep their state next to the build instead of the user's temp folder.
        if (Environment.GetEnvironmentVariable("LUMIO_DATA_DIR") is { Length: > 0 } dataDir)
            folder = Path.GetFullPath(Path.Combine(dataDir, Options.Detached ? "run-" + Environment.ProcessId : "app"));
        if (Options.Folder is { Length: > 0 } chosen) folder = Path.GetFullPath(chosen);
        Options = Options with { Folder = folder };
        try { Log.Open(folder); }
        catch (Exception e) { System.Diagnostics.Trace.WriteLine("no log file: " + e.Message); }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Warn("fatal: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Error("background task", e.Exception); e.SetObserved(); };

        if (!Options.Detached)
        {
            Instance = new SingleInstance(demo ? "LumioDemo" : "Lumio");
            if (!Instance.First)
            {
                bool sent = Instance.Forward(args);
                Instance.Dispose();
                return sent ? 0 : 1;
            }
        }
        Log.Info($"start {Diagnostics.Version}{(demo ? " demo" : "")}");
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            var app = new App(folder);
            GC.KeepAlive(app);
        });
        Instance?.Dispose();
        if (Options.Detached && Environment.GetEnvironmentVariable("LUMIO_KEEP_RUN") != "1") TryClean(folder);
        return Environment.ExitCode;
    }

    private static void TryClean(string folder)
    {
        try { Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.WriteLine(e.Message); }
    }
}
