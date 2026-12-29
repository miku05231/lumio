using System.Runtime.InteropServices;

namespace Lumio.Media;

/// <summary>Makes the calling thread see real pixels, whatever the process manifest says.</summary>
internal readonly struct DpiScope : IDisposable
{
    private readonly IntPtr _before;
    public DpiScope() => _before = SetThreadDpiAwarenessContext(-4); // per monitor aware, version 2
    public void Dispose() { if (_before != 0) SetThreadDpiAwarenessContext(_before); }
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
