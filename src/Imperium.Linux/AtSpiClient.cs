using System.Net.Sockets;
using Imperium.Core;

namespace Imperium.Linux;

/// <summary>
/// AT-SPI2 client over raw D-Bus: discovers the a11y bus via the session bus
/// (<c>org.a11y.Bus</c> / <c>GetAddress</c>), then reads application trees by
/// walking <c>org.a11y.atspi.Accessible.GetChildren</c> from the desktop root
/// (<see cref="DesktopRootObjectPath"/>; applications are its children — the
/// Registry interface only registers/deregisters events, its
/// <c>GetApplications</c>/<c>GetRoot</c> do not exist on the wire) and
/// per-element interfaces (<c>org.a11y.atspi.Accessible</c>, Component,
/// Action, EditableText).
///
/// Everything here needs a real desktop session; the headless VM proves the
/// build, the pure mapping (<see cref="AtSpiMapper"/>) and the gate path.
/// Failures are reported as <see cref="AtSpiException"/> with a stable code
/// so the CLI can emit the same JSON shape on every platform.
/// </summary>
internal sealed class AtSpiClient : IDisposable
{
    private readonly TimeSpan _timeout;

    /// <summary>Test seam: a fake transport (see <see cref="FakeTransport"/>)
    /// stands in for the D-Bus connection, so the dispatcher's policy and
    /// gate paths run on fake data without a desktop. Null in production.</summary>
    internal interface ITransport
    {
        DbusConnection.DbusValue[] Invoke(string bus, string path, string iface, string member, DbusConnection.DbusValue[] args, string signature, TimeSpan timeout);
        void Dispose();
    }

    /// <summary>Records calls and answers from per-member handlers; used by
    /// tests to stand up a fake AT-SPI tree (applications + elements).</summary>
    internal sealed class FakeTransport : ITransport
    {
        public List<(string Bus, string Path, string Member)> Calls { get; } = new();
        public List<DbusConnection.DbusValue[]> CallArgs { get; } = new();
        public Func<string, string, string, DbusConnection.DbusValue[]>? Handler { get; set; }
        /// <summary>Argument-aware handler (checked before <see cref="Handler"/>).</summary>
        public Func<string, string, string, DbusConnection.DbusValue[], DbusConnection.DbusValue[]>? HandlerWithArgs { get; set; }

        public DbusConnection.DbusValue[] Invoke(string bus, string path, string iface, string member, DbusConnection.DbusValue[] args, string signature, TimeSpan timeout)
        {
            Calls.Add((bus, path, member));
            CallArgs.Add(args ?? Array.Empty<DbusConnection.DbusValue>());
            if (HandlerWithArgs != null)
                return HandlerWithArgs(bus, path, member, args ?? Array.Empty<DbusConnection.DbusValue>());
            return Handler?.Invoke(bus, path, member) ?? Array.Empty<DbusConnection.DbusValue>();
        }

        public void Dispose() { }
    }

    private readonly ITransport _transport;

    private AtSpiClient(ITransport transport, TimeSpan timeout)
    {
        _transport = transport;
        _timeout = timeout;
    }

    private AtSpiClient(DbusConnection a11y, TimeSpan timeout)
    {
        _transport = new DbusTransportAdapter(a11y);
        _timeout = timeout;
    }

    private sealed class DbusTransportAdapter : ITransport
    {
        private readonly DbusConnection _conn;
        public DbusTransportAdapter(DbusConnection conn) => _conn = conn;
        public DbusConnection.DbusValue[] Invoke(string bus, string path, string iface, string member, DbusConnection.DbusValue[] args, string signature, TimeSpan timeout) =>
            _conn.Call(bus, path, iface, member, args, signature, timeout).ToArray();
        public void Dispose() => _conn.Dispose();
    }

    /// <summary>Builds a client over a fake transport (tests only).</summary>
    internal static AtSpiClient FromTransport(ITransport transport) =>
        new(transport, TimeSpan.FromSeconds(5));

    /// <summary>Calls made through a fake transport (tests only; empty in production).</summary>
    internal IReadOnlyList<(string Bus, string Path, string Member)> RecordedCalls =>
        _transport is FakeTransport ft ? ft.Calls : Array.Empty<(string, string, string)>();

    public sealed class AtSpiException : Exception
    {
        public string Code { get; }
        public AtSpiException(string code, string message, Exception? inner = null) : base(message, inner)
        {
            Code = code;
        }
    }

    /// <summary>
    /// Connects to the AT-SPI2 bus. Discovery: session bus
    /// <c>org.a11y.Bus.GetAddress</c> returns the a11y bus address
    /// ("unix:path=/run/user/1000/at-spi/bus_0,..."); we then connect there
    /// directly. When the session bus itself is missing we fail with
    /// <c>no_desktop_session</c> — an honest "no desktop here" instead of a
    /// hang. Env overrides: IMPERIUM_ATSPI_BUS_ADDRESS (full address),
    /// IMPERIUM_DBUS_SESSION_ADDRESS (session bus).
    /// </summary>
    public static AtSpiClient Connect(TimeSpan? timeout = null)
    {
        var effective = timeout ?? TimeSpan.FromSeconds(5);
        try
        {
            string? a11yAddress = Environment.GetEnvironmentVariable("IMPERIUM_ATSPI_BUS_ADDRESS");
            if (string.IsNullOrWhiteSpace(a11yAddress))
                a11yAddress = DiscoverViaSessionBus(effective);
            if (string.IsNullOrWhiteSpace(a11yAddress))
                throw new AtSpiException("no_atspi_bus",
                    "AT-SPI bus address not found (org.a11y.Bus.GetAddress returned nothing). " +
                    "Is an accessibility session running (at-spi2-registryd)?");

            var conn = ConnectAddress(a11yAddress, effective);
            return new AtSpiClient(conn, effective);
        }
        catch (AtSpiException) { throw; }
        catch (Exception ex) when (ex is DbusConnection.DbusErrorException or IOException or SocketException or TimeoutException or InvalidOperationException or InvalidDataException)
        {
            throw new AtSpiException("atspi_unavailable",
                $"Cannot connect to the AT-SPI2 bus: {ex.Message} " +
                "This command needs a real desktop session (Wayland/X11 with AT-SPI enabled).", ex);
        }
    }

    public void Dispose() => _transport.Dispose();

    private static string? DiscoverViaSessionBus(TimeSpan timeout)
    {
        string? sessionAddress = Environment.GetEnvironmentVariable("IMPERIUM_DBUS_SESSION_ADDRESS")
            ?? Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (string.IsNullOrWhiteSpace(sessionAddress))
            return null;
        using var session = ConnectAddress(sessionAddress, timeout);
        var result = session.Call(
            "org.a11y.Bus", "/org/a11y/bus", "org.a11y.Bus", "GetAddress",
            args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: timeout);
        if (result.Count == 0) return null;
        return result[0].AsString();
    }

    private static DbusConnection ConnectAddress(string address, TimeSpan timeout)
    {
        // D-Bus address: "unix:path=/run/user/1000/at-spi/bus_0,guid=..." or
        // "tcp:host=127.0.0.1,port=12345". Only the first entry is used; the
        // guid parameter is part of SASL EXTERNAL negotiation, not connect.
        string first = address.Split(';')[0].Trim();
        var parts = first.Split(':');
        if (parts.Length < 2)
            throw new AtSpiException("atspi_unavailable", $"Unparsable bus address '{address}'.");
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = segment.IndexOf('=');
            if (eq > 0) kv[segment[..eq].Trim()] = segment[(eq + 1)..].Trim();
        }
        return parts[0].Trim().ToLowerInvariant() switch
        {
            "unix" => DbusConnection.ConnectUnix(
                kv.TryGetValue("path", out var p) ? p : kv.GetValueOrDefault("abstract") ?? string.Empty, timeout),
            "tcp" => DbusConnection.ConnectTcp(
                kv.TryGetValue("host", out var h) ? h : "127.0.0.1",
                int.TryParse(kv.GetValueOrDefault("port"), out var port) ? port : 0, timeout),
            _ => throw new AtSpiException("atspi_unavailable", $"Unsupported bus transport '{parts[0]}' in '{address}'.")
        };
    }

    /// <summary>Desktop root object path on the a11y bus. Live at-spi2-core
    /// 2.52 exposes this constant object — there is no <c>GetRoot</c> method
    /// on <c>org.a11y.atspi.Registry</c> (verified by gdbus introspect).</summary>
    public const string DesktopRootObjectPath = "/org/a11y/atspi/accessible/root";

    /// <summary>Desktop root bus name: the Registry connection on the a11y
    /// bus (live: <c>Accessible.GetChildren</c> on this destination/path
    /// returns the application roots).</summary>
    public const string DesktopRootBusName = "org.a11y.atspi.Registry";

    /// <summary>(bus_name, object_path) of every application's root: the
    /// children of the desktop root. Live at-spi2-core 2.52 has NO
    /// <c>Registry.GetApplications</c>; applications are exactly the
    /// <c>Accessible.GetChildren</c> a(so) on the desktop root object.</summary>
    public IReadOnlyList<(string BusName, string ObjectPath)> GetApplications() =>
        GetChildren(DesktopRootBusName, DesktopRootObjectPath);

    /// <summary>
    /// Snapshot of one application tree: breadth-first from the application
    /// root, bounded by maxNodes/maxDepth. Live at-spi2-core 2.52
    /// introspection (<c>org.a11y.atspi.Accessible</c>): PROPERTIES are
    /// <c>Name</c> (s), <c>Description</c>, <c>Parent</c>, <c>ChildCount</c>,
    /// <c>Locale</c>, <c>AccessibleId</c>, <c>HelpText</c> — read via
    /// <c>org.freedesktop.DBus.Properties.Get</c>. METHODS are
    /// <c>GetChildren</c> (a(so)), <c>GetChildAtIndex</c>, <c>GetRole</c>
    /// (out u), <c>GetRoleName</c> (out s), <c>GetState</c> (out au),
    /// <c>GetInterfaces</c> (out as), <c>GetApplication</c>, <c>GetAttributes</c>.
    /// There are NO Role/RoleName/State/Interfaces/Children properties.
    /// <c>Component.GetExtents(i)</c>, <c>Action.GetNActions/GetActionName/DoAction</c>
    /// and <c>EditableText.SetTextContents</c> are methods per spec.
    /// </summary>
    public List<AtSpiElementData> SnapshotTree(string busName, string objectPath, int maxNodes = 250, int maxDepth = 22)
    {
        var elements = new List<AtSpiElementData>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(string Bus, string Path, int Depth)>();
        queue.Enqueue((busName, objectPath, 0));
        string? rootAppName = null;

        while (queue.Count > 0 && elements.Count < maxNodes)
        {
            var (bus, path, depth) = queue.Dequeue();
            string key = $"{bus}\0{path}";
            if (!visited.Add(key)) continue;

            var el = ReadElement(bus, path, depth);
            if (el == null) continue;
            // Every element carries its APPLICATION identity (the depth-0
            // root's Name) so the policy gate judges the real owning app —
            // depth-0 is at most the first element read; stamp it onto all
            // later elements of this tree.
            if (elements.Count == 0 && depth == 0 && !string.IsNullOrWhiteSpace(el.Name))
                rootAppName = el.Name;
            if (rootAppName != null && el.ApplicationName == null)
                el = StampApplication(el, rootAppName);
            elements.Add(el);

            if (depth < maxDepth && elements.Count < maxNodes)
            {
                IReadOnlyList<(string BusName, string ObjectPath)> children;
                try
                {
                    children = GetChildren(bus, path);
                }
                catch (DbusConnection.DbusErrorException)
                {
                    // The element vanished (or its connection dropped) between
                    // reading it and asking for its children: keep the node
                    // itself and continue the walk, like UIA skips vanished
                    // elements, instead of failing the whole snapshot.
                    continue;
                }
                foreach (var child in children)
                    queue.Enqueue((child.BusName, child.ObjectPath, depth + 1));
            }
        }
        return elements;
    }

    private static AtSpiElementData StampApplication(AtSpiElementData el, string appName) =>
        new()
        {
            BusName = el.BusName,
            ObjectPath = el.ObjectPath,
            ApplicationName = appName,
            Name = el.Name,
            RoleName = el.RoleName,
            Role = el.Role,
            States = el.States,
            Bounds = el.Bounds,
            ActionNames = el.ActionNames,
            HasActionInterface = el.HasActionInterface,
            HasEditableTextInterface = el.HasEditableTextInterface,
            Depth = el.Depth
        };

    private AtSpiElementData? ReadElement(string bus, string path, int depth)
    {
        try
        {
            // Live introspection: Name is a PROPERTY (Properties.Get);
            // GetRole (out u), GetRoleName (out s), GetState (out au) and
            // GetInterfaces (out as) are METHODS — no such properties exist.
            string name = GetPropertyString(bus, path, "org.a11y.atspi.Accessible", "Name") ?? string.Empty;
            uint role = CallUInt32(bus, path, "org.a11y.atspi.Accessible", "GetRole");
            string roleName = CallString(bus, path, "org.a11y.atspi.Accessible", "GetRoleName") ?? string.Empty;
            var stateEnums = CallUInt32Array(bus, path, "org.a11y.atspi.Accessible", "GetState");
            var states = stateEnums.Select(AtSpiStateNames.NameOf).ToList();
            var interfaces = CallStringArray(bus, path, "org.a11y.atspi.Accessible", "GetInterfaces");
            bool hasAction = interfaces.Contains("org.a11y.atspi.Action", StringComparer.OrdinalIgnoreCase);
            bool hasEditable = interfaces.Contains("org.a11y.atspi.EditableText", StringComparer.OrdinalIgnoreCase);

            RectInfo? bounds = null;
            try
            {
                // Component.GetExtents(coordType i) -> (i x, i y, i width, i height); 0 = screen.
                var ext = _transport.Invoke(bus, path, "org.a11y.atspi.Component", "GetExtents",
                    args: new[] { DbusConnection.DbusValue.FromUInt32(0) }, signature: "u", timeout: _timeout);
                // GetExtents returns ONE struct (iiii), not four values.
                var rect = ext.Length >= 1 ? ext[0].AsStruct() : null;
                if (rect != null && rect.Count >= 4)
                    bounds = new RectInfo
                    {
                        X = rect[0].AsInt32(),
                        Y = rect[1].AsInt32(),
                        Width = rect[2].AsInt32(),
                        Height = rect[3].AsInt32()
                    };
            }
            catch (DbusConnection.DbusErrorException) { /* no Component interface: bounds stay empty */ }

            var actionNames = new List<string>();
            if (hasAction)
            {
                int count = CallInt32(bus, path, "org.a11y.atspi.Action", "GetNActions");
                for (int i = 0; i < Math.Min(count, 16); i++)
                {
                    // Keep positional placeholders for unnamed actions: the
                    // list index IS the wire action index used by DoAction.
                    // Skipping an empty name here would shift every later
                    // action's index and invoke the wrong action.
                    var n = CallString(bus, path, "org.a11y.atspi.Action", "GetActionName",
                        DbusConnection.DbusValue.FromInt32(i));
                    actionNames.Add(n ?? string.Empty);
                }
            }

            return new AtSpiElementData
            {
                BusName = bus,
                ObjectPath = path,
                ApplicationName = depth == 0 ? name.Trim() : null,
                Name = name.Trim(),
                RoleName = roleName,
                Role = role,
                States = states,
                Bounds = bounds,
                ActionNames = actionNames,
                HasActionInterface = hasAction,
                HasEditableTextInterface = hasEditable,
                Depth = depth
            };
        }
        catch (DbusConnection.DbusErrorException)
        {
            return null; // element vanished mid-walk; skip it like UIA does
        }
    }

    /// <summary>Accessible.GetChildren -> a(so) child references. Live
    /// introspection: GetChildren is a METHOD; there is no Children property.</summary>
    private IReadOnlyList<(string BusName, string ObjectPath)> GetChildren(string bus, string path)
    {
        // Method call (no args) returning a(so); a DbusErrorException
        // propagates to the caller (ReadElement catch / dispatcher).
        var arr = CallReferenceArray(bus, path, "org.a11y.atspi.Accessible", "GetChildren");
        var list = new List<(string, string)>();
        if (arr == null) return list;
        foreach (var item in arr)
        {
            var fields = item.AsStruct();
            if (fields == null || fields.Count < 2) continue;
            string b = fields[0].AsString() ?? bus;
            string p = fields[1].AsString() ?? string.Empty;
            if (p.Length > 0) list.Add((b, p));
        }
        return list;
    }

    /// <summary>AT-SPI Action.DoAction(index) on an element (semantic click).
    /// The spec reply is `b` (true = the action was performed). Only an
    /// explicit true counts as success; false, an empty reply (missing
    /// out-arg), or a non-boolean body all fail closed to false so the
    /// dispatcher reports action_unavailable instead of claiming a click
    /// that may never have happened.</summary>
    public bool DoAction(string bus, string path, int index)
    {
        var result = _transport.Invoke(bus, path, "org.a11y.atspi.Action", "DoAction",
            args: new[] { DbusConnection.DbusValue.FromInt32(index) }, signature: "i", timeout: _timeout);
        return result.Length > 0 && result[0].AsBool() == true;
    }

    /// <summary>EditableText.SetTextContents(text) — replaces the element's text.
    /// AT-SPI declares `b SetTextContents(s text)`. true = text written,
    /// false = toolkit refused the edit, and an EMPTY reply (missing out-arg)
    /// proves nothing — it is NOT success and returns null (fail-closed), so
    /// the dispatcher reports action_failed instead of claiming a write that
    /// may never have happened. Nothing is echoed from the typed text.</summary>
    public bool? SetTextContents(string bus, string path, string text)
    {
        var result = _transport.Invoke(bus, path, "org.a11y.atspi.EditableText", "SetTextContents",
            args: new[]
            {
                DbusConnection.DbusValue.FromString(text)
            }, signature: "s", timeout: _timeout);
        if (result.Length == 0) return null;
        return result[0].AsBool();
    }

    private string? CallString(string bus, string path, string iface, string member, params DbusConnection.DbusValue[] args)
    {
        var result = _transport.Invoke(bus, path, iface, member,
            args: args.Length == 0 ? Array.Empty<DbusConnection.DbusValue>() : args,
            signature: SignatureOf(args), timeout: _timeout);
        return result.Length == 0 ? null : result[0].AsString();
    }

    private int CallInt32(string bus, string path, string iface, string member)
    {
        var result = _transport.Invoke(bus, path, iface, member,
            args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: _timeout);
        return result.Length == 0 ? 0 : result[0].AsInt32();
    }

    private uint CallUInt32(string bus, string path, string iface, string member)
    {
        var result = _transport.Invoke(bus, path, iface, member,
            args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: _timeout);
        return result.Length == 0 ? 0 : result[0].AsUInt32();
    }

    private IReadOnlyList<string> CallStringArray(string bus, string path, string iface, string member)
    {
        var result = _transport.Invoke(bus, path, iface, member,
            args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: _timeout);
        var names = new List<string>();
        if (result.Length == 0) return names;
        var arr = result[0].AsArray();
        if (arr == null) return names;
        foreach (var v in arr)
        {
            var s = v.AsString();
            if (!string.IsNullOrEmpty(s)) names.Add(s);
        }
        return names;
    }

    private IReadOnlyList<uint> CallUInt32Array(string bus, string path, string iface, string member)
    {
        var result = _transport.Invoke(bus, path, iface, member,
            args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: _timeout);
        var values = new List<uint>();
        if (result.Length == 0) return values;
        var arr = result[0].AsArray();
        if (arr == null) return values;
        foreach (var v in arr) values.Add(v.AsUInt32());
        return values;
    }

    /// <summary>a(so) reference array (Accessible.GetChildren): each item is
    /// a struct (bus-name string, object-path string).</summary>
    private IReadOnlyList<DbusConnection.DbusValue>? CallReferenceArray(string bus, string path, string iface, string member)
    {
        var result = _transport.Invoke(bus, path, iface, member,
            args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: _timeout);
        return result.Length == 0 ? null : result[0].AsArray();
    }

    /// <summary>org.freedesktop.DBus.Properties.Get(interface, property) -> variant value.</summary>
    private DbusConnection.DbusValue? GetProperty(string bus, string path, string iface, string property)
    {
        var result = _transport.Invoke(bus, path, "org.freedesktop.DBus.Properties", "Get",
            args: new[]
            {
                DbusConnection.DbusValue.FromString(iface),
                DbusConnection.DbusValue.FromString(property)
            }, signature: "ss", timeout: _timeout);
        if (result.Length == 0) return null;
        // Properties.Get returns a VARIANT: ReadValue("v") has already
        // unwrapped one level (the contained value IS result[0]).
        return result[0];
    }

    private string? GetPropertyString(string bus, string path, string iface, string property) =>
        GetProperty(bus, path, iface, property)?.AsString();

    private static string SignatureOf(DbusConnection.DbusValue[] args) =>
        string.Concat(args.Select(a => a.Signature));
}
