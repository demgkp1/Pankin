using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Pankin.Core.Modules.Hosting;
using Pankin.Core.Updates;

namespace Pankin.Platform.Linux;

/// <summary>
/// Linux 平台更新安装与重启执行器（支持 AppImage 原子替换重启、.deb pkexec 安装、Release 页回退与桌面通知）。
/// </summary>
public sealed class LinuxUpdateInstaller
{
    private const string DebianBinaryPrefix = "/opt/pankin/";
    private const string DebianLauncherPath = "/usr/bin/pankin";
    private const string PkexecPath = "/usr/bin/pkexec";

    private static readonly Regex VersionedAppImageNameRegex = new(
        @"^Pankin-\d+.*\.AppImage$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 检测当前进程所属的 Linux 运行形态。
    /// </summary>
    public static UpdateRuntimeKind DetectRuntimeKind(string? appImageEnv = null, string? processPath = null)
    {
        appImageEnv ??= Environment.GetEnvironmentVariable("APPIMAGE");
        processPath ??= Environment.ProcessPath;

        if (!string.IsNullOrWhiteSpace(appImageEnv) && File.Exists(appImageEnv))
        {
            return UpdateRuntimeKind.AppImage;
        }

        if (!string.IsNullOrWhiteSpace(processPath) &&
            processPath.StartsWith(DebianBinaryPrefix, StringComparison.Ordinal))
        {
            return UpdateRuntimeKind.DebianPackage;
        }

        return UpdateRuntimeKind.Development;
    }

    /// <summary>
    /// 计算 AppImage 升级后的目标文件路径：
    /// 若当前文件名采用带版本号命名（如 Pankin-0.5.2-x86_64.AppImage），则返回同目录下的新版本文件名；
    /// 否则保持当前路径进行原地原子替换。
    /// </summary>
    public static string ResolveAppImageTargetPath(string currentAppImagePath, string downloadedFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentAppImagePath);

        if (string.IsNullOrWhiteSpace(downloadedFileName))
        {
            return currentAppImagePath;
        }

        string currentFileName = Path.GetFileName(currentAppImagePath);
        string downloadedBaseName = Path.GetFileName(downloadedFileName);

        if (VersionedAppImageNameRegex.IsMatch(currentFileName) &&
            downloadedBaseName.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
        {
            string? directory = Path.GetDirectoryName(currentAppImagePath);
            return string.IsNullOrEmpty(directory)
                ? downloadedBaseName
                : Path.Combine(directory, downloadedBaseName);
        }

        return currentAppImagePath;
    }

    /// <summary>
    /// 生成 POSIX /bin/sh AppImage 原子替换与重启脚本。
    /// </summary>
    public static string BuildAppImageUpdaterScript(
        int parentPid,
        string downloadedPath,
        string currentAppImagePath,
        string targetAppImagePath,
        string scriptPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadedPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentAppImagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetAppImagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptPath);

        string quotedDownloaded = ShellQuote(downloadedPath);
        string quotedCurrent = ShellQuote(currentAppImagePath);
        string quotedTarget = ShellQuote(targetAppImagePath);
        string quotedScript = ShellQuote(scriptPath);
        string tempTargetExpr = quotedTarget + ".new.$$";

        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append("set -u\n\n");

        // 1. 等待旧进程退出（最多 30 秒），确保释放单实例锁
        sb.Append("i=0\n");
        sb.Append("while [ \"$i\" -lt 30 ]; do\n");
        sb.Append($"  if ! kill -0 {parentPid} 2>/dev/null; then\n");
        sb.Append("    break\n");
        sb.Append("  fi\n");
        sb.Append("  sleep 1\n");
        sb.Append("  i=$((i + 1))\n");
        sb.Append("done\n\n");

        // 2. 同文件系统拷贝并原子替换目标 AppImage
        sb.Append($"if cp -f {quotedDownloaded} {tempTargetExpr} && chmod 755 {tempTargetExpr} && mv -f {tempTargetExpr} {quotedTarget}; then\n");

        // 3. 若文件名变更（版本号升级），清理旧版本 AppImage
        if (!string.Equals(currentAppImagePath, targetAppImagePath, StringComparison.Ordinal))
        {
            sb.Append($"  if [ -f {quotedCurrent} ]; then\n");
            sb.Append($"    rm -f {quotedCurrent}\n");
            sb.Append("  fi\n");
        }

        // 4. 清理临时下载文件与自身脚本
        sb.Append($"  rm -f {quotedDownloaded} {quotedScript}\n");

        // 5. 拉起新版 Pankin
        sb.Append($"  nohup {quotedTarget} --autostart >/dev/null 2>&1 &\n");
        sb.Append("else\n");
        sb.Append($"  rm -f {tempTargetExpr} {quotedScript}\n");
        sb.Append("  exit 1\n");
        sb.Append("fi\n");

        return sb.ToString();
    }

    /// <summary>
    /// 执行更新安装与重启；若当前环境不支持静默安装或权限不足，则回退至浏览器打开 Release 页面。
    /// </summary>
    public bool InstallAndRestart(UpdateInstallRequest request, Action requestAppExit)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(requestAppExit);

        if (request.RuntimeKind == UpdateRuntimeKind.AppImage &&
            !string.IsNullOrWhiteSpace(request.PackagePath) &&
            File.Exists(request.PackagePath) &&
            request.PackagePath.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
        {
            string? currentAppImagePath = Environment.GetEnvironmentVariable("APPIMAGE");
            if (!string.IsNullOrWhiteSpace(currentAppImagePath) && File.Exists(currentAppImagePath))
            {
                string targetAppImagePath = ResolveAppImageTargetPath(
                    currentAppImagePath,
                    Path.GetFileName(request.PackagePath));
                string? targetDirectory = Path.GetDirectoryName(targetAppImagePath);

                if (IsDirectoryWritable(targetDirectory))
                {
                    string scriptPath = Path.Combine(
                        Path.GetTempPath(),
                        $"pankin-update-{Guid.NewGuid():N}.sh");

                    try
                    {
                        string script = BuildAppImageUpdaterScript(
                            Environment.ProcessId,
                            request.PackagePath,
                            currentAppImagePath,
                            targetAppImagePath,
                            scriptPath);

                        WriteExecutableScript(scriptPath, script);
                        StartDetachedShellScript(scriptPath);
                        requestAppExit();
                        return true;
                    }
                    catch (Exception ex)
                    {
                        TryDeleteFile(scriptPath);
                        Console.Error.WriteLine($"[LinuxUpdateInstaller] AppImage updater launch failed: {ex.Message}");
                    }
                }
            }

            OpenUrl(request.ReleasePageUrl);
            return true;
        }

        if (request.RuntimeKind == UpdateRuntimeKind.DebianPackage &&
            !string.IsNullOrWhiteSpace(request.PackagePath) &&
            File.Exists(request.PackagePath) &&
            request.PackagePath.EndsWith(".deb", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(PkexecPath))
            {
                string scriptPath = Path.Combine(
                    Path.GetTempPath(),
                    $"pankin-deb-update-{Guid.NewGuid():N}.sh");

                try
                {
                    string script = BuildDebianUpdaterScript(request.PackagePath, scriptPath);
                    WriteExecutableScript(scriptPath, script);
                    StartDetachedShellScript(scriptPath);
                    requestAppExit();
                    return true;
                }
                catch (Exception ex)
                {
                    TryDeleteFile(scriptPath);
                    Console.Error.WriteLine($"[LinuxUpdateInstaller] Debian updater launch failed: {ex.Message}");
                }
            }

            OpenUrl(request.ReleasePageUrl);
            return true;
        }

        OpenUrl(request.ReleasePageUrl);
        return true;
    }

    /// <summary>
    /// 非阻塞发送 Linux 桌面通知（通过 notify-send）。
    /// </summary>
    public static void SendDesktopNotification(string title, string body)
    {
        try
        {
            var psi = ProcessEnvironmentHelper.StripAppImageEnvironment(new ProcessStartInfo
            {
                FileName = "notify-send",
                ArgumentList = { "-a", "Pankin", "-i", "pankin", title ?? string.Empty, body ?? string.Empty },
                UseShellExecute = false,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true
            });

            using var process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxUpdateInstaller] Failed to send desktop notification: {ex.Message}");
        }
    }

    private static string BuildDebianUpdaterScript(string debPackagePath, string scriptPath)
    {
        string quotedDeb = ShellQuote(debPackagePath);
        string quotedScript = ShellQuote(scriptPath);
        string quotedPkexec = ShellQuote(PkexecPath);
        string quotedLauncher = ShellQuote(DebianLauncherPath);

        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append("set -u\n\n");
        sb.Append($"if {quotedPkexec} apt-get install -y {quotedDeb}; then\n");
        sb.Append($"  rm -f {quotedScript}\n");
        sb.Append($"  nohup {quotedLauncher} --autostart >/dev/null 2>&1 &\n");
        sb.Append("else\n");
        sb.Append($"  rm -f {quotedScript}\n");
        sb.Append("  exit 1\n");
        sb.Append("fi\n");

        return sb.ToString();
    }

    private static void WriteExecutableScript(string scriptPath, string content)
    {
        File.WriteAllText(scriptPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void StartDetachedShellScript(string scriptPath)
    {
        var psi = ProcessEnvironmentHelper.StripAppImageEnvironment(new ProcessStartInfo
        {
            FileName = "/bin/sh",
            ArgumentList = { scriptPath },
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            CreateNoWindow = true
        });

        using var process = Process.Start(psi);
        if (process is null)
        {
            throw new InvalidOperationException("Failed to start /bin/sh updater process.");
        }
    }

    private static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            var psi = ProcessEnvironmentHelper.StripAppImageEnvironment(new ProcessStartInfo
            {
                FileName = "xdg-open",
                ArgumentList = { url },
                UseShellExecute = false,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true
            });

            using var process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxUpdateInstaller] Failed to open release URL '{url}': {ex.Message}");
        }
    }

    private static bool IsDirectoryWritable(string? directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }

        string probePath = Path.Combine(directoryPath, $".pankin-write-test-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }

    private static string ShellQuote(string value)
    {
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }
}
