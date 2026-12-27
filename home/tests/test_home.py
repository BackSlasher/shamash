import base64
import json
import sqlite3
import time

import pytest
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from fastapi.testclient import TestClient

from app.auth import signed_message
from app.db import Database
from app.main import create_api_app
from app.ui import create_ui_app

TOKEN = "tok"


def new_key():
    k = ec.generate_private_key(ec.SECP256R1())
    pem = k.public_key().public_bytes(serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo).decode()
    return k, pem


@pytest.fixture
def env(tmp_path):
    db = Database(str(tmp_path / "t.db"))
    return db, TestClient(create_api_app(db, TOKEN)), TestClient(create_ui_app(db))


def register(api, pem, name="pc", token=TOKEN):
    return api.post("/api/register", json={"enrolToken": token, "publicKeyPem": pem, "name": name, "version": "1"})


def signed(api, cid, key, body, ts=None, path="/api/heartbeat"):
    ts = str(int(time.time()) if ts is None else ts)
    sig = base64.b64encode(key.sign(signed_message(ts, body), ec.ECDSA(hashes.SHA256()))).decode()
    return api.post(path, content=body, headers={
        "X-Shamash-Client": cid, "X-Shamash-Timestamp": ts, "X-Shamash-Signature": sig,
        "Content-Type": "application/json"})


def test_health(env):
    assert env[1].get("/api/health").json() == {"ok": True}


def test_register(env):
    _, api, _ = env
    k, pem = new_key()
    assert register(api, pem, token="bad").status_code == 403
    a = register(api, pem)
    assert a.status_code == 200
    assert register(api, pem).json() == a.json()
    _, pem2 = new_key()
    assert register(api, pem2).json()["clientId"] != a.json()["clientId"]


def test_heartbeat_ok_and_steering(env):
    db, api, _ = env
    k, pem = new_key()
    cid = register(api, pem).json()["clientId"]
    db.set_setting("desiredVersion", "0.2.0")
    db.set_setting("hold", "1")
    body = json.dumps({"version": "0.1.21", "health": "idle", "turnsToday": 3}).encode()
    r = signed(api, cid, k, body)
    assert r.status_code == 200
    assert r.json()["desiredVersion"] == "0.2.0" and r.json()["hold"] is True and r.json()["commands"] == []
    assert db.recent_heartbeats(cid)[0]["data"]["turnsToday"] == 3
    assert db.get_client(cid)["last_version"] == "0.1.21"


def test_heartbeat_rejections(env):
    db, api, _ = env
    k, pem = new_key()
    cid = register(api, pem).json()["clientId"]
    body = b"{}"
    other, _ = new_key()
    r = signed(api, cid, other, body)
    assert (r.status_code, r.json()) == (401, {"error": "bad signature"})
    r = signed(api, cid, k, body, ts=int(time.time()) - 400)
    assert r.status_code == 401 and r.json()["error"] == "stale timestamp"
    assert abs(r.json()["serverUnix"] - time.time()) < 5 and r.json()["serverTime"].endswith("Z")
    r = signed(api, "c_nope", k, body)
    assert (r.status_code, r.json()) == (401, {"error": "unknown client"})
    assert signed(api, cid, k, body).status_code == 200
    db.revoke(cid)
    r = signed(api, cid, k, body)
    assert (r.status_code, r.json()) == (401, {"error": "revoked"})


def test_stale_is_only_revealed_after_signature_check(env):
    _, api, _ = env
    k, pem = new_key()
    cid = register(api, pem).json()["clientId"]
    other, _ = new_key()
    r = signed(api, cid, other, b"{}", ts=int(time.time()) - 7200)
    assert r.json() == {"error": "bad signature"}


def test_ui_renders_client(env):
    db, api, ui = env
    k, pem = new_key()
    cid = register(api, pem, name="saba-pc").json()["clientId"]
    body = json.dumps({"version": "0.1.21", "health": "idle", "turnsToday": 2,
                       "usageToday": {"calls": 1, "input": 1000000, "cacheRead": 0, "cacheWrite": 0, "output": 0},
                       "phone": {"lastSeenAt": "2026-11-27T13:00:00Z", "battery": 71, "charging": True}}).encode()
    signed(api, cid, k, body)
    html = ui.get("/").text
    assert "saba-pc" in html and cid in html and "$4.00" in html and "71%" in html
    assert ui.post("/settings", data={"desiredVersion": "0.3", "hold": "1"}, follow_redirects=False).status_code == 303
    assert db.steering() == ("0.3", True)
    ui.post(f"/clients/{cid}/revoke", follow_redirects=False)
    assert db.get_client(cid)["revoked"] == 1


def test_retention(env):
    db, api, _ = env
    k, pem = new_key()
    cid = register(api, pem).json()["clientId"]
    db.add_heartbeat(cid, {"version": "x"}, at="2020-01-01T00:00:00Z")
    db.add_heartbeat(cid, {"version": "y"})
    assert db.cleanup(365) == 1
    assert len(db.recent_heartbeats(cid)) == 1
    assert db.get_client(cid) is not None


def turn(turn_id, time_="2026-11-27T13:07:30Z", transcript="מה השעה", tools=None):
    return {"turnId": turn_id, "time": time_, "record": {
        "transcript": transcript, "reply": "שלוש", "toolCalls": tools or [],
        "usage": {"calls": 1, "input": 10, "cacheWrite": 0, "cacheRead": 0, "output": 2}, "error": None}}


def post(api, cid, key, path, payload):
    return signed(api, cid, key, json.dumps(payload).encode(), path=path)


def enrolled(api, name="pc"):
    k, pem = new_key()
    return k, register(api, pem, name=name).json()["clientId"]


def test_turns_accepted_and_duplicates_ignored(env):
    db, api, _ = env
    k, cid = enrolled(api)
    r = post(api, cid, k, "/api/turns", {"turns": [turn("pclink-1"), turn("pclink-2")]})
    assert (r.status_code, r.json()) == (200, {"accepted": 2, "duplicates": 0})
    r = post(api, cid, k, "/api/turns", {"turns": [turn("pclink-2"), turn("pclink-3")]})
    assert r.json() == {"accepted": 1, "duplicates": 1}
    assert {t["turnId"] for t in db.recent_turns(cid)} == {"pclink-1", "pclink-2", "pclink-3"}
    assert db.get_turn(cid, "pclink-1")["record"]["transcript"] == "מה השעה"
    assert post(api, cid, k, "/api/turns", {"turns": [turn(f"t{i}") for i in range(201)]}).status_code == 400
    assert post(api, cid, k, "/api/turns", {"turns": [{"turnId": "x"}]}).status_code == 400


def test_logs_accepted(env):
    db, api, _ = env
    k, cid = enrolled(api)
    lines = [{"time": "2026-11-27T13:07:30.123+02:00", "level": "Warning", "message": "boom"},
             {"time": "2026-11-27T13:07:31Z", "level": "Information", "message": "turn: ok"}]
    assert post(api, cid, k, "/api/logs", {"lines": lines}).json() == {"accepted": 2}
    got = db.recent_logs(cid)
    assert [l["message"] for l in got] == ["turn: ok", "boom"]
    assert got[1]["time"] == "2026-11-27T11:07:30Z"
    assert [l["message"] for l in db.recent_logs(cid, level="warning")] == ["boom"]
    assert post(api, cid, k, "/api/logs", {"lines": [lines[0]] * 501}).status_code == 400


def test_new_endpoints_reject_bad_signature(env):
    _, api, _ = env
    k, cid = enrolled(api)
    other, _ = new_key()
    for path, payload in (("/api/turns", {"turns": []}), ("/api/logs", {"lines": []})):
        r = post(api, cid, other, path, payload)
        assert (r.status_code, r.json()) == (401, {"error": "bad signature"})
        assert post(api, cid, k, path, payload).status_code == 200


def test_retention_deletes_old_turns_and_logs(env):
    db, api, _ = env
    k, cid = enrolled(api)
    post(api, cid, k, "/api/turns", {"turns": [turn("old", "2020-01-01T00:00:00Z"), turn("new", "2099-01-01T00:00:00Z")]})
    post(api, cid, k, "/api/logs", {"lines": [
        {"time": "2020-01-01T00:00:00Z", "level": "Warning", "message": "old"},
        {"time": "2099-01-01T00:00:00Z", "level": "Warning", "message": "new"}]})
    assert db.cleanup(365) == 2
    assert [t["turnId"] for t in db.recent_turns(cid)] == ["new"]
    assert [l["message"] for l in db.recent_logs(cid)] == ["new"]


def test_heartbeat_delivers_command_once(env):
    db, api, ui = env
    k, cid = enrolled(api)
    assert ui.post(f"/clients/{cid}/command", data={"command": "check_update"}, follow_redirects=False).status_code == 303
    assert ui.post(f"/clients/{cid}/command", data={"command": "restart"}, follow_redirects=False).status_code == 303
    assert ui.post(f"/clients/{cid}/command", data={"command": "format_c"}, follow_redirects=False).status_code == 400
    assert ui.post(f"/clients/{cid}/control", data={"desiredVersion": "0.2.0", "hold": "1"},
                   follow_redirects=False).status_code == 303
    first = signed(api, cid, k, b"{}").json()
    assert [c["type"] for c in first["commands"]] == ["check_update", "restart"]
    assert first["hold"] is True and first["desiredVersion"] == "0.2.0"
    assert signed(api, cid, k, b"{}").json()["commands"] == []


def test_set_anthropic_key_command(env):
    db, api, ui = env
    k, cid = enrolled(api)
    secret = "sk-ant-api03-SECRETVALUE1234"
    for bad in ("", "   ", "sk-other-123", "sk-ant-a b", "sk-ant-a\nb"):
        assert ui.post(f"/clients/{cid}/anthropic-key", data={"key": bad}, follow_redirects=False).status_code == 400
    assert db.control(cid)["commands"] == []
    assert ui.post(f"/clients/{cid}/anthropic-key", data={"key": f"  {secret}  "}, follow_redirects=False).status_code == 303
    assert ui.post(f"/clients/{cid}/command", data={"command": "set_anthropic_key"}, follow_redirects=False).status_code == 400
    page = ui.get(f"/clients/{cid}").text
    assert "SECRETVALUE" not in page and "set_anthropic_key" in page
    first = signed(api, cid, k, json.dumps({"machine": {"anthropicKeyHint": "1234"}}).encode()).json()
    assert first["commands"] == [{"id": first["commands"][0]["id"], "type": "set_anthropic_key", "args": {"key": secret}}]
    assert signed(api, cid, k, json.dumps({"machine": {"anthropicKeyHint": "1234"}}).encode()).json()["commands"] == []
    assert secret not in json.dumps(db.control(cid))
    with db.lock:
        raw = db.conn.execute("SELECT pending_commands FROM client_control WHERE client_id=?", (cid,)).fetchone()[0]
        assert raw == "[]"
        assert "SECRETVALUE" not in "".join(str(r) for r in db.conn.iterdump())
    assert "1234" in ui.get(f"/clients/{cid}").text


def test_ui_pages_render(env):
    db, api, ui = env
    k, cid = enrolled(api, "saba-pc")
    tools = [{"name": "search", "input": '{"q":"x"}', "ms": 5, "resultChars": 3, "resultPrefix": "abc"}]
    post(api, cid, k, "/api/turns", {"turns": [turn("pclink-1", tools=tools)]})
    post(api, cid, k, "/api/logs", {"lines": [{"time": "2026-11-27T13:07:31Z", "level": "Warning", "message": "disk low"}]})
    page = ui.get(f"/clients/{cid}")
    assert page.status_code == 200 and "מה השעה" in page.text and 'search({&#34;q&#34;:&#34;x&#34;}) → abc' in page.text
    assert 'dir="auto"' in page.text and "Queue restart" in page.text
    assert "מה השעה" in ui.get(f"/clients/{cid}/turns/pclink-1").text
    assert ui.get(f"/clients/{cid}/turns/nope").status_code == 404
    logs = ui.get(f"/clients/{cid}/logs?level=Warning")
    assert logs.status_code == 200 and "disk low" in logs.text
    assert "disk low" not in ui.get(f"/clients/{cid}/logs?level=Information").text
    assert ui.get("/clients/c_nope").status_code == 404
    assert f"/clients/{cid}" in ui.get("/").text


def test_missing_features_page(env):
    db, api, ui = env
    k, cid = enrolled(api, "saba-pc")
    mf = [{"name": "report_missing_feature", "input": '{"request": "תזכורות לתרופות"}', "resultPrefix": "noted"}]
    broken = [{"name": "report_missing_feature", "input": "not json {", "resultPrefix": ""}]
    post(api, cid, k, "/api/turns", {"turns": [turn("a", tools=mf), turn("b", tools=broken), turn("c")]})
    html = ui.get("/missing-features").text
    assert "תזכורות לתרופות" in html and "not json {" in html and "saba-pc" in html
    assert html.count('class="turn"') == 2


# ---- phone pairing and PC address relay ----

LINK = {"addresses": ["192.168.1.50", "10.8.0.3"], "port": 8777, "certSha256": "ab" * 32, "token": "secrettoken123"}


def pair(api, pc_key, cid, name="Pixel 7 Pro"):
    code = signed(api, cid, pc_key, b"{}", path="/api/pairing").json()["code"]
    k, pem = new_key()
    r = api.post("/api/phones/register", json={"code": code, "publicKeyPem": pem, "name": name, "version": "0.1.26"})
    return k, pem, code, r


def get_signed(api, cid, key, path, ts=None):
    ts = str(int(time.time()) if ts is None else ts)
    sig = base64.b64encode(key.sign(signed_message(ts, b""), ec.ECDSA(hashes.SHA256()))).decode()
    return api.get(path, headers={"X-Shamash-Client": cid, "X-Shamash-Timestamp": ts, "X-Shamash-Signature": sig})


def test_pairing_code_issue_replace(env):
    db, api, _ = env
    k, cid = enrolled(api)
    a = signed(api, cid, k, b"{}", path="/api/pairing")
    assert a.status_code == 200
    code, exp = a.json()["code"], a.json()["expiresAt"]
    assert len(code) == 8 and set(code) <= set("ABCDEFGHJKLMNPQRSTUVWXYZ23456789") and exp.endswith("Z")
    b = signed(api, cid, k, b"{}", path="/api/pairing").json()["code"]
    pk, pem = new_key()
    body = {"publicKeyPem": pem, "name": "x", "version": "1"}
    assert api.post("/api/phones/register", json={**body, "code": code}).status_code == (403 if code != b else 200)
    assert api.post("/api/phones/register", json={**body, "code": b}).status_code == 200


def test_register_bad_expired_used(env):
    db, api, _ = env
    k, cid = enrolled(api, "saba-pc")
    pk, pem, code, r = pair(api, k, cid)
    assert r.status_code == 200 and r.json()["phoneId"].startswith("p_")
    assert r.json()["pcClientId"] == cid and r.json()["pcName"] == "saba-pc"
    _, pem2 = new_key()
    again = api.post("/api/phones/register", json={"code": code, "publicKeyPem": pem2, "name": "x", "version": "1"})
    assert (again.status_code, again.json()) == (403, {"error": "bad code"})
    assert api.post("/api/phones/register", json={"code": "NOPE2222", "publicKeyPem": pem2, "name": "x"}).status_code == 403
    c2 = signed(api, cid, k, b"{}", path="/api/pairing").json()["code"]
    db.conn.execute("UPDATE pairings SET expires_at='2020-01-01T00:00:00Z' WHERE code=?", (c2,))
    assert api.post("/api/phones/register", json={"code": c2, "publicKeyPem": pem2, "name": "x"}).status_code == 403


def test_reregister_same_key_rebinds(env):
    db, api, _ = env
    k1, c1 = enrolled(api, "pc1")
    k2, c2 = enrolled(api, "pc2")
    pk, pem, _, r = pair(api, k1, c1)
    pid = r.json()["phoneId"]
    db.revoke_phone(pid)
    code = signed(api, c2, k2, b"{}", path="/api/pairing").json()["code"]
    r2 = api.post("/api/phones/register", json={"code": code, "publicKeyPem": pem, "name": "p", "version": "2"})
    assert r2.json() == {"phoneId": pid, "pcClientId": c2, "pcName": "pc2"}
    assert db.get_phone(pid)["revoked_at"] is None
    assert get_signed(api, pid, pk, "/api/phones/me/pc").json()["pcClientId"] == c2


def test_phone_gets_link(env):
    db, api, _ = env
    k, cid = enrolled(api, "saba-pc")
    pk, _, _, r = pair(api, k, cid)
    pid = r.json()["phoneId"]
    got = get_signed(api, pid, pk, "/api/phones/me/pc")
    assert got.status_code == 200 and got.json()["link"] is None and got.json()["pcName"] == "saba-pc"
    assert got.json()["pcLastSeenAt"] is None
    assert db.get_phone(pid)["last_seen_at"] is not None
    assert post(api, cid, k, "/api/heartbeat", {"version": "1", "link": LINK}).status_code == 200
    assert post(api, cid, k, "/api/heartbeat", {"version": "1"}).status_code == 200  # no link: kept
    got = get_signed(api, pid, pk, "/api/phones/me/pc").json()
    assert got["link"] == LINK and got["pcLastSeenAt"] is not None
    bad = get_signed(api, pid, pk, "/api/phones/me/pc", ts=int(time.time()) - 400)
    assert bad.status_code == 401 and bad.json()["error"] == "stale timestamp" and "serverUnix" in bad.json()


def test_malformed_link_rejected(env):
    db, api, _ = env
    k, cid = enrolled(api)
    for bad in ({**LINK, "addresses": ["1.1.1.1"] * 17}, {**LINK, "port": "80"}, {**LINK, "certSha256": "ab"},
                {**LINK, "token": "x" * 201}, {**LINK, "addresses": [1]}, "str", {}):
        assert post(api, cid, k, "/api/heartbeat", {"version": "9", "link": bad}).status_code == 400
    assert db.recent_heartbeats(cid) == [] and db.get_client(cid)["link_json"] is None


def test_kind_cross_use_403(env):
    db, api, _ = env
    k, cid = enrolled(api)
    pk, _, _, r = pair(api, k, cid)
    pid = r.json()["phoneId"]
    for path in ("/api/heartbeat", "/api/turns", "/api/logs", "/api/pairing"):
        assert post(api, pid, pk, path, {"turns": [], "lines": []}).status_code == 403
    assert get_signed(api, cid, k, "/api/phones/me/pc").status_code == 403
    assert post(api, cid, k, "/api/phones/heartbeat", {}).status_code == 403


def test_phone_heartbeat_and_ui(env):
    db, api, ui = env
    k, cid = enrolled(api, "saba-pc")
    pk, _, code, r = pair(api, k, cid)
    pid = r.json()["phoneId"]
    hb = {"version": "0.1.27", "uptimeSeconds": 123, "battery": {"level": 71, "charging": True},
          "lastError": {"at": "2026-11-28T10:00:00Z", "stage": "link", "message": "pc unreachable"}}
    r = post(api, pid, pk, "/api/phones/heartbeat", hb)
    assert r.status_code == 200 and r.json()["serverTime"].endswith("Z")
    ph = db.get_phone(pid)
    assert (ph["version"], ph["battery_level"], ph["charging"], ph["uptime_seconds"]) == ("0.1.27", 71, 1, 123)
    assert post(api, pid, pk, "/api/phones/heartbeat", {"battery": {"level": "x"}}).status_code == 400
    post(api, cid, k, "/api/heartbeat", {"version": "1", "link": LINK})
    signed(api, cid, k, b"{}", path="/api/pairing")
    page = ui.get(f"/clients/{cid}").text
    assert "Pixel 7 Pro" in page and "71%, charging" in page and "pc unreachable" in page
    # The error (2026-11-28) is older than this heartbeat: shown aged and greyed as recovered, on its own line.
    assert 'class="old">last error' in page and "(recovered: heartbeats since)" in page
    assert "charging\n<div" in page or "charging\r\n<div" in page or "charging</" not in page
    fresh = {**hb, "lastError": {"at": "2999-01-01T00:00:00Z", "stage": "home", "message": "still failing"}}
    post(api, pid, pk, "/api/phones/heartbeat", fresh)
    page = ui.get(f"/clients/{cid}").text
    assert 'class="err">last error' in page and "still failing" in page and "recovered" not in page
    assert "192.168.1.50, 10.8.0.3" in page and "secr…" in page and "secrettoken123" not in page and "ab" * 32 in page
    assert "Pairing code" in page
    assert "71%, charging" in ui.get("/").text
    assert ui.post(f"/phones/{pid}/revoke", follow_redirects=False).status_code == 303
    r = get_signed(api, pid, pk, "/api/phones/me/pc")
    assert (r.status_code, r.json()) == (401, {"error": "revoked"})
    assert ui.post("/phones/p_nope/revoke", follow_redirects=False).status_code == 404


def test_revoked_pc_gives_410_and_cleanup_ok(env):
    db, api, _ = env
    k, cid = enrolled(api)
    pk, _, _, r = pair(api, k, cid)
    db.revoke(cid)
    r = get_signed(api, r.json()["phoneId"], pk, "/api/phones/me/pc")
    assert (r.status_code, r.json()) == (410, {"error": "pc revoked"})
    db.cleanup(365)


def test_migration_idempotent(tmp_path):
    p = str(tmp_path / "m.db")
    Database(p)
    db = Database(p)
    assert db.conn.execute("SELECT count(*) FROM phones").fetchone()[0] == 0


# ---- test machines ----

def register_test(api, name, test=True):
    k, pem = new_key()
    body = {"enrolToken": TOKEN, "publicKeyPem": pem, "name": name, "version": "1"}
    if test is not None:
        body["test"] = test
    return k, api.post("/api/register", json=body).json()["clientId"]


def test_register_test_hidden_from_index_and_missing(env):
    db, api, ui = env
    k, cid = register_test(api, "vm-pc")
    rk, rid = register_test(api, "saba-pc", test=None)
    assert db.get_client(cid)["is_test"] == 1 and db.get_client(rid)["is_test"] == 0
    mf = [{"name": "report_missing_feature", "input": '{"request": "only-from-vm"}', "resultPrefix": "noted"}]
    post(api, cid, k, "/api/turns", {"turns": [turn("t1", tools=mf)]})
    index = ui.get("/").text
    assert "vm-pc" not in index and "saba-pc" in index and "1 test machine hidden" in index
    assert "only-from-vm" not in ui.get("/missing-features").text
    assert "/?test=1" in index
    shown = ui.get("/?test=1").text
    assert "vm-pc" in shown and "saba-pc" in shown and "Showing test machines" in shown
    assert "only-from-vm" in ui.get("/missing-features?test=1").text
    page = ui.get(f"/clients/{cid}")  # reachable by URL, with the badge and the unmark button
    assert page.status_code == 200 and "test machine</span>" in page.text and "Unmark test machine" in page.text
    assert "Mark as test machine" in ui.get(f"/clients/{rid}").text
    assert ui.get(f"/clients/{cid}/turns/t1").status_code == 200
    assert api.post("/api/register", json={"enrolToken": TOKEN, "publicKeyPem": new_key()[1], "test": "yes"}).status_code == 400


def test_heartbeat_test_flips_but_never_clears(env):
    db, api, ui = env
    k, cid = register_test(api, "late-vm", test=None)
    assert "late-vm" in ui.get("/").text
    assert post(api, cid, k, "/api/heartbeat", {"version": "1", "test": "yes"}).status_code == 400
    assert post(api, cid, k, "/api/heartbeat", {"version": "1", "test": True}).status_code == 200
    assert db.get_client(cid)["is_test"] == 1 and "late-vm" not in ui.get("/").text
    post(api, cid, k, "/api/heartbeat", {"version": "1", "test": False})
    post(api, cid, k, "/api/heartbeat", {"version": "1"})
    assert db.get_client(cid)["is_test"] == 1


def test_ui_mark_and_unmark_test(env):
    db, api, ui = env
    k, cid = register_test(api, "pc-x", test=None)
    r = ui.post(f"/clients/{cid}/test", data={"test": "1"}, follow_redirects=False)
    assert r.status_code == 303 and r.headers["location"] == f"/clients/{cid}"
    assert db.get_client(cid)["is_test"] == 1 and "pc-x" not in ui.get("/").text
    ui.post(f"/clients/{cid}/test", data={"test": "0"})
    assert db.get_client(cid)["is_test"] == 0 and "pc-x" in ui.get("/").text
    assert ui.post("/clients/c_nope/test", data={"test": "1"}).status_code == 404


def test_phone_follows_its_test_pc(env):
    db, api, ui = env
    k, cid = register_test(api, "vm-pc")
    pk, _, _, r = pair(api, k, cid, name="VM phone")
    assert r.status_code == 200
    assert "VM phone" not in ui.get("/").text and "VM phone" in ui.get("/?test=1").text
    ui.post(f"/clients/{cid}/test", data={"test": "0"})
    assert "VM phone" in ui.get("/").text


def test_existing_db_gains_is_test_column(tmp_path):
    p = str(tmp_path / "old.db")
    c = sqlite3.connect(p)
    from app.db import MIGRATIONS
    for sql in MIGRATIONS:
        c.executescript(sql)
    c.execute("PRAGMA user_version = %d" % len(MIGRATIONS))
    c.execute("INSERT INTO clients (id, name, public_key_pem, created_at) VALUES ('c_old','old','pem','2026-01-01T00:00:00Z')")
    c.commit(); c.close()
    db = Database(p)
    assert db.get_client("c_old")["is_test"] == 0
    Database(p)  # second start is a no-op


# ---- status samples, phone heartbeat history, timeline ----

def pc_sample(at, listening=True, listeners=1):
    return {"at": at, "v": "0.1.42", "health": "idle", "linkListening": listening, "addresses": ["10.0.0.4"],
            "listeners": listeners, "homeOk": True}


def phone_sample(at, pc="up", err=None, screen="idle", charging=False, charge=None):
    return {"at": at, "v": "0.1.42", "pc": pc, "pcError": err, "wifi": {"connected": True, "ssid": "home", "ip": "10.0.0.7"},
            "screen": screen, "battery": 50, "charging": charging, "homeOk": True,
            **({"charge": charge} if charge else {})}


def minutes(first_utc_hour, first_min, n, make):
    """n consecutive one-minute samples on 2026-12-17 starting at the given UTC time."""
    out = []
    for i in range(n):
        total = first_utc_hour * 60 + first_min + i
        out.append(make(f"2026-12-17T{total // 60:02d}:{total % 60:02d}:00Z"))
    return out


def test_samples_endpoint(env):
    db, api, _ = env
    k, cid = enrolled(api)
    pk, _, _, r = pair(api, k, cid)
    pid = r.json()["phoneId"]
    batch = {"samples": [pc_sample("2026-12-17T10:00:00Z"), pc_sample("2026-12-17T10:01:00Z")]}
    assert post(api, cid, k, "/api/samples", batch).json() == {"accepted": 2, "duplicates": 0}
    again = {"samples": batch["samples"] + [pc_sample("2026-12-17T10:02:00Z")]}
    assert post(api, cid, k, "/api/samples", again).json() == {"accepted": 1, "duplicates": 2}
    assert post(api, pid, pk, "/api/samples", {"samples": [phone_sample("2026-12-17T10:00:00Z")]}).json() == \
        {"accepted": 1, "duplicates": 0}  # same `at` under another device is not a duplicate
    assert post(api, cid, k, "/api/samples", {"samples": []}).json() == {"accepted": 0, "duplicates": 0}
    for bad in ({}, {"samples": "x"}, {"samples": [1]}, {"samples": [{"v": 1}]}, {"samples": [{"at": 5}]},
                {"samples": [pc_sample(f"2026-12-17T10:00:{i % 60:02d}Z") for i in range(501)]}):
        assert post(api, cid, k, "/api/samples", bad).status_code == 400
    assert signed(api, cid, k, b"[]", path="/api/samples").status_code == 400
    assert signed(api, cid, k, b"nope", path="/api/samples").status_code == 400
    assert post(api, cid, k, "/api/samples", {"samples": [pc_sample(f"2026-12-17T11:{i // 60:02d}:{i % 60:02d}Z")
                                                         for i in range(500)]}).json()["accepted"] == 500
    r = post(api, "c_nope", k, "/api/samples", batch)
    assert (r.status_code, r.json()) == (401, {"error": "unknown client"})
    other, _ = new_key()
    assert post(api, cid, other, "/api/samples", batch).status_code == 401
    db.revoke_phone(pid)
    r = post(api, pid, pk, "/api/samples", batch)
    assert (r.status_code, r.json()) == (401, {"error": "revoked"})
    db.revoke(cid)
    assert post(api, cid, k, "/api/samples", batch).json() == {"error": "revoked"}


def test_sample_retention_is_separate(env):
    db, api, _ = env
    k, cid = enrolled(api)
    old_hb = "2020-01-01T00:00:00Z"
    from datetime import datetime, timedelta, timezone
    def ago(days):
        return (datetime.now(timezone.utc) - timedelta(days=days)).strftime("%Y-%m-%dT%H:%M:%SZ")
    post(api, cid, k, "/api/samples", {"samples": [pc_sample(ago(40)), pc_sample(ago(10))]})
    db.add_heartbeat(cid, {"version": "40d"}, at=ago(40))
    assert db.cleanup(365) == 1  # the 40-day-old sample goes (35 d), the heartbeat stays (365 d)
    assert [s["at"] for s in db.samples_between(cid, "2000", "3000")] == [ago(10)]
    assert len(db.recent_heartbeats(cid)) == 1
    assert db.cleanup(30, 400) == 1  # heartbeat now older than 30 d, sample of 10 d kept under 400 d
    assert len(db.samples_between(cid, "2000", "3000")) == 1


def test_phone_heartbeat_history_keeps_update(env):
    db, api, ui = env
    k, cid = enrolled(api)
    pk, _, _, r = pair(api, k, cid)
    pid = r.json()["phoneId"]
    post(api, pid, pk, "/api/phones/heartbeat", {"version": "0.1.42", "uptimeSeconds": 5, "update": "downloaded 0.1.43"})
    post(api, pid, pk, "/api/phones/heartbeat", {"version": "0.1.42", "uptimeSeconds": 9, "update": "idle"})
    hist = db.recent_phone_heartbeats(pid)
    assert [h["data"]["update"] for h in hist] == ["idle", "downloaded 0.1.43"]
    assert hist[0]["data"]["uptimeSeconds"] == 9 and hist[0]["at"].endswith("Z")
    assert db.get_phone(pid)["uptime_seconds"] == 9  # latest-value columns still updated
    assert "update: idle" in ui.get(f"/clients/{cid}").text
    db.conn.execute("UPDATE phone_heartbeats SET at='2020-01-01T00:00:00Z' WHERE json LIKE '%downloaded%'")
    assert db.cleanup(365) == 1
    assert len(db.recent_phone_heartbeats(pid)) == 1


def test_timeline_timezone_bucketing():
    from datetime import date
    from app import timeline
    s = [{"at": "2026-12-17T22:30:00Z"}]
    assert timeline.bucket(s, date(2026, 12, 18)) == {30: s[0]}  # 00:30 Jerusalem (UTC+2)
    assert timeline.bucket(s, date(2026, 12, 17)) == {}
    assert timeline.day_bounds(date(2026, 12, 18)) == ("2026-12-17T22:00:00Z", "2026-12-18T22:00:00Z")


def test_timeline_page(env):
    db, api, ui = env
    k, cid = enrolled(api)
    pk, _, _, r = pair(api, k, cid)
    pid = r.json()["phoneId"]
    # 2026-12-18 in Jerusalem = 2026-12-17T22:00Z onward. PC awake 60 min from 00:00 local, listening throughout.
    post(api, cid, k, "/api/samples", {"samples": minutes(22, 0, 60, pc_sample)})
    # Phone: up for 10 min, down for 7 min (pcError), up 3, down 2 (too short), then 38 up. No sample after minute 60.
    phone = []
    for i, m in enumerate(minutes(22, 0, 60, lambda at: at)):
        if 10 <= i < 17:
            phone.append(phone_sample(m, pc="down", err="timeout", screen="error"))
        elif 20 <= i < 22:
            phone.append(phone_sample(m, pc="down", err="refused"))
        else:
            phone.append(phone_sample(m, charging=(i < 5), charge="charging_not_well" if 30 <= i < 34 else None))
    post(api, pid, pk, "/api/samples", {"samples": phone})
    r = ui.get(f"/timeline/{cid}?day=2026-12-18")
    assert r.status_code == 200
    page = r.text
    assert "2026-12-17" in page and "Timeline 2026-12-18" in page
    assert "PC awake (60)" in page and "screen grey (7)" in page and "charging (5)" in page
    assert "charging poorly (4)" in page
    assert "<tr><td>00:10</td><td>00:17</td><td>7</td><td>timeout</td><td>home 10.0.0.7</td></tr>" in page
    assert "refused" not in page.split("Disconnects while awake")[1].split("<script")[0]  # the 2-minute gap is below the 3-minute rule
    assert "PC awake 60 min; phone up 60 min; both up and linked 51 min;" in page
    assert "disconnected while awake 7 min" in page
    assert "day=2026-12-17" in page and "day=2026-12-19" in page
    # the same samples are not on the previous day, and a bad day is a 400
    assert "PC awake (0)" in ui.get(f"/timeline/{cid}?day=2026-12-17").text
    assert ui.get(f"/timeline/{cid}?day=nope").status_code == 400
    assert ui.get("/timeline/c_nope").status_code == 404
    assert ui.get(f"/timeline/{cid}").status_code == 200
    # a revoked phone gets no lanes; the client page links the timeline
    db.revoke_phone(pid)
    assert "Phone Pixel" not in ui.get(f"/timeline/{cid}?day=2026-12-18").text
    assert f"/timeline/{cid}" in ui.get(f"/clients/{cid}").text


def test_timeline_never_shows_the_link_token(env):
    db, api, ui = env
    k, cid = enrolled(api)
    post(api, cid, k, "/api/heartbeat", {"version": "1", "link": LINK})
    assert "secrettoken123" not in ui.get(f"/timeline/{cid}").text


# ---- GET /status.json ----

def today_samples(n, make):
    """n one-minute samples from local midnight today (always inside today's Asia/Jerusalem day)."""
    from datetime import datetime, timedelta
    from app import timeline
    base = datetime.now(timeline.TZ).date()
    start = datetime.strptime(timeline.day_bounds(base)[0], timeline.FMT)
    return [make((start + timedelta(minutes=i)).strftime(timeline.FMT)) for i in range(n)]


def test_status_json_empty(env):
    r = env[2].get("/status.json")
    assert r.status_code == 200
    body = r.json()
    assert set(body) == {"serverTime", "pcs"} and body["pcs"] == [] and body["serverTime"].endswith("Z")


def test_status_json_shape_numbers_and_no_secrets(env):
    from datetime import datetime
    from app import timeline
    db, api, ui = env
    k, cid = enrolled(api, "DESKTOP-1")
    pk, _, _, r = pair(api, k, cid)
    pid = r.json()["phoneId"]
    secret = "SUPERSECRETLINKTOKEN123"
    post(api, cid, k, "/api/heartbeat", {
        "version": "0.1.43", "health": "idle", "update": "up to date", "uptimeSeconds": 7356,
        "lastError": {"at": "2026-12-18T10:00:00Z", "stage": "x", "message": "boom"},
        "lastTurnAt": "2026-12-18T10:00:00Z", "turnsToday": 3,
        "usageToday": {"input": 1_000_000, "output": 0},
        "link": {"addresses": ["10.0.0.4"], "port": 1, "certSha256": "ab" * 32, "token": secret}})
    post(api, pid, pk, "/api/phones/heartbeat", {"version": "0.1.42", "uptimeSeconds": 5,
                                                 "battery": {"level": 35, "charging": True}, "update": "downloaded 0.1.43"})
    post(api, cid, k, "/api/samples", {"samples": today_samples(60, pc_sample)})
    phone = [phone_sample(a, pc="down", err="timeout", screen="error") if 10 <= i < 17 else phone_sample(a)
             for i, a in enumerate(today_samples(50, lambda a: a))]
    phone[-1] = phone_sample(phone[-1]["at"], charging=True, charge="charging_not_well")
    post(api, pid, pk, "/api/samples", {"samples": phone})
    day_start, day_end = timeline.day_bounds(datetime.now(timeline.TZ).date())
    db.add_logs(cid, [(day_start, "Warning", "service: previous run ended uncleanly"),
                      (day_start, "Warning", "service: previous run ended uncleanly"),
                      (day_start, "Info", "service: started, previous run mentioned later"),
                      ("2020-01-01T00:00:00Z", "Warning", "service: previous run old")])
    body = ui.get("/status.json").json()
    assert secret not in ui.get("/status.json").text and "link" not in body["pcs"][0]
    pc = body["pcs"][0]
    assert pc["id"] == cid and pc["name"] == "DESKTOP-1" and pc["version"] == "0.1.43" and pc["health"] == "idle"
    assert pc["update"] == "up to date" and pc["uptimeSeconds"] == 7356 and pc["turnsToday"] == 3
    assert pc["lastError"]["message"] == "boom" and pc["lastTurnAt"] == "2026-12-18T10:00:00Z"
    assert pc["costToday"] == pytest.approx(4.0)
    assert pc["lastSampleAt"] == today_samples(60, pc_sample)[-1]["at"]
    assert pc["linkListening"] is True and pc["phoneListeners"] == 1
    assert pc["uncleanExitsToday"] == 2
    # the same numbers as the Timeline functions
    d = datetime.now(timeline.TZ).date()
    t = timeline.build(db.samples_between(cid, day_start, day_end), [("Pixel 7 Pro", db.samples_between(pid, day_start, day_end))], d)
    s = t["phones"][0]["summary"]
    assert pc["today"]["pcAwakeMin"] == s["pc_awake"] == 60
    assert (pc["today"]["phoneUpMin"], pc["today"]["linkedMin"], pc["today"]["disconnectAwakeMin"]) == \
        (s["phone_up"], s["both_linked"], s["disconnected"]) == (50, 43, 7)
    dc = pc["today"]["disconnects"]
    assert len(dc) == 1 and dc[0]["minutes"] == 7 and dc[0]["pcError"] == "timeout"
    assert dc[0]["start"] == today_samples(11, lambda a: a)[10] and dc[0]["end"] == today_samples(18, lambda a: a)[17]
    ph = pc["phones"][0]
    assert ph["id"] == pid and ph["name"] == "Pixel 7 Pro" and ph["version"] == "0.1.42"
    assert ph["charge"] == "charging_not_well" and ph["battery"] == 35 and ph["charging"] is True and ph["update"] == "downloaded 0.1.43"
    assert ph["lastError"] is None and ph["pc"] == "up" and ph["screen"] == "idle"
    assert ph["lastSampleAt"] == today_samples(50, lambda a: a)[-1]
    # revoked phone and revoked PC drop out
    db.revoke_phone(pid)
    assert ui.get("/status.json").json()["pcs"][0]["phones"] == []
    db.revoke(cid)
    assert ui.get("/status.json").json()["pcs"] == []


def test_status_json_test_clients_hidden(env):
    db, api, ui = env
    k, cid = enrolled(api, "real")
    k2, cid2 = enrolled(api, "fake")
    db.set_test(cid2, True)
    assert [p["id"] for p in ui.get("/status.json").json()["pcs"]] == [cid]
    assert {p["id"] for p in ui.get("/status.json?test=1").json()["pcs"]} == {cid, cid2}
    # a PC with no heartbeat or samples still renders
    pc = ui.get("/status.json").json()["pcs"][0]
    assert pc["lastSampleAt"] is None and pc["linkListening"] is None and pc["today"]["pcAwakeMin"] == 0
