"""Loopback server for one instrumented website smoke run."""

import functools
import http.server
import socket
import sys


class SmokeServer(http.server.ThreadingHTTPServer):
    request_queue_size = 128
    daemon_threads = True
    allow_reuse_address = False
    allow_reuse_port = False

    def server_bind(self):
        # On Windows another HTTP server can otherwise request address reuse
        # and share the port even after this server has started listening.
        if sys.platform == "win32":
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        super().server_bind()


if __name__ == "__main__":
    port, directory = int(sys.argv[1]), sys.argv[2]
    handler = functools.partial(http.server.SimpleHTTPRequestHandler, directory=directory)
    with SmokeServer(("127.0.0.1", port), handler) as server:
        server.serve_forever()
