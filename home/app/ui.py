"""Server-rendered status UI (port 8001). No auth here: the house reverse proxy requires a client certificate."""
import json
from datetime import date, datetime, timedelta, timezone
from pathlib import Path

from fastapi import FastAPI, Form, HTTPException, Request
from fastapi.responses import RedirectResponse
from .db import COMMANDS
from . import timeline
from fastapi.templating import Jinja2Templates

# USD per million tokens (Opus 5.5).
RATES = {"input": 4.0, "cacheRead": 0.20, "cacheWrite": 5.0, "output": 20.0}

TEMPLATES = Jinja2Templates(directory=str(Path(__file__).resolve().parent.parent / "templates"))


def parse_iso(s):
    if not s:
        return None
    try:
        return datetime.fromisoformat(str(s).replace("Z", "+00:00"))
    except ValueError:
        return None


def relative(s, now=None) -> str:
    t = parse_iso(s)
    if not t:
        return "never"
    secs = int(((now or datetime.now(timezone.utc)) - t).total_seconds())
    if secs < 0:
        return "just now"
    if secs < 90:
        return f"{secs}s ago"
    if secs < 5400:
        return f"{round(secs / 60)} min ago"
    if secs < 172800:
        return f"{round(secs / 3600)} h ago"
    return f"{secs // 86400} d ago"


def duration(secs) -> str:
    if not isinstance(secs, (int, float)):
        return "-"
    secs = int(secs)
    d, rem = divmod(secs, 86400)
    h, rem = divmod(rem, 3600)
    m = rem // 60
    return (f"{d}d " if d else "") + (f"{h}h " if d or h else "") + f"{m}m"


def cost(usage) -> float | None:
    if not usage:
        return None
    return sum((usage.get(k) or 0) * r for k, r in RATES.items()) / 1_000_000


def clip(s, n: int) -> str:
    s = str(s or "").replace("\n", " ")
    return s if len(s) <= n else s[:n] + "…"


def tool_line(call: dict) -> str:
    """`name(inputPrefix) → resultPrefix` for one record toolCalls entry."""
    return f"{call.get('name', '?')}({clip(call.get('input'), 80)}) → {clip(call.get('resultPrefix'), 80)}"


def missing_feature_request(call: dict) -> str:
    """The request text of a report_missing_feature call; input is a JSON string, parsed leniently (falls back to the raw text)."""
    raw = call.get("input")
    try:
        data = json.loads(raw) if isinstance(raw, str) else raw
    except ValueError:
        return str(raw or "")
    if isinstance(data, dict):
        for k in ("request", "feature", "description", "text", "summary"):
            if isinstance(data.get(k), str):
                return data[k]
        strings = [v for v in data.values() if isinstance(v, str)]
        return " ".join(strings) if strings else str(raw)
    return data if isinstance(data, str) else str(raw or "")


def phone_view(p) -> dict:
    err = json.loads(p["last_error_json"]) if p["last_error_json"] else None
    # The phone's last error is sticky (kept until a newer one replaces it): say how old it is, and call it
    # recovered once a heartbeat has arrived after it, so a blip from hours ago does not read as a live fault.
    err_at = parse_iso(err.get("at")) if err else None
    seen_at = parse_iso(p["last_seen_at"])
    recovered = bool(err_at and seen_at and seen_at > err_at)
    return {"row": p, "seen": relative(p["last_seen_at"]), "error": err,
            "error_age": relative(err.get("at")) if err else None, "error_recovered": recovered,
            "battery": None if p["battery_level"] is None else f"{p['battery_level']}%{', charging' if p['charging'] else ''}"}


def link_view(c):
    """The PC's last reported link record with the token masked."""
    if not c["link_json"]:
        return None
    link = json.loads(c["link_json"])
    token = str(link.get("token") or "")
    return {"addresses": ", ".join(map(str, link.get("addresses") or [])), "port": link.get("port"),
            "cert": link.get("certSha256"), "token": token[:4] + "…" if token else "-"}


def create_ui_app(db) -> FastAPI:
    app = FastAPI(title="Shamash home UI", docs_url=None, redoc_url=None, openapi_url=None)

    @app.get("/")
    def index(request: Request):
        show_test = request.query_params.get("test") == "1"
        clients = []
        for c in db.list_clients(show_test):
            hbs = db.recent_heartbeats(c["id"], 20)
            last = hbs[0]["data"] if hbs else {}
            usage = last.get("usageToday")
            clients.append({
                "row": c, "last": last, "usage": usage, "cost": cost(usage), "heartbeats": hbs,
                "seen": relative(c["last_seen_at"]), "uptime": duration(last.get("uptimeSeconds")),
                "last_turn": relative(last.get("lastTurnAt")),
                "phones": [phone_view(p) for p in db.phones_of(c["id"])],
            })
        desired, hold = db.steering()
        return TEMPLATES.TemplateResponse(request, "index.html", {
            "clients": clients, "desired": desired or "", "hold": hold, "relative": relative,
            "duration": duration, "cost": cost, "rates": RATES,
            "show_test": show_test, "hidden_test": 0 if show_test else len(db.test_client_ids()),
        })

    def client_or_404(cid: str):
        c = db.get_client(cid)
        if c is None:
            raise HTTPException(404, "no such client")
        return c

    @app.get("/clients/{cid}")
    def client_page(request: Request, cid: str):
        c = client_or_404(cid)
        return TEMPLATES.TemplateResponse(request, "client.html", {
            "c": c, "control": db.control(cid), "turns": db.recent_turns(cid, 50), "tool_line": tool_line,
            "commands": COMMANDS, "key_hint": ((db.recent_heartbeats(cid, 1) or [{"data": {}}])[0]["data"].get("machine") or {}).get("anthropicKeyHint"), "phones": [phone_view(p) for p in db.phones_of(cid)],
            "pairing": db.outstanding_pairing(cid), "link": link_view(c),
            "phone_updates": {p["id"]: (db.recent_phone_heartbeats(p["id"], 1) or [{"data": {}}])[0]["data"].get("update")
                              for p in db.phones_of(cid)},
        })

    @app.get("/status.json")
    def status_json(request: Request):
        show_test = request.query_params.get("test") == "1"
        now = datetime.now(timezone.utc)
        today = datetime.now(timeline.TZ).date()
        start, end = timeline.day_bounds(today)

        def iso(minute: int) -> str:
            local = datetime.combine(today, datetime.min.time(), tzinfo=timeline.TZ) + timedelta(minutes=minute)
            return local.astimezone(timezone.utc).strftime(timeline.FMT)

        def hm(s: str) -> int:
            return int(s[:2]) * 60 + int(s[3:])

        pcs = []
        for c in db.list_clients(show_test):
            if c["revoked"]:
                continue
            hbs = db.recent_heartbeats(c["id"], 1)
            last = hbs[0]["data"] if hbs else {}
            sample = db.latest_sample(c["id"]) or {}
            phones = [p for p in db.phones_of(c["id"]) if not p["revoked_at"]]
            t = timeline.build(db.samples_between(c["id"], start, end),
                               [(p["name"], db.samples_between(p["id"], start, end)) for p in phones[:1]], today)
            tp = t["phones"][0] if t["phones"] else None
            phone_out = []
            for p in phones:
                ps = db.latest_sample(p["id"]) or {}
                phb = db.recent_phone_heartbeats(p["id"], 1)
                phone_out.append({
                    "id": p["id"], "name": p["name"], "lastSeenAt": p["last_seen_at"], "version": p["version"],
                    "battery": p["battery_level"], "charging": None if p["charging"] is None else bool(p["charging"]),
                    "update": phb[0]["data"].get("update") if phb else None,
                    "lastError": json.loads(p["last_error_json"]) if p["last_error_json"] else None,
                    "lastSampleAt": ps.get("at"), "pc": ps.get("pc"), "screen": ps.get("screen"),
                    "charge": ps.get("charge")})
            pcs.append({
                "id": c["id"], "name": c["name"], "lastSeenAt": c["last_seen_at"],
                "version": last.get("version") or c["last_version"], "health": last.get("health"),
                "update": last.get("update"), "uptimeSeconds": last.get("uptimeSeconds"),
                "lastError": last.get("lastError"), "lastTurnAt": last.get("lastTurnAt"),
                "turnsToday": last.get("turnsToday"), "costToday": cost(last.get("usageToday")),
                "lastSampleAt": sample.get("at"), "linkListening": sample.get("linkListening"),
                "phoneListeners": sample.get("listeners"),
                "uncleanExitsToday": db.count_logs_starting(c["id"], start, end, "service: previous run"),
                "today": {
                    "pcAwakeMin": tp["summary"]["pc_awake"] if tp else len(t["pc_raw"]),
                    "phoneUpMin": tp["summary"]["phone_up"] if tp else 0,
                    "linkedMin": tp["summary"]["both_linked"] if tp else 0,
                    "disconnectAwakeMin": tp["summary"]["disconnected"] if tp else 0,
                    "disconnects": [{"start": iso(hm(d["start"])), "end": iso(hm(d["end"])), "minutes": d["minutes"],
                                     "pcError": d["error"]} for d in tp["disconnects"]] if tp else []},
                "phones": phone_out})
        return {"serverTime": now.strftime(timeline.FMT), "pcs": pcs}

    @app.get("/timeline/{cid}")
    def timeline_page(request: Request, cid: str, day: str = ""):
        c = client_or_404(cid)
        today = datetime.now(timeline.TZ).date()
        try:
            d = date.fromisoformat(day) if day else today
        except ValueError:
            raise HTTPException(400, "day must be YYYY-MM-DD")
        start, end = timeline.day_bounds(d)
        phones = [p for p in db.phones_of(cid) if not p["revoked_at"]]
        t = timeline.build(db.samples_between(cid, start, end),
                           [(p["name"], db.samples_between(p["id"], start, end)) for p in phones], d)
        raw = {"pc": t["pc_raw"], "phones": [p["raw"] for p in t["phones"]]}
        return TEMPLATES.TemplateResponse(request, "timeline.html", {
            "c": c, "t": t, "day": d.isoformat(), "prev": (d - timedelta(days=1)).isoformat(),
            "next": (d + timedelta(days=1)).isoformat(), "raw": raw,
            "hours": range(24)})

    @app.get("/clients/{cid}/turns/{turn_id}")
    def turn_page(request: Request, cid: str, turn_id: str):
        c = client_or_404(cid)
        t = db.get_turn(cid, turn_id)
        if t is None:
            raise HTTPException(404, "no such turn")
        return TEMPLATES.TemplateResponse(request, "turn.html", {
            "c": c, "t": t, "full": json.dumps(t["record"], ensure_ascii=False, indent=2), "tool_line": tool_line})

    @app.get("/clients/{cid}/logs")
    def logs_page(request: Request, cid: str, level: str = ""):
        c = client_or_404(cid)
        return TEMPLATES.TemplateResponse(request, "logs.html", {
            "c": c, "lines": db.recent_logs(cid, 300, level or None), "levels": db.log_levels(cid), "level": level})

    @app.get("/missing-features")
    def missing_features(request: Request):
        show_test = request.query_params.get("test") == "1"
        names = {c["id"]: c["name"] for c in db.list_clients()}
        hidden = set() if show_test else db.test_client_ids()
        rows = []
        for t in db.turns_mentioning("report_missing_feature"):
            if t["clientId"] in hidden:
                continue
            for call in t["record"].get("toolCalls") or []:
                if isinstance(call, dict) and call.get("name") == "report_missing_feature":
                    rows.append({"client": names.get(t["clientId"], t["clientId"]), "clientId": t["clientId"],
                                 "turnId": t["turnId"], "time": t["time"], "request": missing_feature_request(call),
                                 "transcript": t["record"].get("transcript")})
        return TEMPLATES.TemplateResponse(request, "missing.html", {
            "rows": rows, "show_test": show_test, "hidden_test": len(hidden)})

    @app.post("/clients/{cid}/control")
    def control(cid: str, desiredVersion: str = Form(""), hold: str = Form("")):
        client_or_404(cid)
        db.set_control(cid, bool(hold), desiredVersion.strip() or None)
        return RedirectResponse(f"/clients/{cid}", status_code=303)

    @app.post("/clients/{cid}/command")
    def command(cid: str, command: str = Form(...)):
        client_or_404(cid)
        if command not in COMMANDS:
            raise HTTPException(400, "unknown command")
        db.queue_command(cid, command)
        return RedirectResponse(f"/clients/{cid}", status_code=303)

    @app.post("/clients/{cid}/anthropic-key")
    def anthropic_key(cid: str, key: str = Form("")):
        client_or_404(cid)
        key = key.strip()
        if not key.startswith("sk-ant-") or any(ch.isspace() for ch in key):
            raise HTTPException(400, "not an Anthropic API key (must start with sk-ant-, no spaces)")
        db.queue_command(cid, "set_anthropic_key", {"key": key})
        return RedirectResponse(f"/clients/{cid}", status_code=303)

    @app.post("/clients/{cid}/test")
    def mark_test(cid: str, test: str = Form("")):
        client_or_404(cid)
        db.set_test(cid, test == "1")
        return RedirectResponse(f"/clients/{cid}", status_code=303)

    @app.post("/clients/{cid}/revoke")
    def revoke(cid: str):
        db.revoke(cid)
        return RedirectResponse("/", status_code=303)

    @app.post("/phones/{pid}/revoke")
    def revoke_phone(pid: str):
        p = db.get_phone(pid)
        if p is None:
            raise HTTPException(404, "no such phone")
        db.revoke_phone(pid)
        return RedirectResponse(f"/clients/{p['pc_client_id']}", status_code=303)

    @app.post("/settings")
    def settings(desiredVersion: str = Form(""), hold: str = Form("")):
        db.set_setting("desiredVersion", desiredVersion.strip() or None)
        db.set_setting("hold", "1" if hold else "0")
        return RedirectResponse("/", status_code=303)

    return app
