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
        // One complete request/reply exchange at a time. A reply is consumed
        // by whichever reader sees it first, so concurrent callers must not
        // share the read loop: if caller B's reply arrived while caller A was
        // reading, A would discard it (serial mismatch) and B would time out.
        lock (_lock)
        {
            uint serial = ++_serial;
            var msg = BuildMethodCall(serial, destination, objectPath, iface, member, args, signature);
            _stream.Write(msg, 0, msg.Length);
            var deadline = DateTime.UtcNow + effectiveTimeout;
            while (true)
            {
                var header = ReadMessage(deadline);
                if (header == null)
                    throw new TimeoutException($"Timed out waiting for D-Bus reply to {iface}.{member} (serial {serial}).");
                if (header.ReplySerial != serial)
                {
                    // Signal/unrelated: body must still be consumed or the
                    // stream desyncs (found live: NameAcquired after Hello).
                    if (header.BodyLength > 0) _ = ReadExactBytes(header.BodyLength, deadline);
                    continue;
                }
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
    }

    // ---- Pure wire codec (unit-tested with hand-built byte fixtures) ----
    // Extracted from the socket path so header encode/decode can be verified
    // on any machine with example bytes taken from the D-Bus spec. The
    // socket reader below feeds these same helpers.

    /// <summary>One parsed header field: code + decoded variant value.</summary>
    internal sealed class HeaderField
    {
        public required byte Code { get; init; }
        public required DbusValue Value { get; init; }
    }

    internal sealed class ParsedMessageHeader
    {
        public required DbusMessageType Type { get; init; }
        public required uint Serial { get; init; }
        public required uint BodyLength { get; init; }
        /// <summary>Byte length of the header-fields array (excludes the
        /// padding that aligns the body start to 8). Per D-Bus spec the
        /// header_length field counts ONLY the array, never the padding.</summary>
        public required uint HeaderLength { get; init; }
        public required IReadOnlyList<HeaderField> Fields { get; init; }
        public string? ErrorName { get; init; }
        public string? Signature { get; init; }
        public required uint ReplySerial { get; init; }
        public string? Destination { get; init; }
    }

    /// <summary>
    /// Encodes a complete D-Bus message: fixed 16-byte header
    /// ('l', type, flags, version=1, body_length u32, serial u32,
    /// header_length u32), the fields array as STRUCT(BYTE code,
    /// VARIANT value), padding to an 8-byte boundary measured from the
    /// message start, then the body bytes verbatim.
    /// </summary>
    internal static byte[] EncodeMessage(
        DbusMessageType type,
        uint serial,
        IReadOnlyList<HeaderField> fields,
        byte[] body)
    {
        var h = new BodyWriter();
        foreach (var f in fields)
        {
            h.Align(8);
            h.WriteByte(f.Code);
            h.WriteSignature(f.Value.Signature);
            h.WriteValue(f.Value);
        }
        // The header-fields array ends at the next 8-byte boundary from the
        // message start: 16 (fixed) + array. header_length EXCLUDES the
        // padding after the array (spec: "the length of the header fields
        // array, not including padding"). The array itself is aligned as a
        // whole, so pad h to (8 - (16 % 8)) == 0 offset first, then the
        // array length in the fixed header is h.Length BEFORE final pad.
        uint headerLength = (uint)h.Length;
        var msg = new List<byte>(16 + h.Length + body.Length + 16);
        msg.Add((byte)'l');
        msg.Add((byte)type);
        msg.Add(0); // flags
        msg.Add(1); // protocol version
        // Fixed header offsets (D-Bus spec): 4..7 body_length, 8..11
        // serial, 12..15 header-fields array length. Verified live
        // against dbus-daemon 2026-12-24; the rotated order times out.
        msg.AddRange(BitConverter.GetBytes((uint)body.Length));      // 4..7
        msg.AddRange(BitConverter.GetBytes(serial));                 // 8..11
        msg.AddRange(BitConverter.GetBytes(headerLength));            // 12..15
        msg.AddRange(h.ToArray());
        // Body starts on an 8-byte boundary from message start.
        int pad = (8 - (msg.Count % 8)) % 8;
        for (int i = 0; i < pad; i++) msg.Add(0);
        msg.AddRange(body);
        return msg.ToArray();
    }

    /// <summary>Encodes a D-Bus body from typed values with spec alignment
    /// (same BodyWriter the method-call body path uses). Test seam for
    /// verifying encode alignment/sign against hand-built wire fixtures.</summary>
    internal static byte[] EncodeBody(params DbusValue[] values)
    {
        var body = new BodyWriter();
        foreach (var v in values) body.WriteValue(v);
        return body.ToArray();
    }

    /// <summary>Decodes a D-Bus message body from an explicit signature
    /// (the same parser <see cref="Call"/> uses on reply bodies). Exposed so
    /// the fixture suite can test body decoding without a socket.</summary>
    internal static IReadOnlyList<DbusValue> DecodeBody(byte[] body, string signature) =>
        ParseBody(body, signature);

    /// <summary>
    /// Decodes ONE complete message from <paramref name="data"/> (which may
    /// hold more bytes than one message; returns bytes consumed). Offsets
    /// are measured from the message start per spec: fixed header is
    /// 16 bytes (byte 0 endianness 'l'/'B', 1 type, 2 flags, 3 version,
    /// 4..7 body_length u32 LE, 8..11 serial u32 LE, 12..15 header-fields
    /// array length u32 LE), the fields array follows at offset 16, and the
    /// body starts at align8(16 + header_length). Only little-endian ('l')
    /// messages are supported; 'B' and any other byte-order marker are
    /// rejected rather than decoded as little-endian by mistake.
    /// Field codes (D-Bus spec §5.1): 1 PATH, 2 INTERFACE, 3 MEMBER,
    /// 4 ERROR_NAME, 5 REPLY_SERIAL, 6 DESTINATION, 7 SENDER, 8 SIGNATURE.
    /// </summary>
    internal static (ParsedMessageHeader Header, int Consumed) DecodeMessage(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16)
            throw new InvalidDataException("D-Bus message shorter than the 16-byte fixed header.");
        // D-Bus byte order: 'l' = little-endian, 'B' = big-endian (spec §4.1).
        // This codec is little-endian only: reject 'B' and junk bytes (such
        // as 'L') explicitly instead of silently misreading the lengths.
        if (data[0] != (byte)'l')
            throw new InvalidDataException(data[0] == (byte)'B'
                ? "D-Bus big-endian ('B') messages are not supported (little-endian 'l' only)."
                : $"Unsupported D-Bus byte order byte 0x{data[0]:X2} (expected 'l').");
        if (data[3] != 1)
            throw new InvalidDataException($"Unsupported D-Bus protocol version {data[3]}.");
        var type = (DbusMessageType)data[1];
        uint bodyLen = BinaryPrimitives.ReadUInt32LittleEndian(data[4..8]);
        uint serial = BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]);
        uint headerLen = BinaryPrimitives.ReadUInt32LittleEndian(data[12..16]);
        ValidateWireLengths(headerLen, bodyLen);
        // header_length counts ONLY the fields array (no trailing padding).
        if (data.Length < 16 + (int)headerLen)
            throw new InvalidDataException("D-Bus header fields array truncated.");
        var bytes = data.ToArray();
        var reader = new BodyReader(bytes, 16);
        var fields = new List<HeaderField>();
        int fieldsEnd = 16 + (int)headerLen;
        string? errorName = null, signature = null, destination = null;
        uint replySerial = 0;
        while (reader.Position < fieldsEnd)
        {
            reader.Align(8);
            if (reader.Position >= fieldsEnd) break;
            byte code = reader.ReadByte();
            if (code == 0) break; // END_REQUIRED_FIELDS / padding byte
            string variantSig = reader.ReadSignature();
            var val = reader.ReadValue(variantSig.Length > 0 ? variantSig : "s");
            fields.Add(new HeaderField { Code = code, Value = val });
            switch (code)
            {
                case 4: errorName = val.AsString(); break;      // ERROR_NAME
                case 5: replySerial = val.AsUInt32(); break;    // REPLY_SERIAL
                case 6: destination = val.AsString(); break;    // DESTINATION
                case 8: signature = val.AsString(); break;      // SIGNATURE
            }
        }
        int bodyStart = (16 + (int)headerLen + 7) & ~7;
        int consumed = bodyStart + (int)bodyLen;
        if (data.Length < consumed)
            throw new InvalidDataException("D-Bus message body truncated.");
        return (new ParsedMessageHeader
        {
            Type = type,
            Serial = serial,
            BodyLength = bodyLen,
            HeaderLength = headerLen,
            Fields = fields,
            ErrorName = errorName,
            Signature = signature,
            ReplySerial = replySerial,
            Destination = destination
        }, consumed);
    }

    // D-Bus spec limits: a message is at most 2^27 bytes (128 MiB) and any
    // array (the header fields array included) at most 2^26 bytes (64 MiB).
    // Reject oversized wire lengths before allocating buffers for them.
    internal const uint MaxMessageLength = 1u << 27;
    internal const uint MaxArrayLength = 1u << 26;

    private static void ValidateWireLengths(uint headerLen, uint bodyLen)
    {
        if (headerLen > MaxArrayLength)
            throw new InvalidDataException($"D-Bus header fields length {headerLen} exceeds the protocol array limit.");
        if (bodyLen > MaxMessageLength || (ulong)16 + headerLen + bodyLen > MaxMessageLength)
            throw new InvalidDataException($"D-Bus message length (header {headerLen} + body {bodyLen}) exceeds the protocol message limit.");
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
        // Fixed header layout (D-Bus spec §4.1): byte 0 endian, 1 type,
        // 2 flags, 3 version, 4..7 body_length u32, 8..11 serial u32,
        // 12..15 header-fields array length u32.
        if (fixedHeader[0] != (byte)'l')
            throw new InvalidDataException(fixedHeader[0] == (byte)'B'
                ? "D-Bus big-endian ('B') messages are not supported (little-endian 'l' only)."
                : $"Unsupported D-Bus byte order byte 0x{fixedHeader[0]:X2} (expected 'l').");
        var type = (DbusMessageType)fixedHeader[1];
        uint bodyLen = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader[4..8]);
        uint headerLen = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader[12..16]);
        if (fixedHeader[3] != 1)
            throw new InvalidDataException($"Unsupported D-Bus protocol version {fixedHeader[3]}.");
        ValidateWireLengths(headerLen, bodyLen);

        // Header fields array: STRUCT(BYTE code, VARIANT value)*. Codes per
        // spec §5.1: 1 PATH, 2 INTERFACE, 3 MEMBER, 4 ERROR_NAME,
        // 5 REPLY_SERIAL, 6 DESTINATION, 7 SENDER, 8 SIGNATURE.
        // header_length counts ONLY the array (padding excluded).
        byte[] headerBytes = ReadExactBytes((int)headerLen, deadline);
        var reader = new BodyReader(headerBytes, 0);
        string? errorName = null, signature = null;
        uint replySerial = 0;
        int fieldsEnd = headerBytes.Length;
        while (reader.Position < fieldsEnd)
        {
            reader.Align(8);
            if (reader.Position >= fieldsEnd) break;
            byte code = reader.ReadByte();
            if (code == 0) break; // END_REQUIRED_FIELDS / padding byte
            string variantSig = reader.ReadSignature();
            var val = reader.ReadValue(variantSig.Length > 0 ? variantSig : "s");
            switch (code)
            {
                case 4: errorName = val.AsString(); break;      // ERROR_NAME
                case 5: replySerial = val.AsUInt32(); break;    // REPLY_SERIAL
                case 8: signature = val.AsString(); break;      // SIGNATURE
            }
        }
        // Body starts on an 8-byte boundary measured from message start:
        // 16 (fixed) + headerLen, padded up. The padding is NOT part of
        // header_length and must be consumed separately.
        int pad = (8 - ((16 + (int)headerLen) % 8)) % 8;
        if (pad > 0) _ = ReadExactBytes(pad, deadline);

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
        _stream.Write(Encoding.ASCII.GetBytes("BEGIN\r\n"), 0, 7);
        // Small drain: BEGIN has no reply; the next bytes are message stream.
    }

    private static string GetCurrentUidString()
    {
        // EXTERNAL auth expects the decimal uid as ASCII then hex-encoded.
        // Environment.UserName is a name, not numeric; use the uid file-free
        // approach: read /proc/self/loginuid when available, else fall back.
        try
        {
            // /proc/self/status Uid line: real, effective, saved, fs.
            // loginuid is 4294967295 (unset) in containers, which the bus
            // rejects; the effective uid is what EXTERNAL auth checks.
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
                var parts = line[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out var uid) && uid >= 0)
                    return uid.ToString();
            }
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

        // Header field codes (D-Bus spec §5.1): 1 PATH, 2 INTERFACE,
        // 3 MEMBER, 4 ERROR_NAME, 5 REPLY_SERIAL, 6 DESTINATION,
        // 7 SENDER, 8 SIGNATURE. The old code sent DESTINATION=4 and
        // SIGNATURE=7 (both wrong: 4 is ERROR_NAME, 7 is SENDER) — every
        // real daemon would reject or misroute those messages.
        var fields = new List<HeaderField>
        {
            new() { Code = 1, Value = DbusValue.FromObjectPath(objectPath) }, // PATH
            new() { Code = 2, Value = DbusValue.FromString(iface) },          // INTERFACE
            new() { Code = 3, Value = DbusValue.FromString(member) },         // MEMBER
            new() { Code = 6, Value = DbusValue.FromString(destination) },    // DESTINATION
        };
        string sig = signature ?? string.Empty;
        if (sig.Length > 0)
            fields.Add(new HeaderField { Code = 8, Value = DbusValue.FromSignature(sig) }); // SIGNATURE
        return EncodeMessage(DbusMessageType.MethodCall, serial, fields, bodyBytes);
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

    internal enum DbusMessageType : byte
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
        public static DbusValue FromInt16(short v) => new() { Signature = "n", Value = v };
        public static DbusValue FromUInt16(ushort v) => new() { Signature = "q", Value = v };
        public static DbusValue FromSignature(string sig) => new() { Signature = "g", Value = sig };
        public static DbusValue FromRaw(string sig, byte[] raw) => new() { Signature = sig, Raw = raw };

        // Variant values nest one DbusValue inside Value; unwrap so
        // Properties.Get results (signature "v") read like direct values.
        private DbusValue Unwrapped => Signature == "v" && Value is DbusValue inner ? inner : this;
        public string? AsString() => Unwrapped.Value as string;
        public uint AsUInt32() => Unwrapped.Value is uint u ? u : 0;
        public int AsInt32() => Unwrapped.Value is int i ? i : 0;
        public short AsInt16() => Unwrapped.Value is short n ? n : (short)0;
        public ushort AsUInt16() => Unwrapped.Value is ushort q ? q : (ushort)0;
        /// <summary>Tri-state boolean for AT-SPI methods that declare `b`:
        /// true/false from the wire, null when the reply was empty or not a boolean.</summary>
        public bool? AsBool() => Unwrapped.Value is bool b ? b : null;
        public IReadOnlyList<DbusValue>? AsArray() => Unwrapped.Value as IReadOnlyList<DbusValue>;
        // Structs are represented as nested DbusValue lists under Signature "(...)".
        public IReadOnlyList<DbusValue>? AsStruct() => Unwrapped.Value as IReadOnlyList<DbusValue>;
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
        /// <summary>Current read offset (absolute from buffer start).</summary>
        public int Position => _pos;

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

        public short ReadInt16()
        {
            Align(2);
            if (_pos + 2 > _data.Length) throw new InvalidDataException("D-Bus body underrun (i16).");
            var v = BinaryPrimitives.ReadInt16LittleEndian(_data.AsSpan(_pos, 2));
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
            uint lenU = ReadUInt32NoAlign();
            // Length + NUL terminator must both fit in the remaining buffer
            // (also rejects the 0x80000000..0xFFFFFFFF range before any cast).
            if ((long)lenU + 1 > _data.Length - _pos)
                throw new InvalidDataException("D-Bus body underrun (string).");
            int len = (int)lenU;
            var s = Encoding.UTF8.GetString(_data, _pos, len);
            _pos += len;
            if (_data[_pos] != 0) throw new InvalidDataException("D-Bus string is not NUL-terminated.");
            _pos++;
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
            if (len + 1 > _data.Length - _pos) throw new InvalidDataException("D-Bus body underrun (signature data).");
            var s = Encoding.ASCII.GetString(_data, _pos, len);
            _pos += len;
            if (_data[_pos] != 0) throw new InvalidDataException("D-Bus signature is not NUL-terminated.");
            _pos++;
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
                // A dict entry is a STRUCT(KEY, VALUE): 8-byte aligned.
                Align(8);
                string inner = type[1..^1];
                var parts = SplitSignature(inner);
                if (parts.Count != 2) throw new InvalidDataException($"Invalid D-Bus dict-entry type '{type}'.");
                var k = ReadValue(parts[0]);
                var v = ReadValue(parts[1]);
                return new DbusValue { Signature = type, Value = new List<DbusValue> { k, v } };
            }
            if (type[0] == 'a')
            {
                Align(4);
                if (_pos + 4 > _data.Length) throw new InvalidDataException("D-Bus array underrun.");
                uint byteLenU = ReadUInt32NoAlign();
                string elemType = type[1..];
                if (elemType.Length == 0) throw new InvalidDataException("D-Bus array with empty element type.");
                // Elements align to their own D-Bus type alignment (8 for
                // structs and dict entries, 4 for arrays/strings, 2 for
                // 16-bit ints, 1 for bytes/signatures/variants). Per spec the
                // length n does NOT include this padding after the length
                // field, so align FIRST and only then compute the array end.
                int alignment = AlignmentOf(elemType);
                if (alignment > 1) Align(alignment);
                if ((long)byteLenU > _data.Length - _pos)
                    throw new InvalidDataException("D-Bus array length exceeds message bounds.");
                int end = _pos + (int)byteLenU;
                var list = new List<DbusValue>();
                while (_pos < end)
                {
                    list.Add(ReadValue(elemType));
                    if (_pos < end && alignment > 1) Align(alignment);
                }
                if (_pos != end)
                    throw new InvalidDataException($"D-Bus array element misaligned or truncated (at {_pos}, array ends at {end}).");
                return new DbusValue { Signature = type, Value = list };
            }

            return type switch
            {
                "y" => new DbusValue { Signature = "y", Value = ReadByte() },
                "b" => new DbusValue { Signature = "b", Value = ReadUInt32() != 0 },
                // D-Bus INT16 ('n') is a signed two's-complement 16-bit
                // integer, 2-byte aligned, 2 bytes on the wire. The old code
                // used ReadInt32 (4-byte aligned, 4 bytes read, truncated to
                // short), which misdecoded and desynced every following value.
                "n" => new DbusValue { Signature = "n", Value = ReadInt16() },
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

        // D-Bus 1.0 alignment table (§1.1.2): VARIANT and SIGNATURE align
        // to 1 (the contained value realigns itself), 16-bit ints to 2,
        // 32-bit/string/object-path/array to 4, 64-bit/double/struct/
        // dict-entry to 8. (The old table aligned variants/16-bit to 4 and
        // dict entries to 4, corrupting av/a{..} arrays.)
        private static int AlignmentOf(string type) => type.Length == 0 ? 1 : type[0] switch
        {
            'y' or 'g' or 'v' => 1,
            'n' or 'q' => 2,
            'b' or 'i' or 'u' or 'h' or 's' or 'o' or 'a' => 4,
            'x' or 't' or 'd' or '(' or '{' => 8,
            _ => 1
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

        public void WriteUInt16(ushort v)
        {
            Align(2);
            Span<byte> tmp = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(tmp, v);
            _buf.AddRange(tmp.ToArray());
        }

        public void WriteInt16(short v)
        {
            Align(2);
            Span<byte> tmp = stackalloc byte[2];
            BinaryPrimitives.WriteInt16LittleEndian(tmp, v);
            _buf.AddRange(tmp.ToArray());
        }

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
                case "n":
                    WriteInt16(value.AsInt16());
                    break;
                case "q":
                    WriteUInt16(value.AsUInt16());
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
