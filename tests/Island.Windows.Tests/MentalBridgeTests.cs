using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using Island.Core.Mental;
using Island.Windows.Mental;

namespace Island.Windows.Tests;

public sealed class MentalBridgeTests
{
    [Theory]
    [InlineData("https://127.0.0.1:47655", true)]
    [InlineData("https://localhost:47655", true)]
    [InlineData("chrome-extension://abcdefghijklmnopabcdefghijklmnop", true)]
    [InlineData("edge-extension://abcdefghijklmnopabcdefghijklmnop", true)]
    [InlineData("http://127.0.0.1:3000", false)]
    [InlineData("http://localhost:3000", false)]
    [InlineData("null", false)]
    [InlineData("https://evil.example.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAllowedOrigin_OnlyAllowsLoopbackLocalAndExtensions(string? origin, bool expected)
    {
        Assert.Equal(expected, MentalBridgeServer.IsAllowedOrigin(origin));
    }

    [Fact]
    public async Task Router_RefusesPathTraversalOutsideStaticRoot()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "di-mental-traversal-" + Guid.NewGuid().ToString("N"));
        string siteDir = Path.Combine(baseDir, "site");
        string siblingDir = Path.Combine(baseDir, "site-evil");
        Directory.CreateDirectory(siteDir);
        Directory.CreateDirectory(siblingDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(siteDir, "index.html"), "<html>ok</html>");
            await File.WriteAllTextAsync(Path.Combine(siblingDir, "secret.txt"), "TOP-SECRET");
            var tracker = new MentalTracker();
            using var server = new MentalBridgeServer(tracker, port: 0, staticRoot: siteDir, trustCertificate: false);

            string escaped = await SendAsync(server, "GET /../site-evil/secret.txt HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
            string encoded = await SendAsync(server, "GET /%2e%2e/site-evil/secret.txt HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");

            Assert.DoesNotContain("TOP-SECRET", escaped);
            Assert.StartsWith("HTTP/1.1 404 Not Found\r\n", escaped);
            Assert.DoesNotContain("TOP-SECRET", encoded);
            Assert.StartsWith("HTTP/1.1 404 Not Found\r\n", encoded);
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Start_WhenPortIsTaken_ReturnsFalseAndDoesNotLingerRunning()
    {
        int freePort;
        using (var probe = new TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            freePort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var first = new MentalBridgeServer(new MentalTracker(), port: freePort, staticRoot: null, trustCertificate: false);
        Assert.True(first.Start());
        using var second = new MentalBridgeServer(new MentalTracker(), port: freePort, staticRoot: null, trustCertificate: false);
        Assert.False(second.Start());
        Assert.False(second.IsRunning);
    }

    [Fact]
    public void OnDemandServer_StartsStoppedThenStartsAndStopsCleanly()
    {
        int freePort;
        using (var probe = new TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            freePort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }

        var tracker = new MentalTracker();
        using var server = new MentalBridgeServer(tracker, port: freePort, staticRoot: null, trustCertificate: false);

        var events = new List<bool>();
        server.RunningChanged += events.Add;

        Assert.False(server.IsRunning);
        Assert.True(server.Start());
        Assert.True(server.IsRunning);
        Assert.Equal([true], events);

        server.Stop();
        Assert.False(server.IsRunning);
        Assert.Equal([true, false], events);
    }

    [Fact]
    public async Task Router_ServesStaticGzipAndMentalApiEndpoints()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "di-mental-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string longHtml = "<!doctype html><title>Rotina OK</title><p>" + new string('x', 800) + "</p>";
            await File.WriteAllTextAsync(Path.Combine(tempDir, "index.html"), longHtml);

            var tracker = new MentalTracker();
            using var server = new MentalBridgeServer(tracker, port: 0, staticRoot: tempDir, trustCertificate: false);

            // 1. Static HTML with gzip compression
            string staticRaw = await SendAsync(server, "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nAccept-Encoding: gzip\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", staticRaw);
            Assert.Contains("Content-Encoding: gzip", staticRaw);

            // 2. Verify decompressed body contains expected HTML
            byte[] staticBytes = await SendBytesAsync(server, "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nAccept-Encoding: gzip\r\n\r\n");
            int sep = FindBodyStart(staticBytes);
            using (var gz = new GZipStream(new MemoryStream(staticBytes, sep, staticBytes.Length - sep), CompressionMode.Decompress))
            using (var reader = new StreamReader(gz, Encoding.UTF8))
            {
                string body = await reader.ReadToEndAsync();
                Assert.Contains("Rotina OK", body);
            }

            // 3. POST /api/mental/decision -> nao_ouvi (+60s)
            string payload = "{\"choice\":\"nao_ouvi\"}";
            string decisionRes = await SendAsync(
                server,
                $"POST /api/mental/decision HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\n\r\n{payload}");
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", decisionRes);
            Assert.Contains("\"secondsRemaining\":60", decisionRes);

            // 4. POST /api/mental/wallet consume 25s -> 35s left
            string consumePayload = "{\"action\":\"consume\",\"seconds\":25,\"source\":\"extension\"}";
            string consumeRes = await SendAsync(
                server,
                $"POST /api/mental/wallet HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {consumePayload.Length}\r\n\r\n{consumePayload}");
            Assert.Contains("\"secondsRemaining\":35", consumeRes);
            Assert.Contains("\"availableMinutes\":1", consumeRes);

            // 5. GET /api/mental/state reflects updated balance
            string stateRes = await SendAsync(server, "GET /api/mental/state HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
            Assert.Contains("\"secondsRemaining\":35", stateRes);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<string> SendAsync(MentalBridgeServer server, string rawRequest)
    {
        byte[] bytes = await SendBytesAsync(server, rawRequest);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]> SendBytesAsync(MentalBridgeServer server, string rawRequest)
    {
        byte[] reqBytes = Encoding.UTF8.GetBytes(rawRequest);
        using var stream = new DuplexMemoryStream(reqBytes);
        await server.ProcessHttpStreamAsync(stream, CancellationToken.None);
        return stream.WrittenBytes();
    }

    private static int FindBodyStart(byte[] data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i + 4;
        }
        return -1;
    }

    private sealed class DuplexMemoryStream(byte[] input) : Stream
    {
        private readonly MemoryStream _read = new(input);
        private readonly MemoryStream _write = new();

        public byte[] WrittenBytes() => _write.ToArray();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _write.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _read.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _write.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
