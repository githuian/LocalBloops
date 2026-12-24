"""Tests the Garage 61 login and teammate lap search that Telementor will use. Needs only Python 3.

    python3 tools/garage61-test.py

Logs in through the browser (OAuth2 with PKCE, no client secret), lists the fastest teammate laps of the current
season for a track and car, with open and fixed setups apart, and downloads one as a CSV into Downloads.
The access token is only kept in memory and never printed; the login has to be repeated each run.
"""
import base64
import csv
import hashlib
import http.server
import io
import json
import re
import secrets
import time
import urllib.error
import urllib.parse
import urllib.request
import webbrowser
from pathlib import Path

CLIENT_ID = "01MAK28P4CHRMCBY51K2P2AQGH"  # public: it names the app, it isn't a secret
SITE = "https://garage61.net"
PORT = 47611
REDIRECT = f"http://127.0.0.1:{PORT}/callback"
SCOPE = "driving_data"
LOGIN_SECONDS = 300
SETUPS = {1: "open", 2: "fixed"}
NEEDED = ("Speed", "LapDistPct", "Lat", "Lon", "Brake", "Throttle", "Gear", "SteeringWheelAngle")
DOWNLOADS = Path.home() / "Downloads"


class Problem(Exception):
    """Something to tell the user, without a traceback."""


def send(request, what):
    request.add_header("User-Agent", "Telementor-test/1.0")
    for attempt in range(3):
        try:
            with urllib.request.urlopen(request, timeout=30) as r:
                return r.read()
        except urllib.error.HTTPError as e:
            body = e.read().decode("utf-8", "replace")
            wait = e.headers.get("Retry-After", "")
            if e.code == 429 and attempt < 2 and wait.isdigit() and int(wait) <= 60:
                print(f"  Garage 61 asks to wait {wait} s...")
                time.sleep(int(wait) + 1)
                continue
            try:
                data = json.loads(body)
                message = data.get("message") or data.get("error_description") or data.get("error") or ""
            except (ValueError, AttributeError):
                message = ""
            raise Problem(f"{what} failed: HTTP {e.code} {message}".rstrip()) from None
        except OSError as e:  # no connection, timed out or dropped
            raise Problem(f"{what} failed: {getattr(e, 'reason', e)}") from None


def log_in():
    verifier = secrets.token_urlsafe(64)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode()
    state = secrets.token_urlsafe(24)
    answer = {}

    class Callback(http.server.BaseHTTPRequestHandler):
        timeout = 5  # browsers open spare connections and leave them idle

        def do_GET(self):
            url = urllib.parse.urlsplit(self.path)
            query = {k: v[0] for k, v in urllib.parse.parse_qs(url.query).items()}
            ours = url.path == "/callback" and secrets.compare_digest(query.get("state", "").encode(), state.encode())
            if ours:
                answer.update(query)
            text = "You can close this tab and go back to Terminal." if ours else "Not a Telementor login."
            self.send_response(200 if ours else 404)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.end_headers()
            self.wfile.write(text.encode())

        def log_message(self, *args):
            pass  # the address holds the login code

    try:
        server = http.server.HTTPServer(("127.0.0.1", PORT), Callback)
    except OSError as e:
        raise Problem(f"Can't listen on port {PORT}: {e.strerror}. Is another login still open?") from None
    with server:
        server.timeout = 1
        url = f"{SITE}/app/account/oauth?" + urllib.parse.urlencode({
            "response_type": "code", "client_id": CLIENT_ID, "redirect_uri": REDIRECT, "scope": SCOPE,
            "state": state, "code_challenge": challenge, "code_challenge_method": "S256"})
        print("Opening Garage 61 in your browser. If nothing opens, go to:\n" + url + "\n")
        webbrowser.open(url)
        deadline = time.monotonic() + LOGIN_SECONDS
        while not answer and time.monotonic() < deadline:
            server.handle_request()
    if not answer:
        raise Problem("No login came back within 5 minutes. If the browser showed an error, tell me what it said.")
    if "code" not in answer:
        raise Problem(f"Garage 61 refused the login: {answer.get('error_description') or answer.get('error')}")

    form = urllib.parse.urlencode({"grant_type": "authorization_code", "client_id": CLIENT_ID,
                                   "code": answer["code"], "redirect_uri": REDIRECT, "code_verifier": verifier})
    reply = json.loads(send(urllib.request.Request(f"{SITE}/api/oauth/token", form.encode()), "Finishing the login"))
    if not reply.get("access_token"):
        raise Problem("Garage 61 sent no access token.")
    print(f"Logged in. Stays logged in with a refresh token: {'yes' if reply.get('refresh_token') else 'NO'}")
    return reply["access_token"]


class Api:
    def __init__(self, token):
        self._token = token

    def raw(self, path, what, **query):
        url = f"{SITE}/api/v1/{path}" + ("?" + urllib.parse.urlencode(query) if query else "")
        request = urllib.request.Request(url)
        request.add_unredirected_header("Authorization", f"Bearer {self._token}")  # not for other servers
        return send(request, what)

    def get(self, path, what, **query):
        return json.loads(self.raw(path, what, **query))

    def items(self, path, what, **query):
        data = self.get(path, what, **query)
        return data.get("items") or [] if isinstance(data, dict) else data


def name_of(item):
    variant = item.get("variant")
    return item.get("name", "?") + (f" ({variant})" if variant else "")


def choose(what, items):
    """Asks for part of a name until one item is picked."""
    while True:
        words = input(f"{what} (part of the name): ").lower().split()
        found = [i for i in items if words and all(w in name_of(i).lower() for w in words)]
        if not found:
            print("  Nothing matches.")
            continue
        if len(found) > 30:
            print(f"  {len(found)} match; type a bit more.")
            continue
        if len(found) == 1:
            print("  " + name_of(found[0]))
            return found[0]
        picked = pick([name_of(i) for i in found])
        if picked is not None:
            return found[picked]


def pick(names):
    for n, name in enumerate(names, 1):
        print(f"  {n}. {name}")
    answer = input("  Number (Enter to search again): ").strip()
    return int(answer) - 1 if answer.isdigit() and 1 <= int(answer) <= len(names) else None


def lap_time(seconds):
    ms = round(seconds * 1000)
    return f"{ms // 60000:02}.{ms // 1000 % 60:02}.{ms % 1000:03}"


def driver_of(lap):
    d = lap.get("driver") or {}
    return f"{d.get('firstName', '')} {d.get('lastName', '')}".strip() or "Unknown driver"


def usable(lap, me):
    """A teammate's clean, full lap with telemetry we may see."""
    bad = ("missing", "incomplete", "discontinuity", "offtrack", "pitlane", "pitIn", "pitOut", "joker")
    mine = (lap.get("driver") or {}).get("id") == me.get("id")
    return (not mine and lap.get("clean") is not False and lap.get("canViewTelemetry") and lap.get("lapTime", 0) > 0
            and not any(lap.get(k) for k in bad))


def check_csv(data):
    rows = list(csv.reader(io.StringIO(data.decode("utf-8-sig"))))
    header = [c.strip() for c in rows[0]] if rows else []
    return len(rows) - 1, [c for c in NEEDED if c not in header]


def file_name(lap, track, car):
    def safe(s):
        return re.sub(r'[\\/:*?"<>|\x00-\x1f]', "_", s)
    return (f"Garage 61 - {safe(driver_of(lap))} - {safe(car['name'])} - {safe(name_of(track))} - "
            f"{lap_time(lap['lapTime'])} - {safe(lap['id'])}.csv")


def main():
    api = Api(log_in())
    me = api.get("me", "Reading your account")
    permissions = me.get("apiPermissions") or []
    print(f"Plan: {me.get('subscriptionPlan') or '?'}. Permissions: {', '.join(permissions) or 'none'}")
    if SCOPE not in permissions:
        raise Problem("The login has no driving data permission. Garage 61 may not have approved it yet.")

    teams = me.get("teams") or api.items("teams", "Reading your teams")
    if not teams:
        raise Problem("Your account isn't in any team.")
    print("\nYour teams:")
    picked = None
    while picked is None:
        picked = pick([t["name"] for t in teams])
    team = teams[picked]

    iracing = lambda items: [i for i in items if (i.get("platform") or "iracing").lower() == "iracing"]
    print()
    track = choose("Track", iracing(api.items("tracks", "Reading the tracks")))
    car = choose("Car", iracing(api.items("cars", "Reading the cars")))

    best = []
    for setup, label in SETUPS.items():
        laps = api.items("laps", "Searching laps", tracks=track["id"], cars=car["id"], teams=team["slug"],
                         age=-1, sessionSetupTypes=setup, lapTypes=1, group="driver", limit=1000)
        good = sorted((lap for lap in laps if usable(lap, me)), key=lambda lap: lap["lapTime"])
        hidden = sum(not lap.get("canViewTelemetry") for lap in laps)
        print(f"\n{label.capitalize()} setup, this season: {len(laps)} drivers with a lap, {len(good)} usable, "
              f"{hidden} with hidden telemetry")
        for lap in good[:5]:
            print(f"  {lap_time(lap['lapTime'])}  {driver_of(lap)}  ({(lap.get('season') or {}).get('shortName', '?')})")
        best += good[:3]

    if not best:
        raise Problem("No usable teammate lap for that track and car. Try a combination the team drives this season.")
    print()
    for lap in sorted(best, key=lambda lap: lap["lapTime"]):
        try:
            data = api.raw(f"laps/{urllib.parse.quote(lap['id'], safe='')}/csv", "Downloading the lap")
        except Problem as e:
            print(f"  {driver_of(lap)} {lap_time(lap['lapTime'])}: {e}")
            continue
        count, missing = check_csv(data)
        path = DOWNLOADS / file_name(lap, track, car)
        path.write_bytes(data)
        print(f"Downloaded {driver_of(lap)}'s {lap_time(lap['lapTime'])}: {count} rows, "
              + (f"MISSING columns {', '.join(missing)}" if missing else "all the columns Telementor needs"))
        print(f"Saved as {path}")
        return
    raise Problem("None of the laps could be downloaded.")


if __name__ == "__main__":
    try:
        main()
    except Problem as e:
        raise SystemExit(f"\n{e}")
    except (KeyboardInterrupt, EOFError):
        raise SystemExit("\nStopped.")
