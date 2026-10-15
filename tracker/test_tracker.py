"""Live smoke test for the ported tracker backend."""
import importlib.util
import json
import os
import sys

os.environ.setdefault("TRACKER_SECRET", "test-secret-123")
os.environ.setdefault("PLAYFAB_TITLE_ID", "")
os.environ.setdefault("PLAYFAB_SECRET_KEY", "")
os.environ.setdefault("TRACKER_WEBHOOK_URL", "")
os.environ.setdefault("TRACKER_VIP_WEBHOOK_URL", "")

spec = importlib.util.spec_from_file_location("tracker", os.path.join(os.path.dirname(__file__), "flask_index.py"))
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)
app = mod.app.test_client()

passed = failed = 0

def check(name, cond, extra=""):
    global passed, failed
    if cond:
        print("  PASS  " + name)
        passed += 1
    else:
        print("  FAIL  " + name + (("  -> " + str(extra)) if extra else ""))
        failed += 1

print("\n--- health ---")
r = app.get("/api/health")
d = r.get_json()
check("health returns 200", r.status_code == 200, r.status_code)
check("status ok", d.get("status") == "ok", d)
check("tracker_secret_set true", d.get("tracker_secret_set") is True, d)

print("\n--- secret enforcement ---")
r = app.post("/api/tracker", json={"secret": "wrong", "event": "joined_room", "player_name": "x"})
check("bad secret rejected 401", r.status_code == 401, r.status_code)

r = app.post("/api/online-count", json={"secret": "nope", "count": 5})
check("online-count bad secret 401", r.status_code == 401, r.status_code)

r = app.post("/api/tracker/refresh", json={"secret": "nope"})
check("refresh bad secret 401", r.status_code == 401, r.status_code)

print("\n--- event validation ---")
good = {
    "secret": "test-secret-123",
    "event": "joined_room",
    "room": "ABC",
    "player_name": "Tester",
    "playfab_id": "ABCDEF0123456789",
    "player_count": 3,
    "max_players": 10,
    "game_mode": "INFECTION",
    "scene": "GorillaTagSJR",
    "region": "us",
    "platform": "Quest",
    "players": ["A", "B", "C"],
    "seconds_in_lobby": 90,
}
r = app.post("/api/tracker", json=good)
d = r.get_json()
check("valid event accepted", r.status_code == 200 and d.get("success") is True, d)
check("returns lobby ratio", d.get("lobby") == "3/10", d.get("lobby"))

bad_event = dict(good, event="not_a_real_event")
r = app.post("/api/tracker", json=bad_event)
check("unknown event rejected 400", r.status_code == 400, r.status_code)

no_name = dict(good, player_name="", playfab_id="")
r = app.post("/api/tracker", json=no_name)
check("missing name+id rejected 400", r.status_code == 400, r.status_code)

print("\n--- cooldown (dedupe) ---")
r = app.post("/api/tracker", json=good)
check("duplicate within cooldown 429", r.status_code == 429, r.status_code)

print("\n--- online count ---")
r = app.post("/api/online-count", json={"secret": "test-secret-123", "count": 7})
d = r.get_json()
check("online-count accepted", r.status_code == 200 and d.get("online") == 7, d)

r = app.get("/api/online")
d = r.get_json()
check("online reports 7", d.get("online") == 7, d)
check("source is global_count", d.get("source") == "global_count", d)

print("\n--- tracked / refresh ---")
r = app.get("/api/tracker/tracked")
d = r.get_json()
check("tracked returns 200", r.status_code == 200, r.status_code)
check("tracked has content_creators key", "content_creators" in d, list(d.keys()))

r = app.post("/api/tracker/refresh", json={"secret": "test-secret-123"})
check("refresh accepted", r.status_code == 200, r.status_code)

print("\n--- home ---")
r = app.get("/")
check("home returns 200", r.status_code == 200, r.status_code)
check("home mentions tracker", b"Tracker" in r.data or b"tracker" in r.data, r.data[:80])

print("\n--- formatter helpers ---")
check("format_game_mode INFECTION", mod.format_game_mode("INFECTION") == "Infection", mod.format_game_mode("INFECTION"))
check("format_map from gamemode", mod.format_map("forestINFECTION", "x") == "Forest", mod.format_map("forestINFECTION", "x"))
check("format_map from scene", mod.format_map(None, "GorillaTagSJR") == "Main", mod.format_map(None, "GorillaTagSJR"))
check("format_duration 90s", mod.format_duration(90) == "1m 30s", mod.format_duration(90))
check("format_duration -1 is None", mod.format_duration(-1) is None, mod.format_duration(-1))
check("lobby_bar clamps", mod.lobby_bar(99, 10).endswith("10/10"), mod.lobby_bar(99, 10))

print("\n" + str(passed) + " passed, " + str(failed) + " failed")
sys.exit(0 if failed == 0 else 1)
