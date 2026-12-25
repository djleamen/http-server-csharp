using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace codecrafters_http_server;

/// <summary>A request that cannot be served. <paramref name="status"/> is sent before the connection closes.</summary>
sealed class HttpException(string status) : Exception(status)
{
    public string Status { get; } = status;
}

/// <summary>The request line and headers of a request. The body stays in the connection.</summary>
sealed record HttpRequest(string Method, string Path, string Version, List<(string Name, string Value)> Headers)
{
    /// <summary>Returns the value of a header, joining repeated ones, or null if it is missing.</summary>
    public string? Header(string name)
    {
        string[] values = [.. Headers.Where(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value)];
        return values.Length > 0 ? string.Join(", ", values) : null;
    }

    /// <summary>Tells whether a header that holds a comma-separated list contains <paramref name="item"/>.</summary>
    public bool HeaderContains(string name, string item) =>
        Header(name)?.Split(',').Any(i => i.Trim().Equals(item, StringComparison.OrdinalIgnoreCase)) ?? false;

    /// <summary>Tells whether the client accepts an encoding; a quality of 0 means that it does not.</summary>
    public bool Accepts(string encoding) =>
        Header("Accept-Encoding")?.Split(',').Select(item => item.Split(';', StringSplitOptions.TrimEntries)).Any(item =>
            item[0].Equals(encoding, StringComparison.OrdinalIgnoreCase)
            && !item.Skip(1).Any(p => p.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(p.AsSpan(2), CultureInfo.InvariantCulture, out double quality) && quality == 0)) ?? false;
}

/// <summary>
/// Reads requests from a connection and writes the responses. A request may arrive in several
/// pieces, and what follows it is kept for the next request.
/// </summary>
sealed class HttpConnection(Socket socket) : IAsyncDisposable
{
    private readonly NetworkStream _stream = new(socket, ownsSocket: true);

    private const int MaxHeaderSize = 64 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly byte[] _buffer = new byte[MaxHeaderSize];
    private int _start, _end;
    private long _bodyLeft;
    private bool _expectsContinue;
    private bool _isHead;

    /// <summary>Whether another request may follow the current one.</summary>
    public bool KeepAlive { get; private set; }

    /// <summary>Reads up to the start of the body. Returns null if the client closed the connection.</summary>
    public async Task<HttpRequest?> ReadRequestAsync()
    {
        (KeepAlive, _isHead, _bodyLeft) = (false, false, 0);

        int length;
        while ((length = _buffer.AsSpan(_start, _end - _start).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                (_start, _end) = (0, _end - _start);
            }
            if (_end == _buffer.Length) throw new HttpException("431 Request Header Fields Too Large");
            int read = await ReceiveAsync(_buffer.AsMemory(_end));
            if (read == 0) return _end == 0 ? null : throw new HttpException("400 Bad Request");
            _end += read;
        }

        HttpRequest request = Parse(Encoding.Latin1.GetString(_buffer, _start, length));
        _start += length + 4;

        if (request.Header("Transfer-Encoding") != null) throw new HttpException("501 Not Implemented");
        if (request.Header("Content-Length") is { } bodyLength
            && !long.TryParse(bodyLength, NumberStyles.None, CultureInfo.InvariantCulture, out _bodyLeft))
            throw new HttpException("400 Bad Request");

        _isHead = request.Method == "HEAD";
        _expectsContinue = request.HeaderContains("Expect", "100-continue");
        KeepAlive = request.Version == "HTTP/1.1" && !request.HeaderContains("Connection", "close");
        return request;
    }

    private static HttpRequest Parse(string head)
    {
        string[] lines = head.Split("\r\n");
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || !requestLine[1].StartsWith('/') || !requestLine[2].StartsWith("HTTP/1."))
            throw new HttpException("400 Bad Request");

        var headers = new List<(string, string)>();
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || line.AsSpan(0, colon).ContainsAny(' ', '\t')) throw new HttpException("400 Bad Request");
            headers.Add((line[..colon], line[(colon + 1)..].Trim()));
        }
        // Clients should escape non-ASCII characters, but some send them as plain UTF-8.
        string target = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(requestLine[1].Split('?')[0]));
        string path = Uri.UnescapeDataString(target);
        return new HttpRequest(requestLine[0], path, requestLine[2], headers);
    }

    /// <summary>Copies the request body to <paramref name="target"/>.</summary>
    public async Task CopyBodyToAsync(Stream target)
    {
        if (_expectsContinue && _bodyLeft > 0 && _start == _end)
            await _stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray());

        while (_bodyLeft > 0)
        {
            if (_start == _end)
            {
                (_start, _end) = (0, await ReceiveAsync(_buffer));
                if (_end == 0) throw new HttpException("400 Bad Request");
            }
            int count = (int)Math.Min(_bodyLeft, _end - _start);
            await target.WriteAsync(_buffer.AsMemory(_start, count));
            _start += count;
            _bodyLeft -= count;
        }
    }

    public Task RespondAsync(string status, byte[]? body = null, string? contentType = null, string headers = "") =>
        RespondAsync(status, new MemoryStream(body ?? []), body?.Length ?? 0, contentType, headers);

    /// <summary>Sends a response with the first <paramref name="length"/> bytes of <paramref name="body"/>.</summary>
    public async Task RespondAsync(string status, Stream body, long length, string? contentType = null, string headers = "")
    {
        // Rather than read a body that nothing used, close the connection. If the client was not
        // yet told to send it, the next bytes could be either the body or a new request.
        if (_bodyLeft > 0) KeepAlive = false;

        // The length is needed even for an empty body. Without it, the client would wait for the connection to close.
        string head = $"HTTP/1.1 {status}\r\nContent-Length: {length}\r\n"
            + (contentType == null ? "" : $"Content-Type: {contentType}\r\n")
            + (KeepAlive ? "" : "Connection: close\r\n")
            + headers + "\r\n";

        // Send the head together with the start of the body.
        var chunk = new byte[Math.Max(16 * 1024, head.Length)];
        int used = Encoding.Latin1.GetBytes(head, chunk);
        long left = _isHead ? 0 : length;
        while (true)
        {
            int read = 0;
            if (left > 0 && used < chunk.Length)
            {
                read = await body.ReadAsync(chunk.AsMemory(used, (int)Math.Min(left, chunk.Length - used)));
                if (read == 0) throw new IOException("the file became shorter while it was sent");
            }
            left -= read;
            await _stream.WriteAsync(chunk.AsMemory(0, used + read));
            used = 0;
            if (left == 0) return;
        }
    }

    /// <summary>Reports a bad request, if the client is still there.</summary>
    public async Task TryRejectAsync(string status)
    {
        KeepAlive = false;
        try
        {
            await RespondAsync(status);
        }
        catch (IOException)
        {
            // The client has gone.
        }
    }

    private async Task<int> ReceiveAsync(Memory<byte> target)
    {
        using var timeout = new CancellationTokenSource(IdleTimeout);
        return await _stream.ReadAsync(target, timeout.Token);
    }

    /// <summary>
    /// Closes the connection. Input that is still arriving is discarded for a moment first, because
    /// closing a socket with unread input can destroy a response that the client has not read yet.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            while (await _stream.ReadAsync(_buffer, timeout.Token) > 0) { }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
        {
            // Already closed, or the client is still sending.
        }
        await _stream.DisposeAsync();
    }
}
