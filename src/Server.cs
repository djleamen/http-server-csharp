/**
 * HTTP Server - A simple HTTP/1.1 server implementation in C#
 * From CodeCrafters.io build-your-own-http-server (C#)
 *
 * Entry point: accepts connections and routes requests.
 * HttpConnection.cs reads requests and writes responses.
 */

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using codecrafters_http_server;

string? directory = null;
int port = 4221;
for (int i = 0; i + 1 < args.Length; i++)
{
    if (args[i] == "--directory") directory = Path.GetFullPath(args[++i]);
    else if (args[i] == "--port") port = int.Parse(args[++i]);
}

var listener = new TcpListener(IPAddress.Any, port);
listener.Start();
while (true)
{
    Socket client = await listener.AcceptSocketAsync();
    _ = Task.Run(() => ServeAsync(client));
}

async Task ServeAsync(Socket client)
{
    client.NoDelay = true;
    await using var connection = new HttpConnection(client);
    try
    {
        while (await connection.ReadRequestAsync() is { } request)
        {
            await RouteAsync(connection, request);
            if (!connection.KeepAlive) break;
        }
    }
    catch (HttpException e)
    {
        await connection.TryRejectAsync(e.Status);
    }
    catch (Exception e) when (e is IOException or OperationCanceledException)
    {
        // The client disconnected or sent nothing for too long.
    }
}

Task RouteAsync(HttpConnection connection, HttpRequest request)
{
    string path = request.Path;
    if (path.StartsWith("/files/") && directory != null)
        return ServeFileAsync(connection, request, directory, path["/files/".Length..]);
    if (path == "/")
        return connection.RespondAsync("200 OK");
    if (path.StartsWith("/echo/"))
        return EchoAsync(connection, request, path["/echo/".Length..]);
    if (path == "/user-agent")
        return connection.RespondAsync("200 OK", Encoding.Latin1.GetBytes(request.Header("User-Agent") ?? ""), "text/plain");
    return connection.RespondAsync("404 Not Found");
}

static Task EchoAsync(HttpConnection connection, HttpRequest request, string text)
{
    byte[] body = Encoding.UTF8.GetBytes(text);
    if (!request.Accepts("gzip")) return connection.RespondAsync("200 OK", body, "text/plain");

    using var compressed = new MemoryStream();
    using (var gzip = new GZipStream(compressed, CompressionMode.Compress)) gzip.Write(body);
    return connection.RespondAsync("200 OK", compressed.ToArray(), "text/plain", "Content-Encoding: gzip\r\n");
}

static async Task ServeFileAsync(HttpConnection connection, HttpRequest request, string directory, string name)
{
    // Resolve the name first, so that neither ".." nor an absolute path can leave the directory.
    string root = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
    string path = name.Contains('\0') ? "" : Path.GetFullPath(Path.Combine(directory, name));
    if (!path.StartsWith(root, StringComparison.Ordinal) || Directory.Exists(path))
    {
        await connection.RespondAsync("404 Not Found");
        return;
    }

    try
    {
        switch (request.Method)
        {
            case "GET" or "HEAD":
                await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    await connection.RespondAsync("200 OK", file, file.Length, "application/octet-stream");
                break;
            case "POST":
                await SaveAsync(connection, path);
                await connection.RespondAsync("201 Created");
                break;
            default:
                await connection.RespondAsync("405 Method Not Allowed", headers: "Allow: GET, HEAD, POST\r\n");
                break;
        }
    }
    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
    {
        await connection.RespondAsync("404 Not Found");
    }
    catch (UnauthorizedAccessException)
    {
        await connection.RespondAsync("403 Forbidden");
    }
}

static async Task SaveAsync(HttpConnection connection, string path)
{
    // Write to a temporary file first, so that an interrupted upload does not damage an existing file.
    string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".upload-{Guid.NewGuid():N}");
    try
    {
        await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            await connection.CopyBodyToAsync(file);
        File.Move(temporary, path, overwrite: true);
    }
    finally
    {
        File.Delete(temporary);
    }
}
