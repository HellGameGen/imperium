using System.Net.Sockets;
using Imperium.Core;

namespace Imperium.Linux;

/// <summary>
/// AT-SPI2 client over raw D-Bus: discovers the a11y bus via the session bus
/// (<c>org.a11y.Bus</c> / <c>GetAddress</c>), then reads application trees
/// from the registry (<c>org.a11y.atspi.Registry</c> / <c>GetApplications</c>)
/// and per-element interfaces (<c>org.a11y.atspi.Accessible</c>, Component,
/// Action, EditableText).
///
/// Everything here needs a real desktop session; the headless VM proves the
/// build, the pure mapping (<see cref="AtSpiMapper"/>) and the gate path.
/// Failures are reported as <see cref="AtSpiException"/> with a stable code
/// so the CLI can emit the same JSON shape on every platform.
/// </summary>
internal sealed class AtSpiClient : IDisposable
{
    private readonly DbusConnection _a11y;
    private readonly TimeSpan _timeout;

    private AtSpiClient(DbusConnection a11y, TimeSpan timeout)
    {
        _a11y = a11y;
        _timeout = timeout;
    }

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
        catch (Exception ex) when (ex is DbusConnection.DbusErrorException or IOException or SocketException or TimeoutException or InvalidOperationException)
        {
            throw new AtSpiException("atspi_unavailable",
                $"Cannot connect to the AT-SPI2 bus: {ex.Message} " +
                "This command needs a real desktop session (Wayland/X11 with AT-SPI enabled).", ex);
        }
    }

    public void Dispose() => _a11y.Dispose();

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

    /// <summary>(bus_name, object_path) registry references, read per spec:
    /// <c>GetApplications</c> returns <c>a(so)</c> on
    /// <c>org.a11y.atspi.Registry</c>; each item is a struct (bus-name
    /// string, object-path string).</summary>
    public IReadOnlyList<(string BusName, string ObjectPath)> GetApplications()
    {
        var result = _a11y.Call(
            "org.a11y.atspi.Registry", "/org/a11y/atspi/registry",
            "org.a11y.atspi.Registry", "GetApplications",
            args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: _timeout);
        var apps = new List<(string, string)>();
        if (result.Count == 0) return apps;
        var arr = result[0].AsArray();
        if (arr == null) return apps;
        foreach (var item in arr)
        {
            var fields = item.AsStruct();
            if (fields == null || fields.Count < 2) continue;
            string bus = fields[0].AsString() ?? string.Empty;
            string path = fields[1].AsString() ?? string.Empty;
            if (bus.Length > 0 && path.Length > 0) apps.Add((bus, path));
        }
        return apps;
    }

    /// <summary>Registry root reference per spec: <c>GetRoot</c> on
    /// <c>org.a11y.atspi.Registry</c> returns <c>(so)</c> (bus name,
    /// object path of the desktop root). Falls back to an empty-path
    /// sentinel when the registry does not implement it.</summary>
    public (string BusName, string ObjectPath)? GetRoot()
    {
        try
        {
            var result = _a11y.Call(
                "org.a11y.atspi.Registry", "/org/a11y/atspi/registry",
                "org.a11y.atspi.Registry", "GetRoot",
                args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: _timeout);
            if (result.Count >= 2)
            {
                string bus = result[0].AsString() ?? string.Empty;
                string path = result[1].AsString() ?? string.Empty;
                if (bus.Length > 0 && path.Length > 0) return (bus, path);
            }
        }
        catch (DbusConnection.DbusErrorException) { /* registry without GetRoot */ }
        return null;
    }

    /// <summary>
    /// Snapshot of one application tree: breadth-first from the application
    /// root, bounded by maxNodes/maxDepth. Per the AT-SPI2 spec (memory):
    /// <c>org.a11y.atspi.Accessible</c> exposes PROPERTIES (read via
    /// <c>org.freedesktop.DBus.Properties.Get</c>) — <c>Name</c> (s),
    /// <c>Role</c> (u), <c>RoleName</c> (s), <c>State</c> (au u32 enum set),
    /// <c>Children</c> (a(so)) — there are NO <c>GetName/GetRole/GetStateSet</c>
    /// methods (those never existed on the wire; GetRoleName/GetInterfaces
    /// are also properties, and the property is <c>Interfaces</c>).
    /// <c>Component.GetExtents(i)</c>, <c>Action.GetNActions/GetActionName/DoAction</c>
    /// and <c>EditableText.SetTextContents</c> ARE methods per spec.
    /// </summary>
    public List<AtSpiElementData> SnapshotTree(string busName, string objectPath, int maxNodes = 250, int maxDepth = 22)
    {
        var elements = new List<AtSpiElementData>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(string Bus, string Path, int Depth)>();
        queue.Enqueue((busName, objectPath, 0));

        while (queue.Count > 0 && elements.Count < maxNodes)
        {
            var (bus, path, depth) = queue.Dequeue();
            string key = $"{bus}\0{path}";
            if (!visited.Add(key)) continue;

            var el = ReadElement(bus, path, depth);
            if (el == null) continue;
            elements.Add(el);

            if (depth < maxDepth && elements.Count < maxNodes)
            {
                foreach (var child in GetChildren(bus, path))
                    queue.Enqueue((child.BusName, child.ObjectPath, depth + 1));
            }
        }
        return elements;
    }

    private AtSpiElementData? ReadElement(string bus, string path, int depth)
    {
        try
        {
            // Spec: Accessible Name/Role/RoleName/State/Interfaces are
            // PROPERTIES (org.freedesktop.DBus.Properties.Get), not methods.
            string name = GetPropertyString(bus, path, "org.a11y.atspi.Accessible", "Name") ?? string.Empty;
            uint role = GetPropertyUInt32(bus, path, "org.a11y.atspi.Accessible", "Role");
            string roleName = GetPropertyString(bus, path, "org.a11y.atspi.Accessible", "RoleName") ?? string.Empty;
            var stateEnums = GetPropertyUInt32Array(bus, path, "org.a11y.atspi.Accessible", "State");
            var states = stateEnums.Select(AtSpiStateNames.NameOf).ToList();
            var interfaces = GetPropertyStringArray(bus, path, "org.a11y.atspi.Accessible", "Interfaces");
            bool hasAction = interfaces.Contains("org.a11y.atspi.Action", StringComparer.OrdinalIgnoreCase);
            bool hasEditable = interfaces.Contains("org.a11y.atspi.EditableText", StringComparer.OrdinalIgnoreCase);

            RectInfo? bounds = null;
            try
            {
                // Component.GetExtents(coordType i) -> (i x, i y, i width, i height); 0 = screen.
                var ext = _a11y.Call(bus, path, "org.a11y.atspi.Component", "GetExtents",
                    args: new[] { DbusConnection.DbusValue.FromInt32(0) }, signature: "i", timeout: _timeout);
                if (ext.Count >= 4)
                    bounds = new RectInfo
                    {
                        X = ext[0].AsInt32(),
                        Y = ext[1].AsInt32(),
                        Width = ext[2].AsInt32(),
                        Height = ext[3].AsInt32()
                    };
            }
            catch (DbusConnection.DbusErrorException) { /* no Component interface: bounds stay empty */ }

            var actionNames = new List<string>();
            if (hasAction)
            {
                int count = CallInt32(bus, path, "org.a11y.atspi.Action", "GetNActions");
                for (int i = 0; i < Math.Min(count, 16); i++)
                {
                    var n = CallString(bus, path, "org.a11y.atspi.Action", "GetActionName",
                        DbusConnection.DbusValue.FromInt32(i));
                    if (!string.IsNullOrEmpty(n)) actionNames.Add(n);
                }
            }

            return new AtSpiElementData
            {
                BusName = bus,
                ObjectPath = path,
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

    private IReadOnlyList<(string BusName, string ObjectPath)> GetChildren(string bus, string path)
    {
        // Spec: Accessible.Children is a PROPERTY a(so) — read via
        // Properties.Get, not a GetChildren method (none exists).
        var arr = GetPropertyArray(bus, path, "org.a11y.atspi.Accessible", "Children");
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

    /// <summary>AT-SPI Action.DoAction(index) on an element (semantic click).</summary>
    public bool DoAction(string bus, string path, int index)
    {
        var result = _a11y.Call(bus, path, "org.a11y.atspi.Action", "DoAction",
            args: new[] { DbusConnection.DbusValue.FromInt32(index) }, signature: "i", timeout: _timeout);
        // DoAction returns boolean; an empty reply is treated as success
        // (some toolkits return nothing on success).
        return result.Count == 0 || (result[0].Value is bool b && b);
    }

    /// <summary>EditableText.SetTextContents(text) — replaces the element's text.</summary>
    public void SetTextContents(string bus, string path, string text)
    {
        _ = _a11y.Call(bus, path, "org.a11y.atspi.EditableText", "SetTextContents",
            args: new[]
            {
                DbusConnection.DbusValue.FromString(text)
            }, signature: "s", timeout: _timeout);
    }

    private string? CallString(string bus, string path, string iface, string member, params DbusConnection.DbusValue[] args)
    {
        var result = _a11y.Call(bus, path, iface, member,
            args: args.Length == 0 ? Array.Empty<DbusConnection.DbusValue>() : args,
            signature: SignatureOf(args), timeout: _timeout);
        return result.Count == 0 ? null : result[0].AsString();
    }

    private int CallInt32(string bus, string path, string iface, string member)
    {
        var result = _a11y.Call(bus, path, iface, member,
            args: Array.Empty<DbusConnection.DbusValue>(), signature: string.Empty, timeout: _timeout);
        return result.Count == 0 ? 0 : result[0].AsInt32();
    }

    /// <summary>org.freedesktop.DBus.Properties.Get(interface, property) -> variant value.</summary>
    private DbusConnection.DbusValue? GetProperty(string bus, string path, string iface, string property)
    {
        var result = _a11y.Call(bus, path, "org.freedesktop.DBus.Properties", "Get",
            args: new[]
            {
                DbusConnection.DbusValue.FromString(iface),
                DbusConnection.DbusValue.FromString(property)
            }, signature: "ss", timeout: _timeout);
        if (result.Count == 0) return null;
        // Properties.Get returns a VARIANT: ReadValue("v") has already
        // unwrapped one level (the contained value IS result[0]).
        return result[0];
    }

    private string? GetPropertyString(string bus, string path, string iface, string property) =>
        GetProperty(bus, path, iface, property)?.AsString();

    private uint GetPropertyUInt32(string bus, string path, string iface, string property) =>
        GetProperty(bus, path, iface, property)?.AsUInt32() ?? 0;

    private IReadOnlyList<string> GetPropertyStringArray(string bus, string path, string iface, string property)
    {
        var arr = GetPropertyArray(bus, path, iface, property);
        var names = new List<string>();
        if (arr == null) return names;
        foreach (var v in arr)
        {
            var s = v.AsString();
            if (!string.IsNullOrEmpty(s)) names.Add(s);
        }
        return names;
    }

    private IReadOnlyList<uint> GetPropertyUInt32Array(string bus, string path, string iface, string property)
    {
        var arr = GetPropertyArray(bus, path, iface, property);
        var values = new List<uint>();
        if (arr == null) return values;
        foreach (var v in arr) values.Add(v.AsUInt32());
        return values;
    }

    private IReadOnlyList<DbusConnection.DbusValue>? GetPropertyArray(string bus, string path, string iface, string property) =>
        GetProperty(bus, path, iface, property)?.AsArray();

    private static string SignatureOf(DbusConnection.DbusValue[] args) =>
        string.Concat(args.Select(a => a.Signature));
}
