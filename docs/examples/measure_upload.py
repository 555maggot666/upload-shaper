#!/usr/bin/env python3
"""Example measurement source for Upload Shaper: serves the upload of one network interface as JSON.

Run it where the WAN interface is, usually on the router (Linux only). There is no authentication:
bind it to loopback or to an address that only your LAN reaches.
"""
import argparse
import json
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

INTERVAL_SECONDS = 10

latest = None  # The last measurement, replaced as a whole by the sampling thread.


def sample(counter):
    global latest
    previous = None  # (bytes, monotonic time)
    while True:
        try:
            sent, now = int(counter.read_text()), time.monotonic()
        except (OSError, ValueError) as error:
            print(f"cannot read {counter}: {error}", file=sys.stderr)
            previous = None
        else:
            if previous and sent >= previous[0]:
                mbits = (sent - previous[0]) * 8 / (now - previous[1]) / 1_000_000
                latest = {"upload_mbits": round(mbits, 3), "last_update": int(time.time())}
            elif previous:
                print("byte counter went backwards, skipping this value", file=sys.stderr)
            previous = (sent, now)
        # After a failure the old value stays, with its old last_update: the plugin sees that it is stale.
        time.sleep(INTERVAL_SECONDS)


class Handler(BaseHTTPRequestHandler):
    timeout = 10

    def do_GET(self):
        if latest is None:
            self.send_error(503, "No measurement yet")
            return
        body = json.dumps(latest).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_request(self, code="-", size="-"):
        pass  # The plugin asks every 10 seconds.


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--interface", required=True, help="WAN interface, for example ppp0")
    parser.add_argument("--bind", default="127.0.0.1", help="address to listen on (default: %(default)s)")
    parser.add_argument("--port", type=int, default=8099, help="port to listen on (default: %(default)s)")
    args = parser.parse_args()

    directory = Path("/sys/class/net") / args.interface
    counter = directory / "statistics" / "tx_bytes"
    if directory.parent != Path("/sys/class/net") or not counter.is_file():
        parser.error(f"unknown interface: {args.interface}")

    server = ThreadingHTTPServer((args.bind, args.port), Handler)
    threading.Thread(target=sample, args=(counter,), daemon=True).start()
    print(f"serving the upload of {args.interface} on http://{args.bind}:{args.port}/", file=sys.stderr)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
