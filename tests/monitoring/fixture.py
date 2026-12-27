"""Authenticated HTTP fixture; no camera or real camera credentials are required."""
import base64
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from contract import fixture_values


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "/api/metrics":
            self.send_error(404)
            return
        credentials = self.headers.get("Authorization", "")
        valid = "Basic " + base64.b64encode(b"zabbix-ci:fixture-password").decode()
        invalid_schema = "Basic " + base64.b64encode(b"schema-ci:fixture-password").decode()
        if credentials not in (valid, invalid_schema):
            self.send_response(401)
            self.send_header("WWW-Authenticate", 'Basic realm="CI fixture"')
            self.end_headers()
            return
        values = fixture_values()
        if credentials == invalid_schema:
            values["schema_version"] = 99
        body = json.dumps(values).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


if __name__ == "__main__":
    ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
