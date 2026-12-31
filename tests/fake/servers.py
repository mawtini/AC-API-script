"""Fake Google token check and fake bridge for tests/gateway.sh."""
import json, os, urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Thread

TOKENS = {
    "good": dict(aud="our-client", email="boss@example.com", email_verified="true", expires_in="3000"),
    "other-app": dict(aud="another-client", email="boss@example.com", email_verified="true", expires_in="3000"),
    "stranger": dict(aud="our-client", email="stranger@example.com", email_verified="true", expires_in="3000"),
    "unverified": dict(aud="our-client", email="boss@example.com", email_verified="false", expires_in="3000"),
    "expired": dict(aud="our-client", email="boss@example.com", email_verified="true", expires_in="0"),
}


class Base(BaseHTTPRequestHandler):
    def log_message(self, *a): pass

    def reply(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


class Google(Base):
    def do_GET(self):
        token = urllib.parse.parse_qs(urllib.parse.urlparse(self.path).query)["access_token"][0]
        if token == "google-down": return self.reply(500, {})
        self.reply(200, TOKENS[token]) if token in TOKENS else self.reply(400, {"error": "invalid_token"})


class Bridge(Base):
    def do_GET(self):
        if self.headers["X-Api-Key"] != os.environ["BRIDGE_KEY"]: return self.reply(401, {"error": "key"})
        self.reply(200, {"path": self.path})

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if "DROP" in body["sql"]: return self.reply(400, {"error": "Only SELECT is allowed."})
        self.reply(200, {"got": body["sql"]})


Thread(target=ThreadingHTTPServer(("127.0.0.1", int(os.environ["GOOGLE_PORT"])), Google).serve_forever).start()
ThreadingHTTPServer(("127.0.0.1", int(os.environ["BRIDGE_PORT"])), Bridge).serve_forever()
