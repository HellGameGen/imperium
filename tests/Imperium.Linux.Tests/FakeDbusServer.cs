using System.Net;
using System.Net.Sockets;
using System.Text;
using Imperium.Linux;

/// <summary>
/// Minimal in-process D-Bus server over loopback TCP for socket-level tests
/// of <see cref="DbusConnection"/> (SASL EXTERNAL accept, framing, serial
/// matching, error replies). Test-only: it accepts any EXTERNAL identity and
/// sends whatever frames the test's handler writes. It is NOT an AT-SPI
/// server and proves nothing about live accessibility buses.
/// </summary>
internal sealed class FakeDbusServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private readonly object _writeLock = new();
    public int Port { get; }
    public Exception? Failure { get; private set; }

    /// <summary>Called for each decoded incoming message with a send(frame)
    /// callback that writes one complete frame to the client (thread-safe;
    /// may be invoked later from another task to reorder replies).</summary>
    public Action<DbusConnection.ParsedMessageHeader, byte[], Action<byte[]>>? Handler { get; set; }

    public FakeDbusServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
            using var stream = client.GetStream();
            ReadLine(stream); // NUL + "AUTH EXTERNAL <hex>\r\n"
            WriteAll(stream, Encoding.ASCII.GetBytes("OK 0123456789abcdef0123456789abcdef\r\n"));
            ReadLine(stream); // "BEGIN\r\n"
            var buffer = new List<byte>(4096);
            var chunk = new byte[4096];
            while (!_cts.IsCancellationRequested)
            {
                int n;
                try { n = await stream.ReadAsync(chunk, _cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (IOException) { break; }
                if (n <= 0) break;
                for (int i = 0; i < n; i++) buffer.Add(chunk[i]);
                while (buffer.Count >= 16)
                {
                    uint bodyLen = BitConverter.ToUInt32(buffer.GetRange(4, 4).ToArray(), 0);
                    uint headerLen = BitConverter.ToUInt32(buffer.GetRange(12, 4).ToArray(), 0);
                    int total = (int)((16 + headerLen + 7) & ~7u) + (int)bodyLen;
                    if (buffer.Count < total) break;
                    var raw = buffer.GetRange(0, total).ToArray();
                    buffer.RemoveRange(0, total);
                    DbusConnection.ParsedMessageHeader header;
                    try { (header, _) = DbusConnection.DecodeMessage(raw); }
                    catch { continue; } // client-side garbage is not under test here
                    Handler?.Invoke(header, raw, frame => WriteAll(stream, frame));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Failure = ex;
        }
    }

    private void WriteAll(NetworkStream stream, byte[] frame)
    {
        lock (_writeLock)
        {
            try { stream.Write(frame, 0, frame.Length); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }

    private static void ReadLine(NetworkStream stream)
    {
        var one = new byte[1];
        while (true)
        {
            int n = stream.Read(one, 0, 1);
            if (n <= 0 || one[0] == (byte)'\n') return;
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _acceptTask.Wait(1500); } catch { }
        _cts.Dispose();
    }
}

/// <summary>Hand-assembled D-Bus reply frames for the fake socket server.</summary>
internal static class DbusTestFrames
{
    public static string? Member(DbusConnection.ParsedMessageHeader hdr) =>
        hdr.Fields.FirstOrDefault(f => f.Code == 3)?.Value?.AsString();

    public static byte[] StringBody(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var body = new List<byte>();
        body.AddRange(BitConverter.GetBytes((uint)bytes.Length));
        body.AddRange(bytes);
        body.Add(0);
        return body.ToArray();
    }

    public static byte[] Reply(uint replySerial, uint serverSerial, string signature, byte[] body) =>
        DbusConnection.EncodeMessage(DbusConnection.DbusMessageType.MethodReturn, serverSerial,
            new[]
            {
                new DbusConnection.HeaderField { Code = 5, Value = DbusConnection.DbusValue.FromUInt32(replySerial) },
                new DbusConnection.HeaderField { Code = 8, Value = DbusConnection.DbusValue.FromSignature(signature) },
            }, body);

    public static byte[] Error(uint replySerial, uint serverSerial, string errorName, string errorMessage) =>
        DbusConnection.EncodeMessage(DbusConnection.DbusMessageType.Error, serverSerial,
            new[]
            {
                new DbusConnection.HeaderField { Code = 4, Value = DbusConnection.DbusValue.FromString(errorName) },
                new DbusConnection.HeaderField { Code = 5, Value = DbusConnection.DbusValue.FromUInt32(replySerial) },
                new DbusConnection.HeaderField { Code = 8, Value = DbusConnection.DbusValue.FromSignature("s") },
            }, StringBody(errorMessage));

    public static byte[] Signal(uint serverSerial, string signature, byte[] body) =>
        DbusConnection.EncodeMessage(DbusConnection.DbusMessageType.Signal, serverSerial,
            new[]
            {
                new DbusConnection.HeaderField { Code = 8, Value = DbusConnection.DbusValue.FromSignature(signature) },
            }, body);
}
