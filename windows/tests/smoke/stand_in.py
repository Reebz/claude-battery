"""A stand-in for claude.ai, for the sign-in check in Windows CI (sign-in.ps1).

It answers on the local machine only. The runner's hosts file sends the app and the browser in its
sign-in window here, so a whole sign-in runs without one request to the real claude.ai.

Its own addresses all start with /stand-in/:
  GET  /stand-in/              a text that only this server sends
  POST /stand-in/state/<name>  what to do from now on, see STATES
  GET  /stand-in/requests      every other request so far, without a cookie value
"""

import argparse
import json
import socket
import ssl
import threading
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

STATES = (
    "waiting",  # the login page is up and nobody has signed in yet
    "refusing",  # the page gives the browser a session, and the API refuses it
    "accepting",  # the page gives the browser a session, and the API accepts it
)

SESSION = "sessionKey=stand-in-session"

# The page fills the window with a colour the app has nowhere, so that a screenshot shows whether the
# browser is visible. It asks for the session itself, as claude.ai's page does once the user is let in.
LOGIN_PAGE = """<!doctype html>
<html lang="en">
<meta charset="utf-8">
<title>Stand-in for claude.ai</title>
<link rel="icon" href="data:,">
<style>html { background: #ff00ff; }</style>
<script>
  async function askForSession() {
    const answer = await fetch("/stand-in/session", { method: "POST" });
    if (answer.status !== 200) setTimeout(askForSession, 500);
  }
  addEventListener("load", askForSession);
</script>
</html>
"""

ORGANIZATION = "11111111-2222-3333-4444-555555555555"


def in_hours(hours):
    return (datetime.now(timezone.utc) + timedelta(hours=hours)).isoformat(timespec="seconds")


def api_answer(path):
    """The body for an accepted session, or None for an address this server does not know."""
    if path == "/api/organizations":
        return [{
            "uuid": ORGANIZATION,
            "name": "Stand-in Organization",
            "billing_type": "stripe_subscription",
            "rate_limit_tier": "default_claude_max_5x",
            "capabilities": ["chat", "claude_max"],
        }]
    if path == "/api/account":
        return {"email_address": "ada@example.com"}
    if path == f"/api/organizations/{ORGANIZATION}/usage":
        # The panel shows what is left: 82% of the session and 37% of the week.
        return {
            "limits": [
                {"kind": "session", "percent": 18, "resets_at": in_hours(3)},
                {"kind": "weekly_all", "percent": 63, "resets_at": in_hours(100)},
            ],
        }
    if path == f"/api/organizations/{ORGANIZATION}/prepaid/credits":
        return {"amount": 4217, "currency": "USD"}
    return None


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    # Shared by every connection, on both addresses.
    state = STATES[0]
    requests = []

    def do_GET(self):
        path = self.path.split("?")[0]
        if path == "/stand-in/":
            self.answer(200, "stand-in for claude.ai", "text/plain")
        elif path == "/stand-in/requests":
            self.answer(200, json.dumps(Handler.requests), "application/json")
        elif path == "/login":
            self.record(200)
            self.answer(200, LOGIN_PAGE, "text/html; charset=utf-8")
        elif not path.startswith("/api/"):
            self.record(404)
            self.answer(404, "", "text/plain")
        elif Handler.state != "accepting" or not self.has_session():
            self.answer_api(401, {"type": "error", "error": {"type": "authentication_error"}})
        elif (body := api_answer(path)) is None:
            self.answer_api(404, {"type": "error", "error": {"type": "not_found_error"}})
        else:
            self.answer_api(200, body)

    def do_POST(self):
        state = self.path.removeprefix("/stand-in/state/")
        if state in STATES:
            Handler.state = state
            self.answer(200, state, "text/plain")
        elif self.path == "/stand-in/session" and Handler.state == "waiting":
            self.answer(202, "", "text/plain")
        elif self.path == "/stand-in/session":
            # The flags of the real cookie. The app takes no session without Secure and the path "/".
            cookie = f"{SESSION}; Domain=claude.ai; Path=/; Secure; HttpOnly; SameSite=Lax"
            self.answer(200, "", "text/plain", cookie)
        else:
            self.record(404)
            self.answer(404, "", "text/plain")

    def has_session(self):
        return SESSION in self.headers.get("Cookie", "").split("; ")

    def record(self, status):
        Handler.requests.append({
            "path": self.path,
            "status": status,
            "hasSession": self.has_session(),
            "userAgent": self.headers.get("User-Agent", ""),
        })

    def answer_api(self, status, body):
        self.record(status)
        self.answer(status, json.dumps(body), "application/json")

    def answer(self, status, text, content_type, cookie=None):
        body = text.encode()
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        if cookie:
            self.send_header("Set-Cookie", cookie)
        self.end_headers()
        self.wfile.write(body)


class Server(ThreadingHTTPServer):
    # On Windows, reusing an address also succeeds when another program is listening on it, and either
    # of the two may then get a request.
    allow_reuse_address = False


class ServerV6(Server):
    address_family = socket.AF_INET6


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--certificate", required=True, help="PEM file with the certificate and its key")
    parser.add_argument("--port", type=int, default=443)
    options = parser.parse_args()

    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.load_cert_chain(options.certificate)

    servers = [Server(("127.0.0.1", options.port), Handler), ServerV6(("::1", options.port), Handler)]
    for server in servers:
        # The handshake waits for the first read, in the connection's own thread. A browser opens
        # connections ahead of need, and one that says nothing must not hold up the others.
        server.socket = tls.wrap_socket(server.socket, server_side=True, do_handshake_on_connect=False)

    threading.Thread(target=servers[0].serve_forever, daemon=True).start()
    servers[1].serve_forever()


if __name__ == "__main__":
    main()
