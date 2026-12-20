"""SQLite storage (stdlib sqlite3, no ORM) with startup migrations."""
import json
import secrets
import sqlite3
import threading
from datetime import datetime, timedelta, timezone

MIGRATIONS = [
    """
    CREATE TABLE clients (
        id TEXT PRIMARY KEY,
        name TEXT NOT NULL,
        public_key_pem TEXT NOT NULL UNIQUE,
        created_at TEXT NOT NULL,
        last_seen_at TEXT,
        last_version TEXT,
        revoked INTEGER NOT NULL DEFAULT 0
    );
    CREATE TABLE heartbeats (
        client_id TEXT NOT NULL,
        at TEXT NOT NULL,
        json TEXT NOT NULL
    );
    CREATE INDEX heartbeats_client_at ON heartbeats (client_id, at);
    CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT);
    """,
    """
    CREATE TABLE turns (
        client_id TEXT NOT NULL,
        turn_id TEXT NOT NULL,
        time TEXT NOT NULL,
        record TEXT NOT NULL,
        received_at TEXT NOT NULL,
        PRIMARY KEY (client_id, turn_id)
    );
    CREATE INDEX turns_client_time ON turns (client_id, time);
    CREATE TABLE logs (
        client_id TEXT NOT NULL,
        time TEXT NOT NULL,
        level TEXT NOT NULL,
        message TEXT NOT NULL,
        received_at TEXT NOT NULL
    );
    CREATE INDEX logs_client_time ON logs (client_id, time);
    CREATE TABLE client_control (
        client_id TEXT PRIMARY KEY,
        hold INTEGER NOT NULL DEFAULT 0,
        desired_version TEXT,
        pending_commands TEXT NOT NULL DEFAULT '[]'
    );
    """,
    """
    ALTER TABLE clients ADD COLUMN link_json TEXT;
    CREATE TABLE pairings (
        code TEXT PRIMARY KEY,
        pc_client_id TEXT NOT NULL,
        created_at TEXT NOT NULL,
        expires_at TEXT NOT NULL,
        used_at TEXT
    );
    CREATE INDEX pairings_pc ON pairings (pc_client_id);
    CREATE TABLE phones (
        id TEXT PRIMARY KEY,
        pc_client_id TEXT NOT NULL,
        public_key_pem TEXT NOT NULL UNIQUE,
        name TEXT NOT NULL,
        version TEXT,
        registered_at TEXT NOT NULL,
        last_seen_at TEXT,
        battery_level INTEGER,
        charging INTEGER,
        uptime_seconds INTEGER,
        last_error_json TEXT,
        revoked_at TEXT
    );
    CREATE INDEX phones_pc ON phones (pc_client_id);
    """,
    """
    CREATE TABLE samples (
        device_id TEXT NOT NULL,
        at TEXT NOT NULL,
        json TEXT NOT NULL,
        PRIMARY KEY (device_id, at)
    );
    CREATE TABLE phone_heartbeats (
        phone_id TEXT NOT NULL,
        at TEXT NOT NULL,
        json TEXT NOT NULL
    );
    CREATE INDEX phone_heartbeats_phone_at ON phone_heartbeats (phone_id, at);
    """,
]

# Added after the list above was in use; applied by migrate() guarded by PRAGMA table_info so a DB that already has
# the column (hand-edited, or restored from a newer copy) still upgrades.
COLUMN_ADDITIONS = [("clients", "is_test", "INTEGER NOT NULL DEFAULT 0")]

COMMANDS = ("check_update", "restart")
# Commands that carry arguments; queued through their own form, never offered as a plain button.
ARG_COMMANDS = ("set_anthropic_key",)
PAIRING_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
PAIRING_MINUTES = 10


def now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


class Database:
    def __init__(self, path: str):
        self.conn = sqlite3.connect(path, check_same_thread=False)
        self.conn.row_factory = sqlite3.Row
        self.lock = threading.Lock()
        self.migrate()

    def migrate(self) -> None:
        with self.lock, self.conn:
            current = self.conn.execute("PRAGMA user_version").fetchone()[0]
            for i, sql in enumerate(MIGRATIONS[current:], start=current + 1):
                self.conn.executescript(sql)
                self.conn.execute(f"PRAGMA user_version = {i}")
            for table, column, decl in COLUMN_ADDITIONS:
                if column not in {r[1] for r in self.conn.execute(f"PRAGMA table_info({table})")}:
                    self.conn.execute(f"ALTER TABLE {table} ADD COLUMN {column} {decl}")

    # clients
    def register(self, name: str, pem: str, version: str | None, test: bool = False) -> str:
        with self.lock, self.conn:
            row = self.conn.execute("SELECT id FROM clients WHERE public_key_pem=?", (pem,)).fetchone()
            if row:
                if test:  # a flag is only ever set here, never cleared
                    self.conn.execute("UPDATE clients SET is_test=1 WHERE id=?", (row["id"],))
                return row["id"]
            cid = "c_" + secrets.token_hex(8)
            self.conn.execute(
                "INSERT INTO clients (id, name, public_key_pem, created_at, last_version, is_test) VALUES (?,?,?,?,?,?)",
                (cid, name, pem, now_iso(), version, int(test)),
            )
            return cid

    def get_client(self, cid: str):
        with self.lock:
            return self.conn.execute("SELECT * FROM clients WHERE id=?", (cid,)).fetchone()

    def list_clients(self, include_test: bool = True):
        where = "" if include_test else "WHERE is_test=0 "
        with self.lock:
            return self.conn.execute(
                f"SELECT * FROM clients {where}ORDER BY revoked, name, created_at").fetchall()

    def test_client_ids(self) -> set[str]:
        with self.lock:
            return {r[0] for r in self.conn.execute("SELECT id FROM clients WHERE is_test=1")}

    def set_test(self, cid: str, test: bool) -> None:
        with self.lock, self.conn:
            self.conn.execute("UPDATE clients SET is_test=? WHERE id=?", (int(test), cid))

    def revoke(self, cid: str) -> None:
        with self.lock, self.conn:
            self.conn.execute("UPDATE clients SET revoked=1 WHERE id=?", (cid,))

    # heartbeats
    def add_heartbeat(self, cid: str, payload: dict, at: str | None = None) -> None:
        at = at or now_iso()
        with self.lock, self.conn:
            self.conn.execute("INSERT INTO heartbeats (client_id, at, json) VALUES (?,?,?)",
                              (cid, at, json.dumps(payload)))
            self.conn.execute("UPDATE clients SET last_seen_at=?, last_version=COALESCE(?, last_version) WHERE id=?",
                              (at, payload.get("version"), cid))
            if payload.get("test") is True:
                self.conn.execute("UPDATE clients SET is_test=1 WHERE id=?", (cid,))
            link = payload.get("link")
            if link is not None:
                self.conn.execute("UPDATE clients SET link_json=? WHERE id=?", (json.dumps(link), cid))

    def recent_heartbeats(self, cid: str, limit: int = 20) -> list[dict]:
        with self.lock:
            rows = self.conn.execute(
                "SELECT at, json FROM heartbeats WHERE client_id=? ORDER BY at DESC, rowid DESC LIMIT ?",
                (cid, limit)).fetchall()
        return [{"at": r["at"], "data": json.loads(r["json"])} for r in rows]

    def cleanup(self, retention_days: int, sample_retention_days: int = 35) -> int:
        fmt = "%Y-%m-%dT%H:%M:%SZ"
        cutoff = (datetime.now(timezone.utc) - timedelta(days=retention_days)).strftime(fmt)
        sample_cutoff = (datetime.now(timezone.utc) - timedelta(days=sample_retention_days)).strftime(fmt)
        with self.lock, self.conn:
            n = self.conn.execute("DELETE FROM heartbeats WHERE at < ?", (cutoff,)).rowcount
            n += self.conn.execute("DELETE FROM phone_heartbeats WHERE at < ?", (cutoff,)).rowcount
            n += self.conn.execute("DELETE FROM samples WHERE at < ?", (sample_cutoff,)).rowcount
            n += self.conn.execute("DELETE FROM turns WHERE time < ?", (cutoff,)).rowcount
            n += self.conn.execute("DELETE FROM logs WHERE time < ?", (cutoff,)).rowcount
            self.conn.execute("DELETE FROM pairings WHERE expires_at < ?", (cutoff,))
            return n

    # pairing and phones
    def create_pairing(self, pc_id: str) -> tuple[str, str]:
        """New code for the PC, replacing any outstanding unused one. Returns (code, expiresAt)."""
        now = datetime.now(timezone.utc)
        fmt = "%Y-%m-%dT%H:%M:%SZ"
        with self.lock, self.conn:
            self.conn.execute("DELETE FROM pairings WHERE pc_client_id=? AND used_at IS NULL", (pc_id,))
            while True:
                code = "".join(secrets.choice(PAIRING_ALPHABET) for _ in range(8))
                if not self.conn.execute("SELECT 1 FROM pairings WHERE code=?", (code,)).fetchone():
                    break
            expires = (now + timedelta(minutes=PAIRING_MINUTES)).strftime(fmt)
            self.conn.execute("INSERT INTO pairings (code, pc_client_id, created_at, expires_at) VALUES (?,?,?,?)",
                              (code, pc_id, now.strftime(fmt), expires))
            return code, expires

    def outstanding_pairing(self, pc_id: str):
        with self.lock:
            return self.conn.execute(
                "SELECT code, expires_at FROM pairings WHERE pc_client_id=? AND used_at IS NULL AND expires_at > ?",
                (pc_id, now_iso())).fetchone()

    def register_phone(self, code: str, pem: str, name: str, version: str | None):
        """Consumes the code. Returns the phone row, or None for an unknown, expired or used code."""
        with self.lock, self.conn:
            p = self.conn.execute(
                "SELECT pc_client_id FROM pairings WHERE code=? AND used_at IS NULL AND expires_at > ?",
                (code, now_iso())).fetchone()
            if p is None:
                return None
            self.conn.execute("UPDATE pairings SET used_at=? WHERE code=?", (now_iso(), code))
            row = self.conn.execute("SELECT id FROM phones WHERE public_key_pem=?", (pem,)).fetchone()
            if row:
                pid = row["id"]
                self.conn.execute("UPDATE phones SET pc_client_id=?, name=?, version=?, revoked_at=NULL WHERE id=?",
                                  (p["pc_client_id"], name, version, pid))
            else:
                pid = "p_" + secrets.token_hex(8)
                self.conn.execute(
                    "INSERT INTO phones (id, pc_client_id, public_key_pem, name, version, registered_at) "
                    "VALUES (?,?,?,?,?,?)", (pid, p["pc_client_id"], pem, name, version, now_iso()))
            return self.conn.execute("SELECT * FROM phones WHERE id=?", (pid,)).fetchone()

    def get_phone(self, pid: str):
        with self.lock:
            return self.conn.execute("SELECT * FROM phones WHERE id=?", (pid,)).fetchone()

    def phones_of(self, pc_id: str):
        with self.lock:
            return self.conn.execute("SELECT * FROM phones WHERE pc_client_id=? ORDER BY registered_at",
                                     (pc_id,)).fetchall()

    def touch_phone(self, pid: str) -> None:
        with self.lock, self.conn:
            self.conn.execute("UPDATE phones SET last_seen_at=? WHERE id=?", (now_iso(), pid))

    def phone_heartbeat(self, pid: str, version, uptime, battery, last_error, body: dict | None = None) -> None:
        with self.lock, self.conn:
            if body is not None:
                self.conn.execute("INSERT INTO phone_heartbeats (phone_id, at, json) VALUES (?,?,?)",
                                  (pid, now_iso(), json.dumps(body)))
            self.conn.execute(
                "UPDATE phones SET last_seen_at=?, version=COALESCE(?, version), uptime_seconds=?, battery_level=?, "
                "charging=?, last_error_json=? WHERE id=?",
                (now_iso(), version, uptime, battery["level"] if battery else None,
                 int(bool(battery.get("charging"))) if battery else None,
                 json.dumps(last_error) if last_error else None, pid))

    def recent_phone_heartbeats(self, pid: str, limit: int = 20) -> list[dict]:
        with self.lock:
            rows = self.conn.execute(
                "SELECT at, json FROM phone_heartbeats WHERE phone_id=? ORDER BY at DESC, rowid DESC LIMIT ?",
                (pid, limit)).fetchall()
        return [{"at": r["at"], "data": json.loads(r["json"])} for r in rows]

    # status samples
    def add_samples(self, device_id: str, samples: list[dict]) -> tuple[int, int]:
        """Returns (accepted, duplicates); an existing (device, at) pair is kept."""
        accepted = 0
        with self.lock, self.conn:
            for s in samples:
                accepted += self.conn.execute(
                    "INSERT OR IGNORE INTO samples (device_id, at, json) VALUES (?,?,?)",
                    (device_id, s["at"], json.dumps(s, ensure_ascii=False))).rowcount
        return accepted, len(samples) - accepted

    def samples_between(self, device_id: str, start: str, end: str) -> list[dict]:
        """Samples with start <= at < end (UTC ISO strings), oldest first."""
        with self.lock:
            rows = self.conn.execute(
                "SELECT json FROM samples WHERE device_id=? AND at >= ? AND at < ? ORDER BY at",
                (device_id, start, end)).fetchall()
        return [json.loads(r["json"]) for r in rows]

    def latest_sample(self, device_id: str) -> dict | None:
        """The newest sample of a device (primary-key range scan, one row)."""
        with self.lock:
            r = self.conn.execute("SELECT json FROM samples WHERE device_id=? ORDER BY at DESC LIMIT 1",
                                  (device_id,)).fetchone()
        return json.loads(r["json"]) if r else None

    def count_logs_starting(self, cid: str, start: str, end: str, prefix: str) -> int:
        """Log lines with start <= time < end whose message begins with `prefix` (literal, no wildcards)."""
        with self.lock:
            return self.conn.execute(
                "SELECT COUNT(*) FROM logs WHERE client_id=? AND time >= ? AND time < ? AND substr(message, 1, ?) = ?",
                (cid, start, end, len(prefix), prefix)).fetchone()[0]

    def revoke_phone(self, pid: str) -> None:
        with self.lock, self.conn:
            self.conn.execute("UPDATE phones SET revoked_at=? WHERE id=? AND revoked_at IS NULL", (now_iso(), pid))

    # turns and logs
    def add_turns(self, cid: str, turns: list[tuple[str, str, dict]]) -> tuple[int, int]:
        """(turn_id, time, record) items; returns (accepted, duplicates). Existing (client, turn_id) pairs are kept."""
        accepted = 0
        with self.lock, self.conn:
            for turn_id, time_, record in turns:
                accepted += self.conn.execute(
                    "INSERT OR IGNORE INTO turns (client_id, turn_id, time, record, received_at) VALUES (?,?,?,?,?)",
                    (cid, turn_id, time_, json.dumps(record, ensure_ascii=False), now_iso())).rowcount
        return accepted, len(turns) - accepted

    def recent_turns(self, cid: str, limit: int = 50) -> list[dict]:
        with self.lock:
            rows = self.conn.execute(
                "SELECT turn_id, time, record FROM turns WHERE client_id=? ORDER BY time DESC, rowid DESC LIMIT ?",
                (cid, limit)).fetchall()
        return [{"turnId": r["turn_id"], "time": r["time"], "record": json.loads(r["record"])} for r in rows]

    def get_turn(self, cid: str, turn_id: str) -> dict | None:
        with self.lock:
            r = self.conn.execute("SELECT turn_id, time, record FROM turns WHERE client_id=? AND turn_id=?",
                                  (cid, turn_id)).fetchone()
        return {"turnId": r["turn_id"], "time": r["time"], "record": json.loads(r["record"])} if r else None

    def turns_mentioning(self, text: str, limit: int = 500) -> list[dict]:
        """Newest turns whose record text contains `text` (callers filter precisely)."""
        with self.lock:
            rows = self.conn.execute(
                "SELECT client_id, turn_id, time, record FROM turns WHERE instr(record, ?) > 0 "
                "ORDER BY time DESC, rowid DESC LIMIT ?", (text, limit)).fetchall()
        return [{"clientId": r["client_id"], "turnId": r["turn_id"], "time": r["time"],
                 "record": json.loads(r["record"])} for r in rows]

    def add_logs(self, cid: str, lines: list[tuple[str, str, str]]) -> int:
        with self.lock, self.conn:
            self.conn.executemany(
                "INSERT INTO logs (client_id, time, level, message, received_at) VALUES (?,?,?,?,?)",
                [(cid, t, lvl, msg, now_iso()) for t, lvl, msg in lines])
        return len(lines)

    def recent_logs(self, cid: str, limit: int = 300, level: str | None = None) -> list[dict]:
        sql, args = "SELECT time, level, message FROM logs WHERE client_id=?", [cid]
        if level:
            sql += " AND lower(level)=lower(?)"
            args.append(level)
        with self.lock:
            rows = self.conn.execute(sql + " ORDER BY time DESC, rowid DESC LIMIT ?", (*args, limit)).fetchall()
        return [dict(r) for r in rows]

    def log_levels(self, cid: str) -> list[str]:
        with self.lock:
            return [r[0] for r in self.conn.execute(
                "SELECT DISTINCT level FROM logs WHERE client_id=? ORDER BY level", (cid,))]

    # per-client steering (hold, desired version, one-shot commands)
    def control(self, cid: str) -> dict:
        with self.lock:
            r = self.conn.execute("SELECT * FROM client_control WHERE client_id=?", (cid,)).fetchone()
        if r is None:
            return {"hold": False, "desiredVersion": None, "commands": []}
        return {"hold": bool(r["hold"]), "desiredVersion": r["desired_version"],
                "commands": json.loads(r["pending_commands"])}

    def set_control(self, cid: str, hold: bool, desired_version: str | None) -> None:
        with self.lock, self.conn:
            self.conn.execute(
                "INSERT INTO client_control (client_id, hold, desired_version) VALUES (?,?,?) "
                "ON CONFLICT(client_id) DO UPDATE SET hold=excluded.hold, desired_version=excluded.desired_version",
                (cid, int(hold), desired_version))

    def queue_command(self, cid: str, command: str, args: dict | None = None) -> None:
        if command not in COMMANDS and command not in ARG_COMMANDS:
            raise ValueError("unknown command")
        with self.lock, self.conn:
            self.conn.execute("INSERT OR IGNORE INTO client_control (client_id) VALUES (?)", (cid,))
            cmds = json.loads(self.conn.execute(
                "SELECT pending_commands FROM client_control WHERE client_id=?", (cid,)).fetchone()[0])
            cmds.append({"id": "k_" + secrets.token_hex(4), "type": command, "args": args or {}})
            self.conn.execute("UPDATE client_control SET pending_commands=? WHERE client_id=?",
                              (json.dumps(cmds), cid))

    def take_commands(self, cid: str) -> list[dict]:
        """Returns the pending commands and clears them: a command is delivered once."""
        with self.lock, self.conn:
            r = self.conn.execute("SELECT pending_commands FROM client_control WHERE client_id=?", (cid,)).fetchone()
            if r is None or r[0] == "[]":
                return []
            self.conn.execute("UPDATE client_control SET pending_commands='[]' WHERE client_id=?", (cid,))
            return json.loads(r[0])

    # settings
    def get_setting(self, key: str) -> str | None:
        with self.lock:
            row = self.conn.execute("SELECT value FROM settings WHERE key=?", (key,)).fetchone()
        return row["value"] if row else None

    def set_setting(self, key: str, value: str | None) -> None:
        with self.lock, self.conn:
            if value is None:
                self.conn.execute("DELETE FROM settings WHERE key=?", (key,))
            else:
                self.conn.execute("INSERT INTO settings (key, value) VALUES (?,?) "
                                  "ON CONFLICT(key) DO UPDATE SET value=excluded.value", (key, value))

    def steering(self) -> tuple[str | None, bool]:
        return self.get_setting("desiredVersion") or None, self.get_setting("hold") == "1"
