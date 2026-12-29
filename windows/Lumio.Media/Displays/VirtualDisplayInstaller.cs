using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Lumio.Media;

/// <summary>Installs the bundled virtual display driver. Windows asks for administrator rights each time.</summary>
public static class VirtualDisplayInstaller
{
    public static string DriverFolder => Path.Combine(AppContext.BaseDirectory, "vdd");

    public static bool Bundled => new[] { "MttVDD.inf", "MttVDD.dll", "MttVDD.cat", "nefconw.exe", "vdd_settings.xml" }
        .All(f => File.Exists(Path.Combine(DriverFolder, f)));

    /// <summary>Throws an exception whose message can be shown to the user, or <see cref="OperationCanceledException"/>
    /// when the user refuses the administrator prompt.</summary>
    public static async Task InstallAsync(CancellationToken ct)
    {
        if (!Bundled) throw new FileNotFoundException("安装目录缺少虚拟显示器驱动文件");
        // -EncodedCommand keeps the script out of a file that another program could change before it runs elevated.
        var command = Convert.ToBase64String(Encoding.Unicode.GetBytes(Script(DriverFolder)));
        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + command,
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
            }) ?? throw new InvalidOperationException("无法启动驱动安装程序");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new OperationCanceledException("已取消管理员授权", ex, ct); }

        using (process)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(3));
            try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("驱动安装超时"); }
            if (process.ExitCode != 0)
                throw new InvalidOperationException(process.ExitCode switch
                {
                    3 => "无法创建虚拟显示设备",
                    4 => "Windows 没有接受虚拟显示驱动",
                    _ => $"驱动安装失败（代码 {process.ExitCode}）"
                });
        }

        for (var i = 0; i < 40; i++)
        {
            if (MttDriver.Installed) return;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        throw new TimeoutException("驱动已安装，但还没有响应。请重新启动电脑后再试");
    }

    internal static string Script(string folder) => """
        $ErrorActionPreference = 'Stop'
        try {
          $dir = '__DIR__'
          $nef = Join-Path $dir 'nefconw.exe'
          $class = '4D36E968-E325-11CE-BFC1-08002BE10318'
          $dest = '__DEST__'
          New-Item -ItemType Directory -Force -Path $dest | Out-Null
          $settings = Join-Path $dest 'vdd_settings.xml'
          if (-not (Test-Path $settings)) {
            $x = [xml](Get-Content -Raw -Encoding UTF8 (Join-Path $dir 'vdd_settings.xml'))
            $x.vdd_settings.monitors.count = '0'
            $x.Save($settings)
          }
          Copy-Item (Join-Path $dir 'LICENSE.txt') (Join-Path $dest 'LICENSE.txt') -Force
          & icacls $settings /grant '*S-1-5-32-545:(M)' | Out-Null
          & icacls $dest /grant '*S-1-5-32-545:(OI)(CI)(M)' | Out-Null
          $p = Start-Process $nef -Wait -PassThru -WindowStyle Hidden -ArgumentList "--remove-device-node --hardware-id Root\MttVDD --class-guid $class"
          $p = Start-Process $nef -Wait -PassThru -WindowStyle Hidden -ArgumentList "--create-device-node --class-name Display --class-guid $class --hardware-id Root\MttVDD"
          if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) { exit 3 }
          $p = Start-Process $nef -Wait -PassThru -WindowStyle Hidden -ArgumentList ('--install-driver --inf-path "' + (Join-Path $dir 'MttVDD.inf') + '"')
          if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) { exit 4 }
          exit 0
        } catch { exit 5 }
        """.Replace("__DIR__", folder.TrimEnd('\\').Replace("'", "''")).Replace("__DEST__", MttDriver.Folder);
}
