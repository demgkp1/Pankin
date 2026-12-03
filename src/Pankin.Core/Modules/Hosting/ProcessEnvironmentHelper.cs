using System.Diagnostics;

namespace Pankin.Core.Modules.Hosting;

/// <summary>
/// 外部子进程环境变量清理辅助工具，防止以 AppImage 运行时将宿主 AppImage 环境泄漏给外部应用。
/// </summary>
public static class ProcessEnvironmentHelper
{
    private static readonly string[] AppImageVariables =
    [
        "APPIMAGE",
        "APPDIR",
        "ARGV0",
        "OWD"
    ];

    /// <summary>
    /// 从 <see cref="ProcessStartInfo"/> 中移除宿主 AppImage 注入的环境变量以及指向 <c>APPDIR</c> 的路径前缀，
    /// 避免外部子进程（如 Electron 应用的 electron-updater）误判自身正以 AppImage 方式运行。
    /// </summary>
    public static ProcessStartInfo StripAppImageEnvironment(ProcessStartInfo psi)
    {
        ArgumentNullException.ThrowIfNull(psi);

        // 仅在 UseShellExecute 为 false 时允许读取和修改 Environment
        psi.UseShellExecute = false;

        psi.Environment.TryGetValue("APPDIR", out var appDir);

        foreach (var key in AppImageVariables)
        {
            psi.Environment.Remove(key);
        }

        if (!string.IsNullOrWhiteSpace(appDir))
        {
            var normalizedAppDir = appDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(normalizedAppDir))
            {
                StripAppDirPrefixEntries(psi.Environment, "LD_LIBRARY_PATH", normalizedAppDir, removeEmptyEntries: true);
                StripAppDirPrefixEntries(psi.Environment, "PATH", normalizedAppDir, removeEmptyEntries: false);
            }
        }

        return psi;
    }

    private static void StripAppDirPrefixEntries(
        IDictionary<string, string?> environment,
        string variableName,
        string normalizedAppDir,
        bool removeEmptyEntries)
    {
        if (!environment.TryGetValue(variableName, out var value) || string.IsNullOrEmpty(value))
        {
            return;
        }

        var entries = value.Split(Path.PathSeparator);
        var kept = new List<string>(entries.Length);
        bool removedAny = false;

        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry))
            {
                if (!removeEmptyEntries)
                {
                    kept.Add(entry);
                }
                continue;
            }

            var trimmed = entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            bool isUnderAppDir = string.Equals(trimmed, normalizedAppDir, StringComparison.Ordinal) ||
                                 trimmed.StartsWith(normalizedAppDir + Path.DirectorySeparatorChar, StringComparison.Ordinal);

            if (isUnderAppDir)
            {
                removedAny = true;
                continue;
            }

            kept.Add(entry);
        }

        if (!removedAny)
        {
            return;
        }

        if (kept.Count == 0)
        {
            environment.Remove(variableName);
        }
        else
        {
            environment[variableName] = string.Join(Path.PathSeparator, kept);
        }
    }
}
