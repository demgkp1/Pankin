using System.Reflection;

namespace Pankin.Core.Modules.Hosting;

/// <summary>
/// 统一读取当前程序集版本号，避免在代码中多处硬编码版本字符串。
/// </summary>
public static class AppVersionInfo
{
    public const string FallbackVersion = "0.5.3";

    public static string CurrentVersion => ResolveVersion(Assembly.GetEntryAssembly() ?? typeof(AppVersionInfo).Assembly);

    public static string ResolveVersion(Assembly? assembly)
    {
        if (assembly is null)
        {
            return FallbackVersion;
        }

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIdx = informational.IndexOf('+');
            var clean = (plusIdx >= 0 ? informational[..plusIdx] : informational).Trim().TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(clean))
            {
                return clean;
            }
        }

        var asmVersion = assembly.GetName().Version;
        if (asmVersion is not null)
        {
            return asmVersion.Revision > 0
                ? $"{asmVersion.Major}.{asmVersion.Minor}.{asmVersion.Build}.{asmVersion.Revision}"
                : $"{asmVersion.Major}.{asmVersion.Minor}.{asmVersion.Build}";
        }

        return FallbackVersion;
    }
}
