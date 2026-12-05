import http.server
import os
import shutil
import struct
import sys


REQUESTS = {"/v1/responses": 1, "/v1/responses/compact": 2}
MAX_REQUEST_BYTES = 32 * 1024 * 1024


class ResponsesHandler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, format, *args):
        pass

    def do_POST(self):
        self.close_connection = True
        operation = REQUESTS.get(self.path)
        if operation is None:
            self.send_error(404)
            return
        if self.headers.get("Transfer-Encoding") is not None:
            self.send_error(400)
            return
        try:
            length = int(self.headers.get("Content-Length", ""))
        except ValueError:
            self.send_error(411)
            return
        if not 0 < length <= MAX_REQUEST_BYTES:
            self.send_error(413)
            return

        body = self.rfile.read(length)
        if len(body) != length:
            return
        outgoing = sys.stdout.buffer
        incoming = sys.stdin.buffer
        outgoing.write(struct.pack("!BI", operation, length))
        outgoing.write(body)
        outgoing.flush()

        status, streaming = struct.unpack("!HB", incoming.read(3))
        self.send_response(status)
        self.send_header("Content-Type", "text/event-stream" if streaming else "application/json")
        self.send_header("Transfer-Encoding", "chunked")
        self.send_header("Connection", "close")
        self.end_headers()
        connected = True
        while True:
            size, = struct.unpack("!I", incoming.read(4))
            chunk = incoming.read(size)
            if len(chunk) != size:
                raise EOFError()
            if connected:
                try:
                    self.wfile.write(f"{size:x}\r\n".encode("ascii") + chunk + b"\r\n")
                    self.wfile.flush()
                except OSError:
                    connected = False
            if size == 0:
                return


home = os.environ["CODEX_HOME"]
shutil.copyfile("/opt/parley/config.toml", os.path.join(home, "config.toml"))
with http.server.HTTPServer(("127.0.0.1", 8793), ResponsesHandler) as server:
    sys.stdout.buffer.write(b"\x00")
    sys.stdout.buffer.flush()
    server.serve_forever()
