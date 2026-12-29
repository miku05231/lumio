using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Lumio.Core;

/// <summary>What a viewer may ask this computer to do. Calls throw when Windows refuses.</summary>
public interface IPowerActions
{
    void Lock();
    void Sleep();
    void Restart();
    void Shutdown();
    void TaskManager();
    void ShowDesktop();
}

public sealed class WindowsPowerActions : IPowerActions
{
    public void Lock()
    {
        if (!LockWorkStation()) throw new Win32Exception();
    }

    public void Sleep()
    {
        EnableShutdownPrivilege();
        if (!SetSuspendState(false, false, false)) throw new Win32Exception();
    }

    public void Restart() => Shutdown(true);
    public void Shutdown() => Shutdown(false);

    static void Shutdown(bool restart)
    {
        EnableShutdownPrivilege();
        const uint planned = 0x80000000, otherApplication = 0x00040000;
        // Not forced: programs with unsaved work may still ask the person at the computer.
        if (!InitiateSystemShutdownEx(null, restart ? "正在按远程设备的要求重新启动" : "正在按远程设备的要求关机", 5, false, restart, planned | otherApplication))
            throw new Win32Exception();
    }

    public void TaskManager()
    {
        using var p = Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
    }

    public void ShowDesktop()
    {
        Exception? error = null;
        // The shell object needs a single threaded apartment.
        var t = new Thread(() =>
        {
            object? shell = null;
            try
            {
                var type = Type.GetTypeFromProgID("Shell.Application", true)!;
                shell = Activator.CreateInstance(type)!;
                type.InvokeMember("ToggleDesktop", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
            }
            catch (Exception e) { error = e; }
            finally { if (shell != null) Marshal.FinalReleaseComObject(shell); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        if (!t.Join(3000)) throw new TimeoutException("ToggleDesktop did not finish in time");
        if (error != null) throw new InvalidOperationException("ToggleDesktop failed", error);
    }

    static void EnableShutdownPrivilege()
    {
        const uint adjust = 0x20, query = 8, enabled = 2;
        if (!OpenProcessToken(GetCurrentProcess(), adjust | query, out var token)) throw new Win32Exception();
        try
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out long luid)) throw new Win32Exception();
            var p = new TokenPrivileges { Count = 1, Luid = luid, Attributes = enabled };
            if (!AdjustTokenPrivileges(token, false, ref p, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0) throw new Win32Exception();
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct TokenPrivileges { public uint Count; public long Luid; public uint Attributes; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool LockWorkStation();
    [DllImport("powrprof.dll", SetLastError = true)]
    static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool wakeupDisabled);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "InitiateSystemShutdownExW")]
    static extern bool InitiateSystemShutdownEx(string? machine, string message, uint seconds, bool force, bool restart, uint reason);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "LookupPrivilegeValueW")]
    static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, uint length, IntPtr previous, IntPtr needed);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}
