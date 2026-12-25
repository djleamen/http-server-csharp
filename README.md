[![progress-banner](https://backend.codecrafters.io/progress/http-server/ce5a2df0-cde9-445e-9f8a-7e5c562dd34a)](https://app.codecrafters.io/users/codecrafters-bot?r=2qF)

# http-server-csharp

A small HTTP/1.1 server written in C# directly on TCP sockets, without ASP.NET or
`HttpListener`. Built for the CodeCrafters
["Build Your Own HTTP server"](https://app.codecrafters.io/courses/http-server/overview) challenge.

![A curl session covering plain and gzip responses, a file upload and a blocked path](docs/demo.png)

## Run it

You need the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0).

```sh
./your_program.sh --directory ./public
curl -i localhost:4221/echo/hello
```

| Option | Meaning |
| --- | --- |
| `--directory` | Folder for `/files/`. Without it, those paths return 404. |
| `--port` | Port to listen on. The default is 4221. |

Anyone who can reach the port can add and replace files in the folder, so use one
that holds nothing else.

## Endpoints

| Request | Response |
| --- | --- |
| `GET /` | 200 with no body |
| `GET /echo/{text}` | The text, compressed if the client accepts gzip |
| `GET /user-agent` | The client's `User-Agent` header |
| `GET /files/{name}` | The file |
| `POST /files/{name}` | Saves the body as the file and returns 201 |

## How it works

- `Server.cs` accepts connections and routes requests. Each connection has its own task, and
  waiting clients do not use a thread.
- `HttpConnection.cs` reads requests from a buffer, so split and pipelined requests work.
  Connections stay open between requests, for up to 60 seconds without activity.
- Files are streamed in both directions. An upload replaces an existing file only once it is complete.
- Paths are decoded and resolved before use, so `..` cannot leave the folder.

Chunked request bodies and HTTPS are not supported.

## Tests

The tests are written in Python with no dependencies. They build the server and talk to it over TCP:

```sh
python3 tests/test_server.py
```
