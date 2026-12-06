using System.Diagnostics;
using Pankin.Core.Updates;
using Pankin.Platform.Linux;
using Xunit;

namespace Pankin.Linux.Tests;

public sealed class LinuxUpdateInstallerTests
{
    [Fact]
    public void DetectRuntimeKindReturnsAppImageWhenAppImageFileExists()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"pankin-test-{Guid.NewGuid():N}.AppImage");
        File.WriteAllText(tempFile, string.Empty);

        try
        {
            UpdateRuntimeKind kind = LinuxUpdateInstaller.DetectRuntimeKind(
                appImageEnv: tempFile,
                processPath: "/opt/pankin/Pankin.Desktop");

            Assert.Equal(UpdateRuntimeKind.AppImage, kind);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectRuntimeKindReturnsDebianPackageWhenProcessIsUnderOptPankin()
    {
        UpdateRuntimeKind kind = LinuxUpdateInstaller.DetectRuntimeKind(
            appImageEnv: "/nonexistent/Pankin-0.5.2-x86_64.AppImage",
            processPath: "/opt/pankin/Pankin.Desktop");

        Assert.Equal(UpdateRuntimeKind.DebianPackage, kind);
    }

    [Fact]
    public void DetectRuntimeKindReturnsDevelopmentForStandardExecutablePath()
    {
        UpdateRuntimeKind kind = LinuxUpdateInstaller.DetectRuntimeKind(
            appImageEnv: string.Empty,
            processPath: "/home/dkp/projects/Pankin/bin/Debug/net8.0/Pankin.Desktop");

        Assert.Equal(UpdateRuntimeKind.Development, kind);
    }

    [Fact]
    public void ResolveAppImageTargetPathUsesNewVersionFilenameWhenCurrentIsVersioned()
    {
        string current = "/home/user/Applications/Pankin-0.5.2-x86_64.AppImage";
        string downloaded = "Pankin-0.5.3-x86_64.AppImage";

        string target = LinuxUpdateInstaller.ResolveAppImageTargetPath(current, downloaded);

        Assert.Equal("/home/user/Applications/Pankin-0.5.3-x86_64.AppImage", target);
    }

    [Fact]
    public void ResolveAppImageTargetPathMatchesVersionedNameCaseInsensitively()
    {
        string current = "/home/user/Applications/pankin-0.5.2-x86_64.appimage";
        string downloaded = "/tmp/downloads/Pankin-0.6.0-x86_64.AppImage";

        string target = LinuxUpdateInstaller.ResolveAppImageTargetPath(current, downloaded);

        Assert.Equal("/home/user/Applications/Pankin-0.6.0-x86_64.AppImage", target);
    }

    [Fact]
    public void ResolveAppImageTargetPathKeepsCurrentPathWhenUserRenamedAppImage()
    {
        string current = "/home/user/Applications/Pankin.AppImage";
        string downloaded = "Pankin-0.5.3-x86_64.AppImage";

        string target = LinuxUpdateInstaller.ResolveAppImageTargetPath(current, downloaded);

        Assert.Equal(current, target);
    }

    [Fact]
    public void BuildAppImageUpdaterScriptQuotesSpecialCharactersAndIncludesAtomicUpdateSteps()
    {
        string downloaded = "/tmp/my 'downloads'/Pankin 0.5.3.AppImage";
        string current = "/home/user/My 'Apps'/Pankin-0.5.2-x86_64.AppImage";
        string target = "/home/user/My 'Apps'/Pankin-0.5.3-x86_64.AppImage";
        string scriptPath = "/tmp/pankin 'update'.sh";

        string script = LinuxUpdateInstaller.BuildAppImageUpdaterScript(
            parentPid: 4242,
            downloadedPath: downloaded,
            currentAppImagePath: current,
            targetAppImagePath: target,
            scriptPath: scriptPath);

        string expectedDownloadedQuoted = "'/tmp/my '\\''downloads'\\''/Pankin 0.5.3.AppImage'";
        string expectedCurrentQuoted = "'/home/user/My '\\''Apps'\\''/Pankin-0.5.2-x86_64.AppImage'";
        string expectedTargetQuoted = "'/home/user/My '\\''Apps'\\''/Pankin-0.5.3-x86_64.AppImage'";
        string expectedScriptQuoted = "'/tmp/pankin '\\''update'\\''.sh'";

        Assert.StartsWith("#!/bin/sh\n", script, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", script, StringComparison.Ordinal);
        Assert.Contains("kill -0 4242", script, StringComparison.Ordinal);
        Assert.Contains("-lt 30", script, StringComparison.Ordinal);
        Assert.Contains(
            $"cp -f {expectedDownloadedQuoted} {expectedTargetQuoted}.new.$$ && chmod 755 {expectedTargetQuoted}.new.$$ && mv -f {expectedTargetQuoted}.new.$$ {expectedTargetQuoted}",
            script,
            StringComparison.Ordinal);
        Assert.Contains($"[ -f {expectedCurrentQuoted} ]", script, StringComparison.Ordinal);
        Assert.Contains($"rm -f {expectedCurrentQuoted}", script, StringComparison.Ordinal);
        Assert.Contains($"rm -f {expectedDownloadedQuoted} {expectedScriptQuoted}", script, StringComparison.Ordinal);
        Assert.Contains($"nohup {expectedTargetQuoted} --autostart >/dev/null 2>&1 &", script, StringComparison.Ordinal);

        if (OperatingSystem.IsLinux() && File.Exists("/bin/sh"))
        {
            string tempScript = Path.Combine(Path.GetTempPath(), $"pankin-syntax-{Guid.NewGuid():N}.sh");
            File.WriteAllText(tempScript, script);
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    ArgumentList = { "-n", tempScript },
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                });
                Assert.NotNull(proc);
                proc!.WaitForExit();
                Assert.Equal(0, proc.ExitCode);
            }
            finally
            {
                File.Delete(tempScript);
            }
        }
    }

    [Fact]
    public void BuildAppImageUpdaterScriptSkipsDeletingCurrentWhenTargetIsSamePath()
    {
        string path = "/home/user/Applications/Pankin.AppImage";
        string script = LinuxUpdateInstaller.BuildAppImageUpdaterScript(
            parentPid: 999,
            downloadedPath: "/tmp/Pankin-0.5.3-x86_64.AppImage",
            currentAppImagePath: path,
            targetAppImagePath: path,
            scriptPath: "/tmp/pankin-update.sh");

        Assert.DoesNotContain($"if [ -f '{path}' ]", script, StringComparison.Ordinal);
        Assert.DoesNotContain($"rm -f '{path}'\n", script, StringComparison.Ordinal);
        Assert.Contains($"mv -f '{path}'.new.$$ '{path}'", script, StringComparison.Ordinal);
        Assert.Contains($"nohup '{path}' --autostart >/dev/null 2>&1 &", script, StringComparison.Ordinal);
    }
}
