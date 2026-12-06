using System.Collections.Generic;
using Pankin.Core.Abstractions;
using Tmds.DBus.Protocol;

namespace Pankin.Platform.Linux;

/// <summary>
/// Linux 原生系统托盘服务，基于 org.kde.StatusNotifierItem 与 com.canonical.dbusmenu 协议实现。
/// 严格确保 Status 属性仅输出 "Active" 或 "Passive"，避免 Avalonia 11.x 将提示文本写入 Status 导致 Wayland 托盘丢弃图标。
/// </summary>
public sealed class LinuxSystemTrayService : ISystemTrayService
{
    private const string StatusNotifierItemPath = "/StatusNotifierItem";
    private const string MenuBarPath = "/MenuBar";
    private const string StatusNotifierItemInterface = "org.kde.StatusNotifierItem";
    private const string StatusNotifierWatcherService = "org.kde.StatusNotifierWatcher";
    private const string StatusNotifierWatcherPath = "/StatusNotifierWatcher";
    private const string StatusNotifierWatcherInterface = "org.kde.StatusNotifierWatcher";
    private const string DbusMenuInterface = "com.canonical.dbusmenu";
    private const string DbusPropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string DbusIntrospectableInterface = "org.freedesktop.DBus.Introspectable";
    private const string DbusDaemonService = "org.freedesktop.DBus";
    private const string DbusDaemonPath = "/org/freedesktop/DBus";

    private readonly object _stateLock = new();

    private Connection? _connection;
    private IDisposable? _watcherMatchSubscription;
    private string _busName = string.Empty;

    private string _id = "pankin";
    private string _title = string.Empty;
    private string _tooltip = string.Empty;
    private bool _isVisible = true;
    private SystemTrayIconPixmap? _iconPixmap;
    private List<SystemTrayMenuItem> _menuItems = [];
    private uint _revision = 1;
    private bool _disposed;

    public LinuxSystemTrayService()
    {
    }

    public event EventHandler? Activated;
    public event EventHandler<int>? MenuItemClicked;

    public async Task StartAsync(
        string id,
        string title,
        string tooltip,
        SystemTrayIconPixmap? iconPixmap,
        IReadOnlyList<SystemTrayMenuItem> menuItems,
        bool isVisible = true,
        CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _id = string.IsNullOrWhiteSpace(id) ? "pankin" : id;
            _title = title ?? string.Empty;
            _tooltip = tooltip ?? string.Empty;
            _iconPixmap = iconPixmap;
            _menuItems = menuItems is not null ? [.. menuItems] : [];
            _isVisible = isVisible;
            _revision = 1;
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        string? sessionAddress = Address.Session;
        if (string.IsNullOrWhiteSpace(sessionAddress))
        {
            Console.Error.WriteLine("[LinuxSystemTrayService] Session D-Bus address is unavailable; tray icon disabled.");
            return;
        }

        Connection? connection = null;
        IDisposable? watcherSubscription = null;
        try
        {
            connection = new Connection(sessionAddress);
            await connection.ConnectAsync().ConfigureAwait(false);

            connection.AddMethodHandler(new StatusNotifierItemHandler(this));
            connection.AddMethodHandler(new DbusMenuHandler(this));

            string busName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
            await RequestBusNameAsync(connection, busName).ConfigureAwait(false);

            var matchRule = new MatchRule
            {
                Type = MessageType.Signal,
                Sender = DbusDaemonService,
                Path = DbusDaemonPath,
                Interface = DbusDaemonService,
                Member = "NameOwnerChanged",
                Arg0 = StatusNotifierWatcherService
            };

            watcherSubscription = await connection.AddMatchAsync(
                matchRule,
                static (Message msg, object? _) =>
                {
                    var reader = msg.GetBodyReader();
                    return (
                        Name: reader.ReadString(),
                        OldOwner: reader.ReadString(),
                        NewOwner: reader.ReadString());
                },
                (ex, change, _, _) =>
                {
                    if (ex is null &&
                        string.Equals(change.Name, StatusNotifierWatcherService, StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(change.NewOwner))
                    {
                        _ = RegisterWatcherSafeAsync();
                    }
                },
                ObserverFlags.None,
                emitOnCapturedContext: false).ConfigureAwait(false);

            bool shouldDisposeNewConnection;
            lock (_stateLock)
            {
                shouldDisposeNewConnection = _disposed;
                if (!_disposed)
                {
                    _connection = connection;
                    _watcherMatchSubscription = watcherSubscription;
                    _busName = busName;
                }
            }

            if (shouldDisposeNewConnection)
            {
                watcherSubscription.Dispose();
                connection.Dispose();
                return;
            }

            await RegisterWatcherSafeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxSystemTrayService] Failed to start D-Bus tray service: {ex.Message}");
            watcherSubscription?.Dispose();
            connection?.Dispose();
        }
    }

    public void SetVisible(bool isVisible)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _isVisible = isVisible;
        }

        SendStatusSignal(ResolveStatusValue(isVisible));
    }

    public void SetToolTip(string title, string tooltip)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _title = title ?? string.Empty;
            _tooltip = tooltip ?? string.Empty;
        }

        SendEmptySignal(StatusNotifierItemPath, StatusNotifierItemInterface, "NewTitle");
        SendEmptySignal(StatusNotifierItemPath, StatusNotifierItemInterface, "NewToolTip");
    }

    public void UpdateMenu(IReadOnlyList<SystemTrayMenuItem> menuItems)
    {
        uint newRevision;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _menuItems = menuItems is not null ? [.. menuItems] : [];
            _revision++;
            newRevision = _revision;
        }

        SendLayoutUpdatedSignal(newRevision, 0);
    }

    public void Dispose()
    {
        Connection? connection;
        IDisposable? watcherSubscription;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            connection = _connection;
            watcherSubscription = _watcherMatchSubscription;
            _connection = null;
            _watcherMatchSubscription = null;
        }

        try
        {
            watcherSubscription?.Dispose();
        }
        catch
        {
            // Ignore errors during teardown.
        }

        if (connection is not null)
        {
            try
            {
                connection.RemoveMethodHandlers([StatusNotifierItemPath, MenuBarPath]);
            }
            catch
            {
                // Ignore errors during teardown.
            }

            try
            {
                connection.Dispose();
            }
            catch
            {
                // Ignore errors during teardown.
            }
        }
    }

    /// <summary>
    /// 将可见性布尔值映射为 StatusNotifierItem 规范要求的 Status 字符串。
    /// </summary>
    public static string ResolveStatusValue(bool isVisible) => isVisible ? "Active" : "Passive";

    /// <summary>
    /// 生成 /StatusNotifierItem 的标准 D-Bus Introspection XML（不含 xmlns:xsi）。
    /// </summary>
    public static string BuildStatusNotifierIntrospectionXml() =>
        """
        <!DOCTYPE node PUBLIC "-//freedesktop//DTD D-BUS Object Introspection 1.0//EN"
         "http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd">
        <node>
          <interface name="org.freedesktop.DBus.Properties">
            <method name="Get">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="property_name" type="s" direction="in"/>
              <arg name="value" type="v" direction="out"/>
            </method>
            <method name="GetAll">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="properties" type="a{sv}" direction="out"/>
            </method>
            <method name="Set">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="property_name" type="s" direction="in"/>
              <arg name="value" type="v" direction="in"/>
            </method>
            <signal name="PropertiesChanged">
              <arg name="interface_name" type="s"/>
              <arg name="changed_properties" type="a{sv}"/>
              <arg name="invalidated_properties" type="as"/>
            </signal>
          </interface>
          <interface name="org.freedesktop.DBus.Introspectable">
            <method name="Introspect">
              <arg name="xml_data" type="s" direction="out"/>
            </method>
          </interface>
          <interface name="org.kde.StatusNotifierItem">
            <property name="Category" type="s" access="read"/>
            <property name="Id" type="s" access="read"/>
            <property name="Title" type="s" access="read"/>
            <property name="Status" type="s" access="read"/>
            <property name="WindowId" type="i" access="read"/>
            <property name="IconName" type="s" access="read"/>
            <property name="IconThemePath" type="s" access="read"/>
            <property name="IconPixmap" type="a(iiay)" access="read"/>
            <property name="OverlayIconName" type="s" access="read"/>
            <property name="OverlayIconPixmap" type="a(iiay)" access="read"/>
            <property name="AttentionIconName" type="s" access="read"/>
            <property name="AttentionIconPixmap" type="a(iiay)" access="read"/>
            <property name="AttentionMovieName" type="s" access="read"/>
            <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
            <property name="ItemIsMenu" type="b" access="read"/>
            <property name="Menu" type="o" access="read"/>
            <method name="ContextMenu">
              <arg name="x" type="i" direction="in"/>
              <arg name="y" type="i" direction="in"/>
            </method>
            <method name="Activate">
              <arg name="x" type="i" direction="in"/>
              <arg name="y" type="i" direction="in"/>
            </method>
            <method name="SecondaryActivate">
              <arg name="x" type="i" direction="in"/>
              <arg name="y" type="i" direction="in"/>
            </method>
            <method name="Scroll">
              <arg name="delta" type="i" direction="in"/>
              <arg name="orientation" type="s" direction="in"/>
            </method>
            <signal name="NewTitle"/>
            <signal name="NewIcon"/>
            <signal name="NewAttentionIcon"/>
            <signal name="NewOverlayIcon"/>
            <signal name="NewToolTip"/>
            <signal name="NewStatus">
              <arg name="status" type="s"/>
            </signal>
          </interface>
        </node>
        """;

    /// <summary>
    /// 生成 /MenuBar 的标准 D-Bus Introspection XML（不含 xmlns:xsi）。
    /// </summary>
    public static string BuildDbusMenuIntrospectionXml() =>
        """
        <!DOCTYPE node PUBLIC "-//freedesktop//DTD D-BUS Object Introspection 1.0//EN"
         "http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd">
        <node>
          <interface name="org.freedesktop.DBus.Properties">
            <method name="Get">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="property_name" type="s" direction="in"/>
              <arg name="value" type="v" direction="out"/>
            </method>
            <method name="GetAll">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="properties" type="a{sv}" direction="out"/>
            </method>
            <method name="Set">
              <arg name="interface_name" type="s" direction="in"/>
              <arg name="property_name" type="s" direction="in"/>
              <arg name="value" type="v" direction="in"/>
            </method>
            <signal name="PropertiesChanged">
              <arg name="interface_name" type="s"/>
              <arg name="changed_properties" type="a{sv}"/>
              <arg name="invalidated_properties" type="as"/>
            </signal>
          </interface>
          <interface name="org.freedesktop.DBus.Introspectable">
            <method name="Introspect">
              <arg name="xml_data" type="s" direction="out"/>
            </method>
          </interface>
          <interface name="com.canonical.dbusmenu">
            <property name="Version" type="u" access="read"/>
            <property name="TextDirection" type="s" access="read"/>
            <property name="Status" type="s" access="read"/>
            <property name="IconThemePath" type="as" access="read"/>
            <method name="GetLayout">
              <arg name="parentId" type="i" direction="in"/>
              <arg name="recursionDepth" type="i" direction="in"/>
              <arg name="propertyNames" type="as" direction="in"/>
              <arg name="revision" type="u" direction="out"/>
              <arg name="layout" type="(ia{sv}av)" direction="out"/>
            </method>
            <method name="GetGroupProperties">
              <arg name="ids" type="ai" direction="in"/>
              <arg name="propertyNames" type="as" direction="in"/>
              <arg name="properties" type="a(ia{sv})" direction="out"/>
            </method>
            <method name="GetProperty">
              <arg name="id" type="i" direction="in"/>
              <arg name="name" type="s" direction="in"/>
              <arg name="value" type="v" direction="out"/>
            </method>
            <method name="Event">
              <arg name="id" type="i" direction="in"/>
              <arg name="eventId" type="s" direction="in"/>
              <arg name="data" type="v" direction="in"/>
              <arg name="timestamp" type="u" direction="in"/>
            </method>
            <method name="EventGroup">
              <arg name="events" type="a(isvu)" direction="in"/>
              <arg name="idErrors" type="ai" direction="out"/>
            </method>
            <method name="AboutToShow">
              <arg name="id" type="i" direction="in"/>
              <arg name="needUpdate" type="b" direction="out"/>
            </method>
            <method name="AboutToShowGroup">
              <arg name="ids" type="ai" direction="in"/>
              <arg name="updatesNeeded" type="ai" direction="out"/>
              <arg name="idErrors" type="ai" direction="out"/>
            </method>
            <signal name="ItemsPropertiesUpdated">
              <arg name="updatedProps" type="a(ia{sv})"/>
              <arg name="removedProps" type="a(ias)"/>
            </signal>
            <signal name="LayoutUpdated">
              <arg name="revision" type="u"/>
              <arg name="parent" type="i"/>
            </signal>
            <signal name="ItemActivationRequested">
              <arg name="id" type="i"/>
              <arg name="timestamp" type="u"/>
            </signal>
          </interface>
        </node>
        """;

    /// <summary>
    /// 将小端 BGRA 像素序列（[B, G, R, A]）转换为 StatusNotifierItem IconPixmap 所需的大端 ARGB（[A, R, G, B]）。
    /// </summary>
    public static byte[] ConvertBgraToArgbBigEndian(byte[] bgraPixels)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (bgraPixels.Length % 4 != 0)
        {
            throw new ArgumentException("Pixel buffer length must be a multiple of 4 bytes.", nameof(bgraPixels));
        }

        byte[] argbBigEndian = new byte[bgraPixels.Length];
        for (int i = 0; i < bgraPixels.Length; i += 4)
        {
            argbBigEndian[i] = bgraPixels[i + 3];
            argbBigEndian[i + 1] = bgraPixels[i + 2];
            argbBigEndian[i + 2] = bgraPixels[i + 1];
            argbBigEndian[i + 3] = bgraPixels[i];
        }

        return argbBigEndian;
    }

    private static async Task RequestBusNameAsync(Connection connection, string busName)
    {
        MessageBuffer message = BuildRequestBusNameMessage(connection, busName);
        uint result = await connection.CallMethodAsync(
            message,
            static (Message msg, object? _) => msg.GetBodyReader().ReadUInt32(),
            null).ConfigureAwait(false);

        if (result is not (1u or 4u))
        {
            Console.Error.WriteLine($"[LinuxSystemTrayService] RequestName('{busName}') returned unexpected code {result}.");
        }
    }

    private static MessageBuffer BuildRequestBusNameMessage(Connection connection, string busName)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: DbusDaemonService,
            path: DbusDaemonPath,
            @interface: DbusDaemonService,
            member: "RequestName",
            signature: "su",
            flags: MessageFlags.None);
        writer.WriteString(busName);
        writer.WriteUInt32(0u);
        return writer.CreateMessage();
    }

    private async Task RegisterWatcherSafeAsync()
    {
        Connection? connection;
        string busName;
        lock (_stateLock)
        {
            if (_disposed || _connection is null || string.IsNullOrEmpty(_busName))
            {
                return;
            }

            connection = _connection;
            busName = _busName;
        }

        try
        {
            MessageBuffer message = BuildRegisterWatcherMessage(connection, busName);
            await connection.CallMethodAsync(message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxSystemTrayService] RegisterStatusNotifierItem failed (will retry on watcher restart): {ex.Message}");
        }
    }

    private static MessageBuffer BuildRegisterWatcherMessage(Connection connection, string busName)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: StatusNotifierWatcherService,
            path: StatusNotifierWatcherPath,
            @interface: StatusNotifierWatcherInterface,
            member: "RegisterStatusNotifierItem",
            signature: "s",
            flags: MessageFlags.None);
        writer.WriteString(busName);
        return writer.CreateMessage();
    }

    private void SendStatusSignal(string status)
    {
        Connection? connection = GetActiveConnection();
        if (connection is null)
        {
            return;
        }

        try
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: StatusNotifierItemPath,
                @interface: StatusNotifierItemInterface,
                member: "NewStatus",
                signature: "s");
            writer.WriteString(status);
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxSystemTrayService] Failed to emit NewStatus signal: {ex.Message}");
        }
    }

    private void SendEmptySignal(string path, string iface, string member)
    {
        Connection? connection = GetActiveConnection();
        if (connection is null)
        {
            return;
        }

        try
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: path,
                @interface: iface,
                member: member,
                signature: null);
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxSystemTrayService] Failed to emit {member} signal: {ex.Message}");
        }
    }

    private void SendLayoutUpdatedSignal(uint revision, int parentId)
    {
        Connection? connection = GetActiveConnection();
        if (connection is null)
        {
            return;
        }

        try
        {
            using var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(
                destination: null,
                path: MenuBarPath,
                @interface: DbusMenuInterface,
                member: "LayoutUpdated",
                signature: "ui");
            writer.WriteUInt32(revision);
            writer.WriteInt32(parentId);
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxSystemTrayService] Failed to emit LayoutUpdated signal: {ex.Message}");
        }
    }

    private Connection? GetActiveConnection()
    {
        lock (_stateLock)
        {
            return _disposed ? null : _connection;
        }
    }

    private void OnActivated()
    {
        try
        {
            Activated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxSystemTrayService] Activated handler threw: {ex.Message}");
        }
    }

    private void OnMenuItemClicked(int itemId)
    {
        try
        {
            MenuItemClicked?.Invoke(this, itemId);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LinuxSystemTrayService] MenuItemClicked handler threw: {ex.Message}");
        }
    }

    private Dictionary<string, VariantValue> GetSniPropertiesSnapshot()
    {
        string id;
        string title;
        string tooltip;
        bool isVisible;
        SystemTrayIconPixmap? pixmap;

        lock (_stateLock)
        {
            id = _id;
            title = _title;
            tooltip = _tooltip;
            isVisible = _isVisible;
            pixmap = _iconPixmap;
        }

        var emptyPixmap = new Tmds.DBus.Protocol.Array<Struct<int, int, Tmds.DBus.Protocol.Array<byte>>>();
        var iconPixmapArray = new Tmds.DBus.Protocol.Array<Struct<int, int, Tmds.DBus.Protocol.Array<byte>>>();
        if (pixmap is not null &&
            pixmap.Width > 0 &&
            pixmap.Height > 0 &&
            pixmap.Argb32Data is not null &&
            pixmap.Argb32Data.Length == pixmap.Width * pixmap.Height * 4)
        {
            iconPixmapArray.Add(Struct.Create(
                pixmap.Width,
                pixmap.Height,
                new Tmds.DBus.Protocol.Array<byte>(pixmap.Argb32Data)));
        }

        var toolTipStruct = Struct.Create(string.Empty, emptyPixmap, title, tooltip);

        return new Dictionary<string, VariantValue>(StringComparer.Ordinal)
        {
            ["Category"] = VariantValue.String("ApplicationStatus"),
            ["Id"] = VariantValue.String(id),
            ["Title"] = VariantValue.String(title),
            ["Status"] = VariantValue.String(ResolveStatusValue(isVisible)),
            ["WindowId"] = VariantValue.Int32(0),
            ["IconName"] = VariantValue.String(string.Empty),
            ["IconThemePath"] = VariantValue.String(string.Empty),
            ["IconPixmap"] = iconPixmapArray.AsVariantValue(),
            ["OverlayIconName"] = VariantValue.String(string.Empty),
            ["OverlayIconPixmap"] = emptyPixmap.AsVariantValue(),
            ["AttentionIconName"] = VariantValue.String(string.Empty),
            ["AttentionIconPixmap"] = emptyPixmap.AsVariantValue(),
            ["AttentionMovieName"] = VariantValue.String(string.Empty),
            ["ToolTip"] = toolTipStruct.AsVariantValue(),
            ["ItemIsMenu"] = VariantValue.Bool(false),
            ["Menu"] = VariantValue.ObjectPath(new ObjectPath(MenuBarPath))
        };
    }

    private static Dictionary<string, VariantValue> GetMenuPropertiesSnapshot() =>
        new(StringComparer.Ordinal)
        {
            ["Version"] = VariantValue.UInt32(3u),
            ["TextDirection"] = VariantValue.String("ltr"),
            ["Status"] = VariantValue.String("normal"),
            ["IconThemePath"] = VariantValue.Array(System.Array.Empty<string>())
        };

    private (uint Revision, List<SystemTrayMenuItem> Items) GetMenuSnapshot()
    {
        lock (_stateLock)
        {
            return (_revision, [.. _menuItems]);
        }
    }

    private static void ReplyIntrospect(MethodContext context, string xml)
    {
        if (context.NoReplyExpected)
        {
            return;
        }

        using var writer = context.CreateReplyWriter("s");
        writer.WriteString(xml);
        context.Reply(writer.CreateMessage());
    }

    private static void ReplyEmpty(MethodContext context)
    {
        if (context.NoReplyExpected)
        {
            return;
        }

        using var writer = context.CreateReplyWriter(null);
        context.Reply(writer.CreateMessage());
    }

    private static void HandlePropertiesRequest(
        MethodContext context,
        string targetInterface,
        Func<Dictionary<string, VariantValue>> getProperties)
    {
        var reader = context.Request.GetBodyReader();
        string member = context.Request.MemberAsString ?? string.Empty;

        if (string.Equals(member, "Get", StringComparison.Ordinal))
        {
            string iface = reader.ReadString();
            string prop = reader.ReadString();
            if ((string.IsNullOrEmpty(iface) || string.Equals(iface, targetInterface, StringComparison.Ordinal)) &&
                getProperties().TryGetValue(prop, out VariantValue value))
            {
                if (!context.NoReplyExpected)
                {
                    using var writer = context.CreateReplyWriter("v");
                    writer.WriteVariant(value);
                    context.Reply(writer.CreateMessage());
                }

                return;
            }

            if (!context.NoReplyExpected)
            {
                context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", $"Unknown property '{iface}.{prop}'.");
            }

            return;
        }

        if (string.Equals(member, "GetAll", StringComparison.Ordinal))
        {
            string iface = reader.ReadString();
            if (string.IsNullOrEmpty(iface) || string.Equals(iface, targetInterface, StringComparison.Ordinal))
            {
                if (!context.NoReplyExpected)
                {
                    using var writer = context.CreateReplyWriter("a{sv}");
                    writer.WriteDictionary(getProperties());
                    context.Reply(writer.CreateMessage());
                }

                return;
            }

            if (string.Equals(iface, DbusPropertiesInterface, StringComparison.Ordinal) ||
                string.Equals(iface, DbusIntrospectableInterface, StringComparison.Ordinal))
            {
                if (!context.NoReplyExpected)
                {
                    using var writer = context.CreateReplyWriter("a{sv}");
                    writer.WriteDictionary(new Dictionary<string, VariantValue>());
                    context.Reply(writer.CreateMessage());
                }

                return;
            }

            if (!context.NoReplyExpected)
            {
                context.ReplyError("org.freedesktop.DBus.Error.UnknownInterface", $"Unknown interface '{iface}'.");
            }

            return;
        }

        if (string.Equals(member, "Set", StringComparison.Ordinal))
        {
            if (!context.NoReplyExpected)
            {
                context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", $"Properties on '{targetInterface}' are read-only.");
            }

            return;
        }

        if (!context.NoReplyExpected)
        {
            context.ReplyError("org.freedesktop.DBus.Error.UnknownMethod", $"Unknown method '{DbusPropertiesInterface}.{member}'.");
        }
    }

    private sealed class StatusNotifierItemHandler(LinuxSystemTrayService service) : IMethodHandler
    {
        public string Path => StatusNotifierItemPath;

        public bool RunMethodHandlerSynchronously(Message message) => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                string iface = context.Request.InterfaceAsString ?? string.Empty;
                string member = context.Request.MemberAsString ?? string.Empty;

                if (string.Equals(iface, DbusIntrospectableInterface, StringComparison.Ordinal) &&
                    string.Equals(member, "Introspect", StringComparison.Ordinal))
                {
                    ReplyIntrospect(context, BuildStatusNotifierIntrospectionXml());
                    return ValueTask.CompletedTask;
                }

                if (string.Equals(iface, DbusPropertiesInterface, StringComparison.Ordinal))
                {
                    HandlePropertiesRequest(context, StatusNotifierItemInterface, service.GetSniPropertiesSnapshot);
                    return ValueTask.CompletedTask;
                }

                if (string.Equals(iface, StatusNotifierItemInterface, StringComparison.Ordinal))
                {
                    var reader = context.Request.GetBodyReader();
                    switch (member)
                    {
                        case "Activate":
                        case "SecondaryActivate":
                            _ = reader.ReadInt32();
                            _ = reader.ReadInt32();
                            ReplyEmpty(context);
                            service.OnActivated();
                            return ValueTask.CompletedTask;

                        case "ContextMenu":
                            _ = reader.ReadInt32();
                            _ = reader.ReadInt32();
                            ReplyEmpty(context);
                            return ValueTask.CompletedTask;

                        case "Scroll":
                            _ = reader.ReadInt32();
                            _ = reader.ReadString();
                            ReplyEmpty(context);
                            return ValueTask.CompletedTask;
                    }
                }

                if (!context.NoReplyExpected)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownMethod", $"Unknown method '{iface}.{member}'.");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[LinuxSystemTrayService] Error handling StatusNotifierItem method: {ex.Message}");
                if (!context.ReplySent && !context.NoReplyExpected)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.Failed", ex.Message);
                }
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class DbusMenuHandler(LinuxSystemTrayService service) : IMethodHandler
    {
        public string Path => MenuBarPath;

        public bool RunMethodHandlerSynchronously(Message message) => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            try
            {
                string iface = context.Request.InterfaceAsString ?? string.Empty;
                string member = context.Request.MemberAsString ?? string.Empty;

                if (string.Equals(iface, DbusIntrospectableInterface, StringComparison.Ordinal) &&
                    string.Equals(member, "Introspect", StringComparison.Ordinal))
                {
                    ReplyIntrospect(context, BuildDbusMenuIntrospectionXml());
                    return ValueTask.CompletedTask;
                }

                if (string.Equals(iface, DbusPropertiesInterface, StringComparison.Ordinal))
                {
                    HandlePropertiesRequest(context, DbusMenuInterface, GetMenuPropertiesSnapshot);
                    return ValueTask.CompletedTask;
                }

                if (string.Equals(iface, DbusMenuInterface, StringComparison.Ordinal))
                {
                    var reader = context.Request.GetBodyReader();
                    switch (member)
                    {
                        case "GetLayout":
                            HandleGetLayout(context, ref reader);
                            return ValueTask.CompletedTask;

                        case "GetGroupProperties":
                            HandleGetGroupProperties(context, ref reader);
                            return ValueTask.CompletedTask;

                        case "GetProperty":
                            HandleGetProperty(context, ref reader);
                            return ValueTask.CompletedTask;

                        case "Event":
                        {
                            int id = reader.ReadInt32();
                            string eventId = reader.ReadString();
                            _ = reader.ReadVariantValue();
                            _ = reader.ReadUInt32();
                            ReplyEmpty(context);
                            if (string.Equals(eventId, "clicked", StringComparison.Ordinal))
                            {
                                service.OnMenuItemClicked(id);
                            }

                            return ValueTask.CompletedTask;
                        }

                        case "EventGroup":
                            HandleEventGroup(context, ref reader);
                            return ValueTask.CompletedTask;

                        case "AboutToShow":
                            _ = reader.ReadInt32();
                            if (!context.NoReplyExpected)
                            {
                                using var writer = context.CreateReplyWriter("b");
                                writer.WriteBool(false);
                                context.Reply(writer.CreateMessage());
                            }

                            return ValueTask.CompletedTask;

                        case "AboutToShowGroup":
                            _ = reader.ReadArrayOfInt32();
                            if (!context.NoReplyExpected)
                            {
                                using var writer = context.CreateReplyWriter("aiai");
                                writer.WriteArray(System.Array.Empty<int>());
                                writer.WriteArray(System.Array.Empty<int>());
                                context.Reply(writer.CreateMessage());
                            }

                            return ValueTask.CompletedTask;
                    }
                }

                if (!context.NoReplyExpected)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownMethod", $"Unknown method '{iface}.{member}'.");
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[LinuxSystemTrayService] Error handling dbusmenu method: {ex.Message}");
                if (!context.ReplySent && !context.NoReplyExpected)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.Failed", ex.Message);
                }
            }

            return ValueTask.CompletedTask;
        }

        private void HandleGetLayout(MethodContext context, ref Reader reader)
        {
            int parentId = reader.ReadInt32();
            int recursionDepth = reader.ReadInt32();
            string[] propertyNames = reader.ReadArrayOfString();

            if (context.NoReplyExpected)
            {
                return;
            }

            (uint revision, List<SystemTrayMenuItem> items) = service.GetMenuSnapshot();
            using var writer = context.CreateReplyWriter("u(ia{sv}av)");
            writer.WriteUInt32(revision);
            writer.WriteStructureStart();

            if (parentId == 0)
            {
                writer.WriteInt32(0);
                writer.WriteDictionary(BuildRootProperties(propertyNames));

                var children = new Tmds.DBus.Protocol.Array<VariantValue>();
                if (recursionDepth != 0)
                {
                    var emptyChildren = new Tmds.DBus.Protocol.Array<VariantValue>();
                    foreach (SystemTrayMenuItem item in items)
                    {
                        var itemProps = BuildItemProperties(item, propertyNames);
                        children.Add(Struct.Create(item.Id, itemProps, emptyChildren).AsVariantValue());
                    }
                }

                writer.WriteArray(children);
            }
            else
            {
                SystemTrayMenuItem? target = items.Find(i => i.Id == parentId);
                writer.WriteInt32(parentId);
                writer.WriteDictionary(target is not null
                    ? BuildItemProperties(target, propertyNames)
                    : new Dict<string, VariantValue>());
                writer.WriteArray(System.Array.Empty<VariantValue>());
            }

            context.Reply(writer.CreateMessage());
        }

        private void HandleGetGroupProperties(MethodContext context, ref Reader reader)
        {
            int[] ids = reader.ReadArrayOfInt32();
            string[] propertyNames = reader.ReadArrayOfString();

            if (context.NoReplyExpected)
            {
                return;
            }

            (_, List<SystemTrayMenuItem> items) = service.GetMenuSnapshot();
            MessageWriter writer = context.CreateReplyWriter("a(ia{sv})");
            try
            {
                ArrayStart arrayStart = writer.WriteArrayStart(DBusType.Struct);

                if (ids.Length == 0)
                {
                    WriteGroupEntry(ref writer, 0, BuildRootProperties(propertyNames));
                    foreach (SystemTrayMenuItem item in items)
                    {
                        WriteGroupEntry(ref writer, item.Id, BuildItemProperties(item, propertyNames));
                    }
                }
                else
                {
                    foreach (int id in ids)
                    {
                        if (id == 0)
                        {
                            WriteGroupEntry(ref writer, 0, BuildRootProperties(propertyNames));
                        }
                        else
                        {
                            SystemTrayMenuItem? item = items.Find(i => i.Id == id);
                            if (item is not null)
                            {
                                WriteGroupEntry(ref writer, item.Id, BuildItemProperties(item, propertyNames));
                            }
                        }
                    }
                }

                writer.WriteArrayEnd(arrayStart);
                context.Reply(writer.CreateMessage());
            }
            finally
            {
                writer.Dispose();
            }
        }

        private void HandleGetProperty(MethodContext context, ref Reader reader)
        {
            int id = reader.ReadInt32();
            string name = reader.ReadString();

            if (context.NoReplyExpected)
            {
                return;
            }

            (_, List<SystemTrayMenuItem> items) = service.GetMenuSnapshot();
            Dict<string, VariantValue>? props = null;
            if (id == 0)
            {
                props = BuildRootProperties([]);
            }
            else
            {
                SystemTrayMenuItem? item = items.Find(i => i.Id == id);
                if (item is not null)
                {
                    props = BuildItemProperties(item, []);
                }
            }

            if (props is not null && props.TryGetValue(name, out VariantValue value))
            {
                using var writer = context.CreateReplyWriter("v");
                writer.WriteVariant(value);
                context.Reply(writer.CreateMessage());
                return;
            }

            context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", $"Property '{name}' not found for menu item {id}.");
        }

        private void HandleEventGroup(MethodContext context, ref Reader reader)
        {
            (_, List<SystemTrayMenuItem> items) = service.GetMenuSnapshot();
            var knownIds = new HashSet<int> { 0 };
            foreach (SystemTrayMenuItem item in items)
            {
                knownIds.Add(item.Id);
            }

            var clickedIds = new List<int>();
            var errorIds = new List<int>();

            ArrayEnd arrayEnd = reader.ReadArrayStart(DBusType.Struct);
            while (reader.HasNext(arrayEnd))
            {
                reader.AlignStruct();
                int id = reader.ReadInt32();
                string eventId = reader.ReadString();
                _ = reader.ReadVariantValue();
                _ = reader.ReadUInt32();

                if (!knownIds.Contains(id))
                {
                    errorIds.Add(id);
                    continue;
                }

                if (string.Equals(eventId, "clicked", StringComparison.Ordinal))
                {
                    clickedIds.Add(id);
                }
            }

            if (!context.NoReplyExpected)
            {
                using var writer = context.CreateReplyWriter("ai");
                writer.WriteArray(errorIds);
                context.Reply(writer.CreateMessage());
            }

            foreach (int id in clickedIds)
            {
                service.OnMenuItemClicked(id);
            }
        }

        private static void WriteGroupEntry(ref MessageWriter writer, int id, Dict<string, VariantValue> props)
        {
            writer.WriteStructureStart();
            writer.WriteInt32(id);
            writer.WriteDictionary(props);
        }

        private static Dict<string, VariantValue> BuildRootProperties(string[] propertyNames)
        {
            var dict = new Dict<string, VariantValue>();
            if (ShouldIncludeProperty("children-display", propertyNames))
            {
                dict.Add("children-display", VariantValue.String("submenu"));
            }

            return dict;
        }

        private static Dict<string, VariantValue> BuildItemProperties(SystemTrayMenuItem item, string[] propertyNames)
        {
            var dict = new Dict<string, VariantValue>();
            if (item.IsSeparator)
            {
                if (ShouldIncludeProperty("type", propertyNames))
                {
                    dict.Add("type", VariantValue.String("separator"));
                }

                if (ShouldIncludeProperty("visible", propertyNames))
                {
                    dict.Add("visible", VariantValue.Bool(true));
                }

                return dict;
            }

            if (ShouldIncludeProperty("label", propertyNames))
            {
                dict.Add("label", VariantValue.String(item.Label ?? string.Empty));
            }

            if (ShouldIncludeProperty("enabled", propertyNames))
            {
                dict.Add("enabled", VariantValue.Bool(item.IsEnabled));
            }

            if (ShouldIncludeProperty("visible", propertyNames))
            {
                dict.Add("visible", VariantValue.Bool(true));
            }

            if (ShouldIncludeProperty("type", propertyNames))
            {
                dict.Add("type", VariantValue.String("standard"));
            }

            return dict;
        }

        private static bool ShouldIncludeProperty(string name, string[] requestedProperties)
        {
            if (requestedProperties is null || requestedProperties.Length == 0)
            {
                return true;
            }

            foreach (string requested in requestedProperties)
            {
                if (string.Equals(requested, name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
