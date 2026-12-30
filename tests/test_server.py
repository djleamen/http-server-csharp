"""
End-to-end tests: each one talks HTTP over TCP to a real server process on port 4221.

Run with ``python3 tests/test_server.py``. The server is built first unless the
``HTTP_SERVER`` environment variable names an existing binary.
"""

import gzip
import http.client
import os
import socket
import subprocess
import tempfile
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PORT = 4221


class ServerTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temporary = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temporary.cleanup)
        cls.outside = Path(temporary.name)
        cls.files = cls.outside / "files"
        cls.files.mkdir()
        (cls.outside / "secret").write_text("secret")
        (cls.outside / "files-private").mkdir()
        (cls.outside / "files-private" / "secret").write_text("secret")

        server = os.environ.get("HTTP_SERVER")
        if not server:
            subprocess.run(["dotnet", "build", "--configuration", "Release", "--output",
                            str(cls.outside / "build"), str(ROOT / "codecrafters-http-server.csproj")],
                           check=True, stdout=subprocess.DEVNULL)
            server = str(cls.outside / "build" / "codecrafters-http-server")
        process = subprocess.Popen([server, "--directory", str(cls.files)])
        cls.addClassCleanup(process.wait)
        cls.addClassCleanup(process.kill)
        for _ in range(100):
            try:
                socket.create_connection(("127.0.0.1", PORT)).close()
                return
            except OSError:
                time.sleep(0.05)
        raise RuntimeError("server did not start")

    def connect(self):
        connection = http.client.HTTPConnection("127.0.0.1", PORT, timeout=3)
        self.addCleanup(connection.close)
        return connection

    def request(self, method, path, body=None, headers={}, connection=None):
        connection = connection or self.connect()
        connection.request(method, path, body, headers)
        response = connection.getresponse()
        return response.status, response.read(), response.headers

    def raw(self, *parts):
        """Sends the parts separately and returns everything up to the end of the connection."""
        with socket.create_connection(("127.0.0.1", PORT), timeout=3) as s:
            for part in parts:
                s.sendall(part)
                time.sleep(0.05)
            data = b""
            while chunk := s.recv(65536):
                data += chunk
            return data

    def test_routes(self):
        self.assertEqual(self.request("GET", "/")[0], 200)
        self.assertEqual(self.request("GET", "/nope")[0], 404)
        self.assertEqual(self.request("GET", "/echo/abc")[:2], (200, b"abc"))
        self.assertEqual(self.request("GET", "/user-agent", headers={"User-Agent": "me/1"})[1], b"me/1")

    def test_connection_is_reused_after_an_empty_response(self):
        connection = self.connect()
        for path, status in (("/", 200), ("/nope", 404), ("/files/nope", 404), ("/echo/x", 200)):
            self.assertEqual(self.request("GET", path, connection=connection)[0], status)

    def test_echo_decodes_the_path(self):
        self.assertEqual(self.request("GET", "/echo/a%20b%C3%A9?x=1")[1], "a bé".encode())
        self.assertTrue(self.raw("GET /echo/é HTTP/1.0\r\n\r\n".encode()).endswith("é".encode()))

    def test_gzip(self):
        _, body, headers = self.request("GET", "/echo/abc", headers={"Accept-Encoding": "br, GZIP;q=0.5"})
        self.assertEqual(headers["Content-Encoding"], "gzip")
        self.assertEqual(gzip.decompress(body), b"abc")
        for refused in ("br", "gzip;q=0", "not-gzip"):
            _, body, headers = self.request("GET", "/echo/abc", headers={"Accept-Encoding": refused})
            self.assertEqual((headers["Content-Encoding"], body), (None, b"abc"))

    def test_binary_file_round_trip(self):
        content = bytes(range(256)) * 5000
        self.assertEqual(self.request("POST", "/files/data.bin", content)[0], 201)
        self.assertEqual((self.files / "data.bin").read_bytes(), content)
        self.assertEqual(self.request("GET", "/files/data.bin")[1], content)

    def test_file_name_is_decoded(self):
        (self.files / "a b.txt").write_text("x")
        self.assertEqual(self.request("GET", "/files/a%20b.txt")[1], b"x")

    def test_files_outside_the_directory_are_not_served(self):
        for path in ("../secret", "%2e%2e/secret", "..%2Fsecret", str(self.outside / "secret"),
                     "%2F" + str(self.outside / "secret")[1:], "../files-private/secret"):
            self.assertEqual(self.request("GET", "/files/" + path)[0], 404, path)
            self.assertNotEqual(self.request("POST", "/files/" + path, "hacked")[0], 201, path)
        self.assertEqual((self.outside / "secret").read_text(), "secret")

    def test_failed_upload_gets_a_response(self):
        self.assertEqual(self.request("POST", "/files/no/such/directory", "x")[0], 404)
        (self.files / "folder").mkdir()
        self.assertEqual(self.request("POST", "/files/folder", "x")[0], 404)

    def test_interrupted_upload_does_not_replace_the_file(self):
        (self.files / "keep").write_text("old")
        with socket.create_connection(("127.0.0.1", PORT)) as s:
            s.sendall(b"POST /files/keep HTTP/1.1\r\nHost: x\r\nContent-Length: 10\r\n\r\nnew")
        time.sleep(0.2)
        self.assertEqual((self.files / "keep").read_text(), "old")
        self.assertEqual([p.name for p in self.files.iterdir() if p.name.startswith(".")], [])

    def test_other_methods_do_not_return_the_file(self):
        (self.files / "a").write_text("x")
        self.assertEqual(self.request("DELETE", "/files/a")[0], 405)
        status, body, headers = self.request("HEAD", "/files/a")
        self.assertEqual((status, body, headers["Content-Length"]), (200, b"", "1"))

    def test_long_headers(self):
        agent = "x" * 5000
        self.assertEqual(self.request("GET", "/user-agent", headers={"User-Agent": agent})[1], agent.encode())

    def test_request_split_across_packets(self):
        self.assertTrue(self.raw(b"GET /echo/ab", b"c HTTP/1.1\r\nHost: x\r\nConnec",
                                 b"tion: close\r\n\r\n").endswith(b"\r\n\r\nabc"))

    def test_pipelined_requests(self):
        reply = self.raw(b"POST /files/p HTTP/1.1\r\nHost: x\r\nContent-Length: 2\r\n\r\nhi"
                         b"GET /files/p HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n")
        self.assertEqual(reply.count(b"HTTP/1.1 "), 2)
        self.assertTrue(reply.endswith(b"\r\n\r\nhi"))

    def test_http_1_0_closes_the_connection(self):
        self.assertTrue(self.raw(b"GET /echo/a HTTP/1.0\r\n\r\n").endswith(b"a"))

    def test_expect_continue(self):
        with socket.create_connection(("127.0.0.1", PORT), timeout=3) as s:
            s.sendall(b"POST /files/e HTTP/1.1\r\nHost: x\r\nExpect: 100-continue\r\nContent-Length: 1\r\n\r\n")
            self.assertEqual(s.recv(100), b"HTTP/1.1 100 Continue\r\n\r\n")
            s.sendall(b"x")
            self.assertIn(b"201", s.recv(100))

    def test_bad_requests(self):
        for request, status in ((b"nonsense\r\n\r\n", b"400"),
                                (b"GET / HTTP/1.1\r\nbad header\r\n\r\n", b"400"),
                                (b"POST /files/x HTTP/1.1\r\nContent-Length: -1\r\n\r\n", b"400"),
                                (b"POST /files/x HTTP/1.1\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\n", b"400"),
                                (b"POST /files/x HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", b"501"),
                                (b"GET / HTTP/1.1\r\nA: " + b"x" * 100_000 + b"\r\n\r\n", b"431")):
            self.assertEqual(self.raw(request)[9:12], status, request[:60])

    def test_idle_connections_do_not_block_others(self):
        for _ in range(300):
            idle = socket.create_connection(("127.0.0.1", PORT))
            self.addCleanup(idle.close)
        start = time.time()
        self.assertEqual(self.request("GET", "/echo/a")[1], b"a")
        self.assertLess(time.time() - start, 1)


if __name__ == "__main__":
    unittest.main()
