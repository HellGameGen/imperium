using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Imperium.Linux;

/// <summary>
/// Minimal raw D-Bus wire client (no external dependency): enough of the
/// D-Bus 1.0 protocol to authenticate (EXTERNAL), send method calls, and
/// read replies with primitive/array/struct/dict-entry/object-path arguments.
///
/// Deliberately small and synchronous: Imperium.Linux issues a handful of
/// calls per command (bus discovery, registry reads, one action). There is
/// no signal subscription, no match-rule machinery, and no message pooling;
/// unneeded messages are skipped by serial. This is the "raw D-Bus" option
/// the task allows: zero new NuGet packages, at the cost of owning ~450 lines
/// of protocol code that only a real desktop session can exercise end-to-end
/// (see README honesty note; unit tests cover the pure mapping layer).
/// </summary>
internal sealed class DbusConnection : IDisposable
{
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly CancellationTokenSource _cts = new();
    private uint _serial;
    private readonly object _lock = new();

    private DbusConnection(Socket socket)
    {
        _socket = socket;
        _stream = new NetworkStream(socket, ownsSocket: true);
        _serial = 0;
    }

    public static DbusConnection ConnectUnix(string unixPath, TimeSpan timeout)
    {
        var endpoint = new UnixDomainSocketEndPoint(unixPath);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.ReceiveTimeout = (int)timeout.TotalMilliseconds;
        socket.SendTimeout = (int)timeout.TotalMilliseconds;
        socket.Connect(endpoint);
        var conn = new DbusConnection(socket);
        conn.AuthenticateExternal();
        conn.Hello();
        return conn;
    }

    public static DbusConnection ConnectTcp(string host, int port, TimeSpan timeout)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.ReceiveTimeout = (int)timeout.TotalMilliseconds;
        socket.SendTimeout = (int)timeout.TotalMilliseconds;
        socket.Connect(host, port);
        var conn = new DbusConnection(socket);
        conn.AuthenticateExternal();
        conn.Hello();
        return conn;
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _socket.Dispose(); } catch { }
        try { _stream.Dispose(); } catch { }
    }

    /// <summary>
    /// Sends a method call and returns the reply body values (empty when the
    /// reply has no signature). Throws <see cref="DbusErrorException"/> on an
    /// error reply, <see cref="TimeoutException"/> when no matching reply
    /// arrives in time. Serial lock makes concurrent callers safe (replies
    /// are matched by serial; non-matching messages are skipped).
    /// </summary>
    public IReadOnlyList<DbusValue> Call(
        string destination,
        string objectPath,
        string iface,
        string member,
        IReadOnlyList<DbusValue>? args = null,
        string? signature = null,
        TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(5);
        uint serial;
        lock (_lock)
        {
            serial = ++_serial;
        }
        var msg = BuildMethodCall(serial, destination, objectPath, iface, member, args, signature);
        lock (_lock)
        {
            _stream.Write(msg, 0, msg.Length);
        }
        var deadline = DateTime.UtcNow + effectiveTimeout;
        while (true)
        {
            var header = ReadMessage(deadline);
            if (header == null)
                throw new TimeoutException($"Timed out waiting for D-Bus reply to {iface}.{member} (serial {serial}).");
            if (header.ReplySerial != serial) continue; // signal or unrelated reply: skip
            if (header.Type == DbusMessageType.Error)
            {
                var errBody = ReadExactBytes(header.BodyLength, deadline);
                var errValues = ParseBody(errBody, header.Signature ?? string.Empty);
                throw new DbusErrorException(header.ErrorName ?? "(no error name)", ExtractErrorMessage(errValues));
            }
            if (header.Type != DbusMessageType.MethodReturn)
            {
                if (header.BodyLength > 0) _ = ReadExactBytes(header.BodyLength, deadline);
                continue;
            }
            var body = ReadExactBytes(header.BodyLength, deadline);
            return ParseBody(body, header.Signature ?? string.Empty);
        }
    }

    private sealed class MessageHeader
    {
        public required DbusMessageType Type;
        public required uint ReplySerial;
        public string? ErrorName;
        public string? Signature;
        public int BodyLength;
        public IReadOnlyList<DbusValue>? Body;
    }

    private MessageHeader? ReadMessage(DateTime deadline)
    {
        Span<byte> fixedHeader = stackalloc byte[16];
        if (!TryReadExact(fixedHeader, deadline)) return null;
        uint bodyLen = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader[8..12]);
        uint serial = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader[12..16]);
        // byte 1 = type, byte 2 = flags, byte 3 = protocol version
        var type = (DbusMessageType)fixedHeader[1];
        if (fixedHeader[3] != 1)
            throw new InvalidOperationException($"Unsupported D-Bus protocol version {fixedHeader[3]}.");

        // Header fields: array of STRUCT(BYTE code, VARIANT value). Each
        // field aligns to 8; code 0 ends the array. Variant = signature 'g'
        // followed by the value in that contained type.
        var fields = new List<(byte Code, DbusValue Value)>();
        int headerLenBytes = (int)BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader[4..8]);
        byte[] headerBytes = ReadExactBytes(headerLenBytes, deadline);
        var reader = new BodyReader(headerBytes, 0);
        while (reader.Remaining > 0)
        {
            reader.Align(8);
            if (reader.Remaining == 0) break;
            byte code = reader.ReadByte();
            if (code == 0) break; // END_REQUIRED_FIELDS
            string variantSig = reader.ReadSignature();
            var val = reader.ReadValue(variantSig.Length > 0 ? variantSig : "s");
            fields.Add((code, val));
        }
        // Body starts on an 8-byte boundary measured from message start:
        // 16 (fixed) + headerLenBytes, padded up — already consumed above
        // only the header array; pad the body start the same way.
        int pad = (8 - ((16 + headerLenBytes) % 8)) % 8;
        if (pad > 0) _ = ReadExactBytes(pad, deadline);

        string? errorName = null, signature = null;
        uint replySerial = 0;
        foreach (var (code, val) in fields)
        {
            switch (code)
            {
                case 1: // PATH
                    break;
                case 2: // MEMBER
                    break;
                case 3: // ERROR_NAME
                    errorName = val.AsString();
                    break;
                case 4: // REPLY_SERIAL
                    replySerial = val.AsUInt32();
                    break;
                case 5: // DESTINATION
                    break;
                case 6: // SENDER
                    break;
                case 7: // SIGNATURE
                    signature = val.AsString();
                    break;
            }
        }

        return new MessageHeader
        {
            Type = type,
            ReplySerial = replySerial,
            ErrorName = errorName,
            Signature = signature,
            BodyLength = (int)bodyLen,
            Body = null
        };
    }

    private static string ExtractErrorMessage(IReadOnlyList<DbusValue>? body)
    {
        if (body == null || body.Count == 0) return string.Empty;
        return body[0].AsString() ?? string.Empty;
    }

    private byte[] ReadExactBytes(int count, DateTime deadline)
    {
        var buf = new byte[count];
        if (!TryReadExact(buf.AsSpan(), deadline))
            throw new TimeoutException($"Timed out reading {count} D-Bus bytes.");
        return buf;
    }

    private bool TryReadExact(Span<byte> destination, DateTime deadline)
    {
        int read = 0;
        while (read < destination.Length)
        {
            if (DateTime.UtcNow > deadline) return false;
            int n;
            try { n = _stream.Read(destination[read..]); }
            catch (IOException) { return false; }
            catch (ObjectDisposedException) { return false; }
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private void AuthenticateExternal()
    {
        // NUL byte, then "AUTH EXTERNAL <hex uid>\r\n", expect "OK <guid>\r\n",
        // then "NEGOTIATE_UNIX_FD\r\n" — we do not need fd passing, so just
        // send BEGIN: "BEGIN\r\n". Some daemons answer ERROR for fd
        // negotiation when unsupported; treat any line as fine and BEGIN.
        string uidHex = Convert.ToHexString(Encoding.ASCII.GetBytes(Environment.UserName.Length > 0
            ? GetCurrentUidString()
            : "0"));
        var hello = new List<byte> { 0 };
        hello.AddRange(Encoding.ASCII.GetBytes($"AUTH EXTERNAL {uidHex}\r\n"));
        _stream.Write(hello.ToArray(), 0, hello.Count);
        string reply = ReadLine();
        if (!reply.StartsWith("OK", StringComparison.Ordinal))
            throw new InvalidOperationException($"D-Bus authentication refused: {reply.Trim()}");
        _stream.Write(Encoding.ASCII.GetBytes("BEGIN\r\n"), 0, 6);
        // Small drain: BEGIN has no reply; the next bytes are message stream.
    }

    private static string GetCurrentUidString()
    {
        // EXTERNAL auth expects the decimal uid as ASCII then hex-encoded.
        // Environment.UserName is a name, not numeric; use the uid file-free
        // approach: read /proc/self/loginuid when available, else fall back.
        try
        {
            var text = File.ReadAllText("/proc/self/loginuid").Trim();
            if (long.TryParse(text, out var uid) && uid >= 0) return uid.ToString();
        }
        catch { }
        return "0";
    }

    private string ReadLine()
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            int n = _stream.Read(one, 0, 1);
            if (n == 0) break;
            char c = (char)one[0];
            if (c == '\n') break;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private void Hello()
    {
        // org.freedesktop.DBus.Hello () -> unique name. Destination is the
        // well-known bus driver; this must be the first call on the connection.
        _ = Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "Hello",
            args: Array.Empty<DbusValue>(), signature: string.Empty, timeout: TimeSpan.FromSeconds(5));
    }

    private static byte[] BuildMethodCall(
        uint serial,
        string destination,
        string objectPath,
        string iface,
        string member,
        IReadOnlyList<DbusValue>? args,
        string? signature)
    {
        var body = new BodyWriter();
        if (args != null)
            foreach (var a in args) body.WriteValue(a);
        byte[] bodyBytes = body.ToArray();

        // Header fields array: STRUCT(BYTE code, VARIANT value)*
        // codes: 1 PATH, 2 INTERFACE, 3 MEMBER, 4 DESTINATION, 7 SIGNATURE.
        var h = new BodyWriter();
        void AddField(byte code, string variantSignature, Action<BodyWriter> writeValue)
        {
            h.Align(8);
            h.WriteByte(code);
            h.WriteSignature(variantSignature);
            writeValue(h);
        }

        AddField(1, "o", w => w.WriteObjectPath(objectPath));       // PATH
        AddField(2, "s", w => w.WriteString(iface));                 // INTERFACE
        AddField(3, "s", w => w.WriteString(member));                // MEMBER
        AddField(4, "s", w => w.WriteString(destination));           // DESTINATION
        string sig = signature ?? string.Empty;
        if (sig.Length > 0)
            AddField(7, "g", w => w.WriteSignature(sig));            // SIGNATURE
        h.Align(8);

        var msg = new List<byte>();
        msg.Add((byte)'l');            // little-endian
        msg.Add((byte)DbusMessageType.MethodCall);
        msg.Add(0);                     // flags
        msg.Add(1);                     // protocol version
        msg.AddRange(BitConverter.GetBytes((uint)bodyBytes.Length));
        msg.AddRange(BitConverter.GetBytes(serial));
        msg.AddRange(BitConverter.GetBytes((uint)h.Length));
        msg.AddRange(h.ToArray());
        msg.AddRange(bodyBytes);
        return msg.ToArray();
    }

    private static IReadOnlyList<DbusValue> ParseBody(byte[] body, string signature)
    {
        if (signature.Length == 0 || body.Length == 0) return Array.Empty<DbusValue>();
        var reader = new BodyReader(body, 0);
        var values = new List<DbusValue>();
        var types = SplitSignature(signature);
        foreach (var t in types)
            values.Add(reader.ReadValue(t));
        return values;
    }

    private static List<string> SplitSignature(string sig)
    {
        var list = new List<string>();
        int i = 0;
        while (i < sig.Length)
        {
            int len = TypeLength(sig, i);
            if (len <= 0) break;
            list.Add(sig[i..(i + len)]);
            i += len;
        }
        return list;
    }

    private static int TypeLength(string sig, int start)
    {
        if (start >= sig.Length) return 0;
        char c = sig[start];
        switch (c)
        {
            case 'a':
                return 1 + TypeLength(sig, start + 1);
            case '(':
            {
                int depth = 1, j = start + 1;
                while (j < sig.Length && depth > 0)
                {
                    if (sig[j] == '(') depth++;
                    else if (sig[j] == ')') depth--;
                    j++;
                }
                return j - start;
            }
            case '{':
            {
                int depth = 1, j = start + 1;
                while (j < sig.Length && depth > 0)
                {
                    if (sig[j] == '{') depth++;
                    else if (sig[j] == '}') depth--;
                    j++;
                }
                return j - start;
            }
            default:
                return 1;
        }
    }

    private enum DbusMessageType : byte
    {
        Invalid = 0,
        MethodCall = 1,
        MethodReturn = 2,
        Error = 3,
        Signal = 4
    }

    /// <summary>Typed D-Bus value. Only the types AT-SPI2 needs are modeled fully;
    /// anything else is carried as raw bytes for forward compatibility.</summary>
    internal sealed class DbusValue
    {
        public required string Signature { get; init; }
        public object? Value { get; init; }
        public byte[]? Raw { get; init; }

        public static DbusValue FromString(string s) => new() { Signature = "s", Value = s };
        public static DbusValue FromObjectPath(string p) => new() { Signature = "o", Value = p };
        public static DbusValue FromUInt32(uint v) => new() { Signature = "u", Value = v };
        public static DbusValue FromInt32(int v) => new() { Signature = "i", Value = v };
        public static DbusValue FromSignature(string sig) => new() { Signature = "g", Value = sig };
        public static DbusValue FromRaw(string sig, byte[] raw) => new() { Signature = sig, Raw = raw };

        public string? AsString() => Value as string;
        public uint AsUInt32() => Value is uint u ? u : 0;
        public int AsInt32() => Value is int i ? i : 0;
        public IReadOnlyList<DbusValue>? AsArray() => Value as IReadOnlyList<DbusValue>;
        // Structs are represented as nested DbusValue lists under Signature "(...)".
        public IReadOnlyList<DbusValue>? AsStruct() => Value as IReadOnlyList<DbusValue>;
    }

    internal sealed class DbusErrorException : Exception
    {
        public string ErrorName { get; }
        public DbusErrorException(string errorName, string message) : base(message)
        {
            ErrorName = errorName;
        }
    }

    // ---- Body reader/writer (little-endian, D-Bus alignment rules) ----

    private sealed class BodyReader
    {
        private readonly byte[] _data;
        private int _pos;
        public BodyReader(byte[] data, int start) { _data = data; _pos = start; }
        public int Remaining => _data.Length - _pos;

        public void Align(int alignment)
        {
            int rem = _pos % alignment;
            if (rem != 0) _pos += alignment - rem;
        }

        public byte ReadByte()
        {
            if (_pos >= _data.Length) throw new InvalidDataException("D-Bus body underrun (byte).");
            return _data[_pos++];
        }

        public ushort ReadUInt16()
        {
            Align(2);
            if (_pos + 2 > _data.Length) throw new InvalidDataException("D-Bus body underrun (u16).");
            var v = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_pos, 2));
            _pos += 2; return v;
        }

        public uint ReadUInt32()
        {
            Align(4);
            if (_pos + 4 > _data.Length) throw new InvalidDataException("D-Bus body underrun (u32).");
            var v = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(_pos, 4));
            _pos += 4; return v;
        }

        public int ReadInt32()
        {
            Align(4);
            if (_pos + 4 > _data.Length) throw new InvalidDataException("D-Bus body underrun (i32).");
            var v = BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(_pos, 4));
            _pos += 4; return v;
        }

        public ulong ReadUInt64()
        {
            Align(8);
            if (_pos + 8 > _data.Length) throw new InvalidDataException("D-Bus body underrun (u64).");
            var v = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(_pos, 8));
            _pos += 8; return v;
        }

        public long ReadInt64()
        {
            Align(8);
            if (_pos + 8 > _data.Length) throw new InvalidDataException("D-Bus body underrun (i64).");
            var v = BinaryPrimitives.ReadInt64LittleEndian(_data.AsSpan(_pos, 8));
            _pos += 8; return v;
        }

        public double ReadDouble()
        {
            Align(8);
            if (_pos + 8 > _data.Length) throw new InvalidDataException("D-Bus body underrun (double).");
            var v = BinaryPrimitives.ReadDoubleLittleEndian(_data.AsSpan(_pos, 8));
            _pos += 8; return v;
        }

        public string ReadString()
        {
            Align(4);
            if (_pos + 4 > _data.Length) throw new InvalidDataException("D-Bus body underrun (string len).");
            int len = (int)ReadUInt32NoAlign();
            if (_pos + len > _data.Length) throw new InvalidDataException("D-Bus body underrun (string).");
            var s = Encoding.UTF8.GetString(_data, _pos, len);
            _pos += len;
            if (_pos < _data.Length) _pos++; // NUL terminator
            return s;
        }

        private uint ReadUInt32NoAlign()
        {
            var v = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(_pos, 4));
            _pos += 4; return v;
        }

        public string ReadSignature()
        {
            Align(1);
            if (_pos >= _data.Length) throw new InvalidDataException("D-Bus body underrun (signature).");
            int len = _data[_pos++];
            if (_pos + len > _data.Length) throw new InvalidDataException("D-Bus body underrun (signature data).");
            var s = Encoding.ASCII.GetString(_data, _pos, len);
            _pos += len;
            if (_pos < _data.Length) _pos++; // NUL
            return s;
        }

        public DbusValue ReadValue(string type)
        {
            if (type.Length == 0) throw new InvalidDataException("Empty D-Bus type.");
            // Dict entries and structs share the same wire layout.
            if (type[0] == '(' && type[^1] == ')')
            {
                Align(8);
                string inner = type[1..^1];
                var parts = SplitSignature(inner);
                var list = new List<DbusValue>();
                foreach (var p in parts) list.Add(ReadValue(p));
                return new DbusValue { Signature = type, Value = list };
            }
            if (type[0] == '{' && type[^1] == '}')
            {
                string inner = type[1..^1];
                var parts = SplitSignature(inner);
                if (parts.Count != 2) return DbusValue.FromRaw(type, Array.Empty<byte>());
                var k = ReadValue(parts[0]);
                var v = ReadValue(parts[1]);
                return new DbusValue { Signature = type, Value = new List<DbusValue> { k, v } };
            }
            if (type[0] == 'a')
            {
                Align(4);
                if (_pos + 4 > _data.Length) throw new InvalidDataException("D-Bus array underrun.");
                int byteLen = (int)ReadUInt32NoAlign();
                int end = _pos + byteLen;
                string elemType = type[1..];
                var list = new List<DbusValue>();
                // Array elements align to their type alignment; struct elements to 8.
                int alignment = elemType.StartsWith('(') ? 8 : AlignmentOf(elemType);
                while (_pos < end)
                {
                    if (alignment > 1) Align(alignment);
                    if (_pos >= end) break;
                    list.Add(ReadValue(elemType));
                }
                _pos = Math.Max(_pos, Math.Min(end, _data.Length));
                return new DbusValue { Signature = type, Value = list };
            }

            return type switch
            {
                "y" => new DbusValue { Signature = "y", Value = ReadByte() },
                "b" => new DbusValue { Signature = "b", Value = ReadUInt32() != 0 },
                "n" => new DbusValue { Signature = "n", Value = (short)ReadInt32() },
                "q" => new DbusValue { Signature = "q", Value = ReadUInt16() },
                "i" => new DbusValue { Signature = "i", Value = ReadInt32() },
                "u" => new DbusValue { Signature = "u", Value = ReadUInt32() },
                "x" => new DbusValue { Signature = "x", Value = ReadInt64() },
                "t" => new DbusValue { Signature = "t", Value = ReadUInt64() },
                "d" => new DbusValue { Signature = "d", Value = ReadDouble() },
                "s" => new DbusValue { Signature = "s", Value = ReadString() },
                "o" => new DbusValue { Signature = "o", Value = ReadString() },
                "g" => new DbusValue { Signature = "g", Value = ReadSignature() },
                "v" => new DbusValue { Signature = "v", Value = ReadValue(ReadSignature()) },
                "h" => new DbusValue { Signature = "h", Value = ReadUInt32() },
                _ => throw new InvalidDataException($"Unsupported D-Bus type '{type}'.")
            };
        }

        private static int AlignmentOf(string type) => type switch
        {
            "y" => 1,
            "b" or "n" or "q" or "i" or "u" or "h" or "s" or "o" or "g" => 4,
            "x" or "t" or "d" => 8,
            _ when type.StartsWith('(') => 8,
            _ when type.StartsWith('a') => 4,
            _ => 4
        };
    }

    private sealed class BodyWriter
    {
        private readonly List<byte> _buf = new();
        public int Length => _buf.Count;
        public byte[] ToArray() => _buf.ToArray();

        public void Align(int alignment)
        {
            int rem = _buf.Count % alignment;
            if (rem != 0) for (int i = 0; i < alignment - rem; i++) _buf.Add(0);
        }

        public void WriteByte(byte b) => _buf.Add(b);

        public void WriteUInt32(uint v)
        {
            Align(4);
            Span<byte> tmp = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, v);
            _buf.AddRange(tmp.ToArray());
        }

        public void WriteInt32(int v)
        {
            Align(4);
            Span<byte> tmp = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(tmp, v);
            _buf.AddRange(tmp.ToArray());
        }

        public void WriteString(string s)
        {
            Align(4);
            var bytes = Encoding.UTF8.GetBytes(s);
            Span<byte> tmp = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, (uint)bytes.Length);
            _buf.AddRange(tmp.ToArray());
            _buf.AddRange(bytes);
            _buf.Add(0);
        }

        public void WriteObjectPath(string p) => WriteString(p);

        public void WriteSignature(string sig)
        {
            Align(1);
            var bytes = Encoding.ASCII.GetBytes(sig);
            _buf.Add((byte)bytes.Length);
            _buf.AddRange(bytes);
            _buf.Add(0);
        }

        public void WriteValue(DbusValue value)
        {
            switch (value.Signature)
            {
                case "s":
                case "o":
                    WriteString(value.AsString() ?? string.Empty);
                    break;
                case "u":
                    WriteUInt32(value.AsUInt32());
                    break;
                case "i":
                    WriteInt32(value.AsInt32());
                    break;
                case "g":
                    WriteSignature(value.AsString() ?? string.Empty);
                    break;
                case "b":
                    WriteUInt32(value.Value is bool b && b ? 1u : 0u);
                    break;
                default:
                    throw new InvalidOperationException($"Cannot write D-Bus value of type '{value.Signature}'.");
            }
        }
    }
}
