"""A stand-in for claude.ai, for the sign-in check in Windows CI (sign-in.ps1).

It answers on the local machine only. The runner's hosts file sends the app and the browser in its
sign-in window here, so whole sign-ins run without one request to the real claude.ai.

Its own addresses all start with /stand-in/:
  GET  /stand-in/                  a text that only this server sends
  POST /stand-in/sign-in/<person>  lets this person in on the login page, once, see EMAILS
  POST /stand-in/answers/<name>    how the API answers from now on, see ANSWERS
  GET  /stand-in/requests          every other request so far, with the session it carried
"""

import argparse
import json
import socket
import ssl
import threading
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

EMAILS = {
    "ada": "ada@example.com",
    "grace": "grace@example.com",
}

ANSWERS = (
    "refused",  # every session that asks has ended, and stays ended whatever is chosen next
    "numbers",  # each person gets their own numbers
    "weekly-only",  # the same, without a 5-hour limit
    "no-limits",  # usage without any limit in it
    "region",  # claude.ai does not serve the region the request comes from
    "cloudflare",  # Cloudflare stops the request before claude.ai sees it
    "not-visible",  # the session cannot see the organization it asks about
    "api-only",  # the first organization has only the API now, and ada has her plan in a second one
    "none-yet",  # a usage request waits until another of these is chosen
    "failing",  # a server error
)

FIRST = "11111111-2222-3333-4444-555555555555"
SECOND = "66666666-7777-8888-9999-000000000000"

# What each person has used of the 5-hour limit and of the week, in percent. The panel shows what is
# left. All of these differ, so its numbers say whose they are.
USED = {
    ("ada", FIRST): (18, 63),
    ("grace", FIRST): (45, 29),
    ("ada", SECOND): (36, 10),
}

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
  // Somebody who is let in already gets a session before the app has heard that the page is up. Its
  // requests have to carry the browser's name then too.
  askForSession();
</script>
</html>
"""


def organization(uuid, name, *capabilities):
    return {
        "uuid": uuid,
        "name": name,
        "billing_type": "stripe_subscription",
        "rate_limit_tier": "default_claude_max_5x",
        "capabilities": capabilities,
    }


def usage(session, week, answers):
    def in_hours(hours):
        return (datetime.now(timezone.utc) + timedelta(hours=hours)).isoformat(timespec="seconds")

    limits = [
        {"kind": "session", "percent": session, "resets_at": in_hours(3)},
        {"kind": "weekly_all", "percent": week, "resets_at": in_hours(100)},
    ]
    if answers == "weekly-only":
        del limits[0]
    if answers == "no-limits":
        limits.clear()
    return {"five_hour": None, "limits": limits}


def refusal(kind, code=None):
    return {"type": "error", "error": {"type": kind, "details": {"error_code": code}}}


def api_answer(path, person, answers):
    """The status and the body for one request, from this person or from nobody (an ended session too)."""
    if answers == "region":
        return 403, refusal("permission_error", "region_unavailable")
    if answers == "failing":
        return 500, refusal("api_error")
    if person is None:
        return 401, refusal("authentication_error")
    if path == "/api/account":
        return 200, {"email_address": EMAILS[person]}
    if path == "/api/organizations":
        if answers == "api-only":
            return 200, [
                organization(FIRST, "Stand-in Organization", "api"),
                organization(SECOND, "Stand-in Team", "chat", "claude_max"),
            ]
        return 200, [organization(FIRST, "Stand-in Organization", "chat", "claude_max")]

    asked, _, what = path.removeprefix("/api/organizations/").partition("/")
    if answers == "not-visible" or (person, asked) not in USED:
        return 404, refusal("not_found_error")
    if what == "prepaid/credits":
        return 200, {"amount": 4217, "currency": "USD"}
    if what != "usage":
        return 404, refusal("not_found_error")
    if answers == "api-only" and asked == FIRST:
        # The same answer as for a session that has ended.
        return 403, refusal("permission_error", "account_session_invalid")
    return 200, usage(*USED[person, asked], answers)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    # Shared by every connection, on both addresses. Whoever changes one of these holds the lock.
    changed = threading.Condition()
    answers = ANSWERS[0]
    signing_in = None  # whom the login page lets in next
    sessions = {}  # the person of each session handed out so far
    ended = set()  # the ones among them that claude.ai no longer takes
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
        elif path.startswith("/api/"):
            self.answer_api(path)
        else:
            self.record(404)
            self.answer(404, "", "text/plain")

    def do_POST(self):
        what, _, value = self.path.removeprefix("/stand-in/").partition("/")
        if what == "answers" and value in ANSWERS:
            with Handler.changed:
                Handler.answers = value
                Handler.changed.notify_all()
            self.answer(200, value, "text/plain")
        elif what == "sign-in" and value in EMAILS:
            with Handler.changed:
                Handler.signing_in = value
            self.answer(200, value, "text/plain")
        elif self.path == "/stand-in/session":
            self.let_in()
        else:
            self.record(404)
            self.answer(404, "", "text/plain")

    def let_in(self):
        """Gives the login page a session, a new one each time, when somebody is signing in."""
        with Handler.changed:
            person, Handler.signing_in = Handler.signing_in, None
            if person:
                number = 1 + list(Handler.sessions.values()).count(person)
                session = f"stand-in-{person}-{number}"
                Handler.sessions[session] = person
        if person:
            # The flags of the real cookie. The app takes no session without Secure and the path "/".
            cookie = f"sessionKey={session}; Domain=claude.ai; Path=/; Secure; HttpOnly; SameSite=Lax"
            self.answer(200, "", "text/plain", {"Set-Cookie": cookie})
        else:
            self.answer(202, "", "text/plain")

    def answer_api(self, path):
        with Handler.changed:
            if path.endswith("/usage"):
                Handler.changed.wait_for(lambda: Handler.answers != "none-yet")
            answers = Handler.answers
            session = self.session()
            if answers == "refused":
                Handler.ended.add(session)
            person = None if session in Handler.ended else Handler.sessions.get(session)
        if answers == "cloudflare":
            self.record(403)
            self.answer(403, "<html></html>", "text/html; charset=utf-8", {"cf-mitigated": "challenge"})
            return
        status, body = api_answer(path, person, answers)
        self.record(status)
        self.answer(status, json.dumps(body), "application/json")

    def session(self):
        """The session this request carries, or None when it is not one from here."""
        for cookie in self.headers.get("Cookie", "").split("; "):
            name, _, value = cookie.partition("=")
            if name == "sessionKey" and value in Handler.sessions:
                return value
        return None

    def record(self, status):
        Handler.requests.append({
            "path": self.path,
            "status": status,
            "session": self.session(),
            "userAgent": self.headers.get("User-Agent", ""),
        })

    def answer(self, status, text, content_type, headers=None):
        body = text.encode()
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        for name, value in (headers or {}).items():
            self.send_header(name, value)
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
