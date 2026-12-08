namespace SysGuard.Tests;

using SysGuard;

public sealed class BoundedLineReaderTests
{
    private static (BoundedLineStatus Status, string Line) Read(Stream stream, int maxBytes = BoundedLineReader.DefaultMaxBytes) =>
        BoundedLineReader.ReadLineAsync(stream, maxBytes, CancellationToken.None).GetAwaiter().GetResult();

    [Fact]
    public void Reads_a_line_ending_with_newline()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("STATUS\nresto"));

        var (status, line) = Read(stream);

        Assert.Equal(BoundedLineStatus.Line, status);
        Assert.Equal("STATUS", line);
    }

    [Fact]
    public void Strips_carriage_return()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("PING\r\n"));

        var (status, line) = Read(stream);

        Assert.Equal(BoundedLineStatus.Line, status);
        Assert.Equal("PING", line);
    }

    [Fact]
    public void Returns_the_tail_when_the_stream_ends_without_newline()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("STATUS"));

        var (status, line) = Read(stream);

        Assert.Equal(BoundedLineStatus.Line, status);
        Assert.Equal("STATUS", line);
    }

    [Fact]
    public void Empty_stream_is_end_of_stream()
    {
        using var stream = new MemoryStream();

        var (status, line) = Read(stream);

        Assert.Equal(BoundedLineStatus.EndOfStream, status);
        Assert.Equal(string.Empty, line);
    }

    [Fact]
    public void Oversized_line_is_refused_without_the_newline()
    {
        using var stream = new MemoryStream(new byte[64 * 1024]);

        var (status, line) = Read(stream, maxBytes: 64);

        Assert.Equal(BoundedLineStatus.TooLong, status);
        Assert.Equal(string.Empty, line);
    }

    [Fact]
    public void Line_exactly_at_the_limit_is_accepted()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(new string('a', 64) + "\n"));

        var (status, line) = Read(stream, maxBytes: 64);

        Assert.Equal(BoundedLineStatus.Line, status);
        Assert.Equal(64, line.Length);
    }

    [Fact]
    public void Line_one_byte_over_the_limit_is_refused()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(new string('a', 65) + "\n"));

        var (status, _) = Read(stream, maxBytes: 64);

        Assert.Equal(BoundedLineStatus.TooLong, status);
    }

    [Fact]
    public void Works_when_the_stream_returns_one_byte_at_a_time()
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("UNLOCK c2VuaGEtY29tcHJpZGE=\n");
        using var stream = new TrickleStream(payload);

        var (status, line) = Read(stream);

        Assert.Equal(BoundedLineStatus.Line, status);
        Assert.Equal("UNLOCK c2VuaGEtY29tcHJpZGE=", line);
    }

    [Fact]
    public void Multibyte_utf8_crossing_reads_is_decoded()
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("senha-ação-ç\n");
        using var stream = new TrickleStream(payload);

        var (status, line) = Read(stream);

        Assert.Equal(BoundedLineStatus.Line, status);
        Assert.Equal("senha-ação-ç", line);
    }

    [Fact]
    public void Invalid_maximum_is_refused()
    {
        using var stream = new MemoryStream();

        Assert.Throws<ArgumentOutOfRangeException>(() => Read(stream, maxBytes: 0));
    }

    /// <summary>Stream que devolve um byte por leitura, para exercitar o buffer que cresce.</summary>
    private sealed class TrickleStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= data.Length || count == 0) return 0;

            buffer[offset] = data[_position++];
            return 1;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
