"""Per-day timeline of status samples: minute buckets in Asia/Jerusalem, lanes and disconnect runs."""
from collections import Counter
from datetime import date, datetime, timedelta, timezone
from zoneinfo import ZoneInfo

TZ = ZoneInfo("Asia/Jerusalem")
MIN_RUN = 3
FMT = "%Y-%m-%dT%H:%M:%SZ"


def day_bounds(day: date) -> tuple[str, str]:
    """UTC ISO strings bounding the local day."""
    start = datetime(day.year, day.month, day.day, tzinfo=TZ)
    end = datetime.combine(day + timedelta(days=1), datetime.min.time(), tzinfo=TZ)
    return start.astimezone(timezone.utc).strftime(FMT), end.astimezone(timezone.utc).strftime(FMT)


def minute_of(at: str) -> tuple[date, int] | None:
    """(local date, minute of local day) for a sample's `at`, or None if unparseable."""
    try:
        t = datetime.fromisoformat(str(at).replace("Z", "+00:00"))
    except ValueError:
        return None
    if t.tzinfo is None:
        t = t.replace(tzinfo=timezone.utc)
    t = t.astimezone(TZ)
    return t.date(), t.hour * 60 + t.minute


def bucket(samples: list[dict], day: date) -> dict[int, dict]:
    """minute of local day -> sample (the last one when two land in the same minute)."""
    out = {}
    for s in samples:
        m = minute_of(s.get("at"))
        if m and m[0] == day:
            out[m[1]] = s
    return out


def runs(minutes) -> list[tuple[int, int]]:
    """Sorted minute numbers to [(first, last)] runs of consecutive minutes."""
    out = []
    for m in sorted(minutes):
        if out and m == out[-1][1] + 1:
            out[-1] = (out[-1][0], m)
        else:
            out.append((m, m))
    return out


def hhmm(m: int) -> str:
    return f"{m // 60:02d}:{m % 60:02d}"


def lane(label: str, cells: dict[int, dict], pred, color: str) -> dict:
    on = [m for m, s in cells.items() if pred(s)]
    return {"label": label, "color": color, "count": len(on),
            "rects": [{"x": a, "w": b - a + 1, "title": f"{label}: {hhmm(a)}-{hhmm(b + 1) if b < 1439 else '24:00'} ({b - a + 1} min)"}
                      for a, b in runs(on)]}


def build(pc_samples: list[dict], phones: list[tuple[str, list[dict]]], day: date) -> dict:
    """phones: [(name, samples)]. Returns lanes, per-phone disconnect tables, summaries and the raw per-minute data."""
    pc = bucket(pc_samples, day)
    pc_lanes = [
        lane("PC awake", pc, lambda s: True, "#2a7"),
        lane("Link listening", pc, lambda s: s.get("linkListening") is True, "#27a"),
        lane("Phone listener held", pc, lambda s: (s.get("listeners") or 0) > 0, "#72a"),
    ]
    phone_out = []
    for name, samples in phones:
        ph = bucket(samples, day)
        lanes = [
            lane(f"{name}: app running", ph, lambda s: True, "#2a7"),
            lane(f"{name}: PC link up", ph, lambda s: s.get("pc") == "up", "#27a"),
            lane(f"{name}: Wi-Fi connected", ph, lambda s: (s.get("wifi") or {}).get("connected") is True, "#58b"),
            lane(f"{name}: screen grey", ph, lambda s: s.get("screen") == "error", "#888"),
            lane(f"{name}: charging", ph, lambda s: s.get("charging") is True, "#cb2"),
            lane(f"{name}: charging poorly", ph, lambda s: s.get("charge") == "charging_not_well", "#d62"),
        ]
        bad = [m for m, s in ph.items()
               if s.get("pc") != "up" and m in pc and pc[m].get("linkListening") is True]
        disconnects = []
        for a, b in runs(bad):
            if b - a + 1 < MIN_RUN:
                continue
            errs = [ph[m].get("pcError") for m in range(a, b + 1) if m in ph and ph[m].get("pcError")]
            wifi = (ph[b].get("wifi") or {})
            disconnects.append({
                "start": hhmm(a), "end": hhmm(b + 1) if b < 1439 else "24:00", "minutes": b - a + 1,
                "error": Counter(errs).most_common(1)[0][0] if errs else None,
                "last_error": errs[-1] if errs else None,
                "ssid": wifi.get("ssid"), "ip": wifi.get("ip"), "pc": ph[b].get("pc"),
            })
        summary = {
            "pc_awake": len(pc), "phone_up": len(ph),
            "both_linked": sum(1 for m, s in ph.items() if m in pc and s.get("pc") == "up"),
            "disconnected": sum(d["minutes"] for d in disconnects),
        }
        phone_out.append({"name": name, "lanes": lanes, "disconnects": disconnects, "summary": summary,
                          "raw": {m: s for m, s in ph.items()}})
    return {"pc_lanes": pc_lanes, "phones": phone_out, "pc_raw": dict(pc)}
