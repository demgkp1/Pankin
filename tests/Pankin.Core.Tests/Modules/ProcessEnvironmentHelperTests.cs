using System.Diagnostics;
using Pankin.Core.Modules.Hosting;

namespace Pankin.Core.Tests.Modules;

public class ProcessEnvironmentHelperTests
{
    [Fact]
    public void StripAppImageEnvironment_ShouldRemoveAppImageVariablesAndPreserveNormalVariables()
    {
        var psi = new ProcessStartInfo("xdg-open")
        {
            UseShellExecute = false
        };
        psi.Environment["APPIMAGE"] = "/home/user/Downloads/Pankin-0.5.1-x86_64.AppImage";
        psi.Environment["APPDIR"] = "/tmp/.mount_PankinABC123";
        psi.Environment["ARGV0"] = "/home/user/Downloads/Pankin-0.5.1-x86_64.AppImage";
        psi.Environment["OWD"] = "/home/user";
        psi.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        psi.Environment["HOME"] = "/home/user";

        var result = ProcessEnvironmentHelper.StripAppImageEnvironment(psi);

        Assert.Same(psi, result);
        Assert.False(psi.Environment.ContainsKey("APPIMAGE"));
        Assert.False(psi.Environment.ContainsKey("APPDIR"));
        Assert.False(psi.Environment.ContainsKey("ARGV0"));
        Assert.False(psi.Environment.ContainsKey("OWD"));
        Assert.Equal("/usr/local/bin:/usr/bin:/bin", psi.Environment["PATH"]);
        Assert.Equal("/home/user", psi.Environment["HOME"]);
    }

    [Fact]
    public void StripAppImageEnvironment_ShouldStripAppDirPrefixesFromPathAndLdLibraryPath()
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false
        };
        psi.Environment["APPDIR"] = "/tmp/.mount_PankinABC123/";
        psi.Environment["PATH"] = "/tmp/.mount_PankinABC123/usr/bin:/tmp/.mount_PankinABC123_other/bin:/usr/bin";
        psi.Environment["LD_LIBRARY_PATH"] = "/tmp/.mount_PankinABC123/usr/bin:/opt/custom/lib";

        ProcessEnvironmentHelper.StripAppImageEnvironment(psi);

        Assert.False(psi.Environment.ContainsKey("APPDIR"));
        Assert.Equal("/tmp/.mount_PankinABC123_other/bin:/usr/bin", psi.Environment["PATH"]);
        Assert.Equal("/opt/custom/lib", psi.Environment["LD_LIBRARY_PATH"]);
    }

    [Fact]
    public void StripAppImageEnvironment_ShouldRemoveLdLibraryPathWhenOnlyAppDirEntriesRemain()
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false
        };
        psi.Environment["APPDIR"] = "/tmp/.mount_PankinABC123";
        // AppRun 会写成 "${HERE}/usr/bin:${LD_LIBRARY_PATH:-}"，原值为空时末尾带冒号
        psi.Environment["LD_LIBRARY_PATH"] = "/tmp/.mount_PankinABC123/usr/bin:";

        ProcessEnvironmentHelper.StripAppImageEnvironment(psi);

        Assert.False(psi.Environment.ContainsKey("LD_LIBRARY_PATH"));
    }

    [Fact]
    public void StripAppImageEnvironment_ShouldForceUseShellExecuteFalseAndRejectNull()
    {
        var psi = new ProcessStartInfo("xdg-open")
        {
            UseShellExecute = true
        };

        ProcessEnvironmentHelper.StripAppImageEnvironment(psi);

        Assert.False(psi.UseShellExecute);
        Assert.Throws<ArgumentNullException>(() => ProcessEnvironmentHelper.StripAppImageEnvironment(null!));
    }

    [Fact]
    public void StripAppImageEnvironment_SpawnedChildProcessShouldNotInheritAppImageVars()
    {
        if (!OperatingSystem.IsLinux()) return;

        var psi = new ProcessStartInfo("/bin/sh")
        {
            ArgumentList = { "-c", "printf '%s|%s|%s|%s|%s' \"$APPIMAGE\" \"$APPDIR\" \"$ARGV0\" \"$OWD\" \"$PANKIN_TEST_KEEP\"" },
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["APPIMAGE"] = "/tmp/Pankin.AppImage";
        psi.Environment["APPDIR"] = "/tmp/.mount_PankinXYZ";
        psi.Environment["ARGV0"] = "./Pankin.AppImage";
        psi.Environment["OWD"] = "/tmp";
        psi.Environment["PANKIN_TEST_KEEP"] = "kept-value";

        ProcessEnvironmentHelper.StripAppImageEnvironment(psi);

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        var output = proc!.StandardOutput.ReadToEnd();
        Assert.True(proc.WaitForExit(5000));
        Assert.Equal(0, proc.ExitCode);
        Assert.Equal("||||kept-value", output);
    }
}
