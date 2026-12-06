using System.Xml.Linq;
using Pankin.Platform.Linux;
using Xunit;

namespace Pankin.Linux.Tests;

public sealed class LinuxSystemTrayServiceTests
{
    [Theory]
    [InlineData(true, "Active")]
    [InlineData(false, "Passive")]
    public void ResolveStatusValueReturnsStandardSniStatus(bool isVisible, string expected)
    {
        string status = LinuxSystemTrayService.ResolveStatusValue(isVisible);

        Assert.Equal(expected, status);
    }

    [Fact]
    public void BuildStatusNotifierIntrospectionXmlIsValidAndExcludesXsiNamespace()
    {
        string xml = LinuxSystemTrayService.BuildStatusNotifierIntrospectionXml();

        Assert.DoesNotContain("xmlns:xsi", xml, StringComparison.OrdinalIgnoreCase);

        XDocument doc = XDocument.Parse(xml);
        Assert.NotNull(doc.Root);
        Assert.Equal("node", doc.Root!.Name.LocalName);

        string[] interfaces = doc.Root
            .Elements("interface")
            .Select(e => e.Attribute("name")?.Value ?? string.Empty)
            .ToArray();

        Assert.Contains("org.kde.StatusNotifierItem", interfaces);
        Assert.Contains("org.freedesktop.DBus.Properties", interfaces);
        Assert.Contains("org.freedesktop.DBus.Introspectable", interfaces);

        XElement sniInterface = doc.Root
            .Elements("interface")
            .Single(e => e.Attribute("name")?.Value == "org.kde.StatusNotifierItem");

        string[] properties = sniInterface
            .Elements("property")
            .Select(e => e.Attribute("name")?.Value ?? string.Empty)
            .ToArray();

        Assert.Contains("Status", properties);
        Assert.Contains("IconPixmap", properties);
        Assert.Contains("ToolTip", properties);
        Assert.Contains("Menu", properties);
    }

    [Fact]
    public void BuildDbusMenuIntrospectionXmlIsValidAndExcludesXsiNamespace()
    {
        string xml = LinuxSystemTrayService.BuildDbusMenuIntrospectionXml();

        Assert.DoesNotContain("xmlns:xsi", xml, StringComparison.OrdinalIgnoreCase);

        XDocument doc = XDocument.Parse(xml);
        Assert.NotNull(doc.Root);
        Assert.Equal("node", doc.Root!.Name.LocalName);

        string[] interfaces = doc.Root
            .Elements("interface")
            .Select(e => e.Attribute("name")?.Value ?? string.Empty)
            .ToArray();

        Assert.Contains("com.canonical.dbusmenu", interfaces);
        Assert.Contains("org.freedesktop.DBus.Properties", interfaces);
        Assert.Contains("org.freedesktop.DBus.Introspectable", interfaces);

        XElement menuInterface = doc.Root
            .Elements("interface")
            .Single(e => e.Attribute("name")?.Value == "com.canonical.dbusmenu");

        string[] methods = menuInterface
            .Elements("method")
            .Select(e => e.Attribute("name")?.Value ?? string.Empty)
            .ToArray();

        Assert.Contains("GetLayout", methods);
        Assert.Contains("GetGroupProperties", methods);
        Assert.Contains("GetProperty", methods);
        Assert.Contains("Event", methods);
        Assert.Contains("EventGroup", methods);
        Assert.Contains("AboutToShow", methods);
        Assert.Contains("AboutToShowGroup", methods);
    }

    [Fact]
    public void ConvertBgraToArgbBigEndianConvertsPixelByteOrderCorrectly()
    {
        byte[] bgra =
        [
            0x11, 0x22, 0x33, 0xFF, // Pixel 0: B=11, G=22, R=33, A=FF
            0xAA, 0xBB, 0xCC, 0x80  // Pixel 1: B=AA, G=BB, R=CC, A=80
        ];

        byte[] argb = LinuxSystemTrayService.ConvertBgraToArgbBigEndian(bgra);

        Assert.Equal(
            new byte[]
            {
                0xFF, 0x33, 0x22, 0x11,
                0x80, 0xCC, 0xBB, 0xAA
            },
            argb);
    }

    [Fact]
    public void ConvertBgraToArgbBigEndianHandlesEmptyAndInvalidBuffers()
    {
        Assert.Empty(LinuxSystemTrayService.ConvertBgraToArgbBigEndian([]));
        Assert.Throws<ArgumentNullException>(() => LinuxSystemTrayService.ConvertBgraToArgbBigEndian(null!));
        Assert.Throws<ArgumentException>(() => LinuxSystemTrayService.ConvertBgraToArgbBigEndian([1, 2, 3]));
    }
}
