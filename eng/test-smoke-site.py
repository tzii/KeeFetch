"""Verify that a pre-existing server cannot provide evidence for another checkout."""

import errno
import http.server
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import unittest

from smoke_server import SmokeServer


class OtherSite(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.send_header("Content-Type", "text/html")
        self.end_headers()
        self.wfile.write(b'<head><meta name="keefetch-smoke-run" content="another-run"></head>')

    def log_message(self, *args):
        pass


class SmokeServerTests(unittest.TestCase):
    def test_only_one_http_server_can_own_the_port_in_either_order(self):
        # Binding here is synchronous. No HTTP request or timing assumption can
        # hide a second listener serving unmarked scripts, stylesheets or images.
        for owner, contender in (
            (http.server.ThreadingHTTPServer, SmokeServer),
            (SmokeServer, http.server.ThreadingHTTPServer),
        ):
            with self.subTest(owner=owner.__name__), owner(("127.0.0.1", 0), OtherSite) as first:
                with self.assertRaises(OSError) as refused:
                    with contender(first.server_address, OtherSite):
                        pass
                self.assertIn(refused.exception.errno, (errno.EADDRINUSE, errno.EACCES, 10048, 10013))

    def test_existing_site_on_requested_port_is_rejected_before_rendering(self):
        script = Path(__file__).with_name("smoke-site.ps1")
        with tempfile.TemporaryDirectory() as temp, http.server.ThreadingHTTPServer(
            ("127.0.0.1", 0), OtherSite
        ) as server:
            output = Path(temp) / "smoke"
            worker = threading.Thread(target=server.serve_forever, daemon=True)
            worker.start()
            try:
                # The browser must never start. An executable without browser support
                # keeps the test independent of the installed browser version.
                result = subprocess.run(
                    ["pwsh", "-NoProfile", "-File", str(script), "-Port", str(server.server_port),
                     "-OutputDir", str(output), "-BrowserPath", sys.executable, "-Widths", "375"],
                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=30,
                    encoding="utf-8", errors="replace",
                )
                self.assertNotEqual(result.returncode, 0, result.stdout)
                self.assertRegex(result.stdout, "Another server answered|Local smoke server exited")
                self.assertFalse(list(output.glob("*-attempt-*")))
                self.assertFalse((output / "results.json").exists())
                self.assertTrue(worker.is_alive())
            finally:
                server.shutdown()
                worker.join()


if __name__ == "__main__":
    unittest.main()
