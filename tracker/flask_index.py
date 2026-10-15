import json
import os
import re
import threading
import time
import urllib.error
import urllib.request

from flask import Flask, jsonify, request

app = Flask(__name__)

PLAYFAB_TITLE_ID = os.environ.get("PLAYFAB_TITLE_ID", "")
PLAYFAB_SECRET_KEY = os.environ.get("PLAYFAB_SECRET_KEY", "")
TRACKER_SECRET = os.environ.get("TRACKER_SECRET", "CHANGE_ME")
TRACKER_WEBHOOK_URL = os.environ.get("TRACKER_WEBHOOK_URL", "")
TRACKER_VIP_WEBHOOK_URL = os.environ.get("TRACKER_VIP_WEBHOOK_URL", "")
TRACKED_PLAYERS_KEY = os.environ.get("TRACKED_PLAYERS_KEY", "TrackedPlayers")
TRACKER_COOLDOWN_SECONDS = int(os.environ.get("TRACKER_COOLDOWN_SECONDS", "10"))
ROLE_EMOJIS = json.loads(os.environ.get("TRACKER_ROLE_EMOJIS", "{}"))

ONLINE_PLAYER_TTL_SECONDS = 90
TRACKED_CACHE_TTL_SECONDS = 60
ONLINE_GLOBAL_TTL_SECONDS = 90

TRACKER_EVENT_LABELS = {
    "joined_room": "Joined Lobby",
    "left_room": "Left Lobby",
    "player_joined": "Player Joined",
    "player_left": "Player Left",
}

TRACKER_ROLE_LABELS = {
    "moderator": "Moderator",
    "content_creator": "Content Creator",
    "admin": "Admin",
    "owner": "Owner",
    None: "Player",
}

TRACKER_ROLE_COLORS = {
    "moderator": 0x5865F2,
    "content_creator": 0xFEBD57,
    "admin": 0xED4245,
    "owner": 0x9B59B6,
    None: 0x4ADE80,
}

MAP_NAMES = {
    "forest": "Forest",
    "cave": "Cave",
    "canyon": "Canyon",
    "city": "City",
    "mountain": "Mountain",
    "clouds": "Clouds",
    "skyjungle": "Sky Jungle",
    "basement": "Basement",
    "beach": "Beach",
    "ball": "Ball",
}

SCENE_MAP_NAMES = {
    "GorillaTagSJR": "Main",
    "GorillaTag": "Main",
    "RankedMap": "Ranked",
    "Monkey-Blocks": "Monkey Blocks",
    "Metro": "Metro",
    "Hoverpark": "Hoverpark",
    "hatchery": "Hatchery",
    "Critters": "Critters",
    "Catacombs": "Catacombs",
}

_tracked_cache = None
_tracked_cache_at = 0.0
_tracker_cooldowns = {}
_cooldown_lock = threading.Lock()
_online_registry = {}
_online_lock = threading.Lock()
_online_global_count = 0
_online_global_at = 0.0


def pf_request(path, body):
    # Without credentials we must not attempt a request at all: building a URL
    # with an empty title id raises UnicodeError from the idna encoder, which
    # previously escaped as a 500 and broke every tracker event.
    if not PLAYFAB_TITLE_ID or not PLAYFAB_SECRET_KEY:
        return False, {"errorMessage": "PlayFab is not configured"}

    url = "https://{0}.playfabapi.com/Server/{1}".format(PLAYFAB_TITLE_ID, path)
    req = urllib.request.Request(
        url,
        data=json.dumps(body).encode("utf-8"),
        method="POST",
        headers={
            "Content-Type": "application/json",
            "X-SecretKey": PLAYFAB_SECRET_KEY,
        },
    )
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            return True, json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        try:
            return False, json.loads(e.read().decode("utf-8"))
        except ValueError:
            return False, {"errorMessage": "HTTP {0}".format(e.code)}
    except urllib.error.URLError as e:
        return False, {"errorMessage": str(e.reason)}
    except Exception as e:
        # Never let a network or encoding surprise become a 500.
        return False, {"errorMessage": "{0}: {1}".format(type(e).__name__, e)}


def repair_tracked_players(raw):
    result = {"content_creators": [], "moderators": [], "admins": [], "owners": []}
    for key in result:
        if key not in raw:
            continue
        start = raw.index(key)
        rest = raw[start + len(key):]
        end = rest.index("]") if "]" in rest else len(rest)
        result[key] = re.findall(r"[0-9A-Fa-f]{12,32}", rest[:end])
    return result


def load_tracked_players(force=False):
    global _tracked_cache, _tracked_cache_at
    now = time.time()
    if (force or _tracked_cache is None
            or now - _tracked_cache_at > TRACKED_CACHE_TTL_SECONDS):
        ok, result = pf_request("GetTitleData", {})
        if not ok:
            return _tracked_cache or {"content_creators": [], "moderators": []}
        raw = (result.get("data") or {}).get("Data") or {}
        value = raw.get(TRACKED_PLAYERS_KEY) or ""
        if not value:
            data = {"content_creators": [], "moderators": [], "admins": [], "owners": []}
        else:
            try:
                data = json.loads(value)
            except (ValueError, TypeError):
                data = repair_tracked_players(value)
        data = data or {}
        for key in ("content_creators", "moderators", "admins", "owners"):
            data.setdefault(key, [])
        _tracked_cache = data
        _tracked_cache_at = now
    return _tracked_cache or {"content_creators": [], "moderators": []}


def lookup_role(playfab_id):
    if not playfab_id:
        return None
    data = load_tracked_players()
    role_keys = {
        "owners": "owner",
        "admins": "admin",
        "moderators": "moderator",
        "content_creators": "content_creator",
    }
    for key, role in role_keys.items():
        for entry in data.get(key) or []:
            if isinstance(entry, str):
                if entry == playfab_id:
                    return role
            elif isinstance(entry, dict) and entry.get("playFabId") == playfab_id:
                return role
    return None


def role_emoji(role):
    emojis = ROLE_EMOJIS.get(role) or []
    if not emojis:
        return ""
    return emojis[int(time.time() / 3600) % len(emojis)]


def format_game_mode(raw):
    if not raw:
        return None
    modes = {
        "INFECTION": "Infection",
        "HUNT": "Hunt",
        "CASUAL": "Casual",
        "BATTLE": "Battle",
        "CTF": "Capture the Flag",
        "PURSUIT": "Pursuit",
        "PAINTBRAWL": "Paint Brawl",
        "GUARDIAN": "Guardian",
        "PVE": "PVE",
        "TAG": "Tag",
        "ROBOTCREEP": "Robot Creep",
    }
    upper = raw.upper()
    for key, label in modes.items():
        if key in upper:
            return label
    return raw


def format_map(game_mode, scene):
    if game_mode:
        lowered = game_mode.lower()
        for key, label in MAP_NAMES.items():
            if key in lowered:
                return label
    if scene:
        lowered = scene.lower()
        for key, label in SCENE_MAP_NAMES.items():
            if key.lower() in lowered:
                return label
        return scene
    return None


def format_duration(seconds):
    if seconds is None or seconds < 0:
        return None
    seconds = int(seconds)
    if seconds < 60:
        return "{0}s".format(seconds)
    minutes, secs = divmod(seconds, 60)
    if minutes < 60:
        return "{0}m {1}s".format(minutes, secs)
    hours, mins = divmod(minutes, 60)
    return "{0}h {1}m".format(hours, mins)


def lobby_bar(player_count, max_players):
    max_players = max(1, max_players or 10)
    count = max(0, min(int(player_count or 0), max_players))
    bar = "\u2593" * count + "\u2591" * (max_players - count)
    return "{0}  {1}/{2}".format(bar, count, max_players)


def build_embed(event, room, player_count, max_players, player_name,
                playfab_id, role, game_mode, region, platform, players,
                seconds_in_lobby, scene, vip=False):
    label = TRACKER_EVENT_LABELS.get(event, "Lobby Event")
    role_label = TRACKER_ROLE_LABELS.get(role, "Player")
    emoji = role_emoji(role)
    role_display = "{0} **{1}**".format(emoji, role_label).strip()
    player_display = (player_name or "Unknown")[:100]
    pfid = (playfab_id or "Unknown")[:64]
    room_display = (room or "Unknown")[:100]
    verb = "left" if "left" in event else "joined"

    fields = [
        {"name": "Player", "value": player_display, "inline": True},
        {"name": "Role", "value": role_display, "inline": True},
        {"name": "PlayFab ID", "value": "`{0}`".format(pfid), "inline": True},
        {"name": "Lobby", "value": lobby_bar(player_count, max_players), "inline": False},
    ]

    mode_label = format_game_mode(game_mode)
    if mode_label:
        fields.append({"name": "Game Mode", "value": mode_label, "inline": True})
    map_label = format_map(game_mode, scene)
    if map_label:
        fields.append({"name": "Map", "value": map_label, "inline": True})
    if region:
        fields.append({"name": "Region", "value": region, "inline": True})
    if platform:
        fields.append({"name": "Platform", "value": platform, "inline": True})
    duration = format_duration(seconds_in_lobby)
    if duration:
        fields.append({"name": "Time in Lobby", "value": duration, "inline": True})

    player_names = [p[:60] for p in (players or []) if p]
    if player_names:
        fields.append({
            "name": "Players in Lobby ({0})".format(len(player_names)),
            "value": ", ".join(player_names)[:1020] or "None",
            "inline": False,
        })

    embed = {
        "title": label,
        "description": "**{0}** {1} **{2}**".format(player_display, verb, room_display),
        "color": TRACKER_ROLE_COLORS.get(role),
        "fields": fields,
        "footer": {"text": "Custom Player Tracker"},
    }
    if vip:
        embed["title"] = "{0} {1}".format(emoji, label).strip()
        embed["author"] = {"name": "{0} Tracker".format(role_label)}
        embed["timestamp"] = time.strftime("%Y-%m-%dT%H:%M:%S.000Z", time.gmtime())
    return {"embeds": [embed]}


def post_webhook(url, payload):
    if not url:
        return False, "unset"
    data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(
        url, data=data, method="POST",
        headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=10) as resp:
            return resp.status in (200, 204), "status {0}".format(resp.status)
    except urllib.error.HTTPError as e:
        return e.code in (200, 204), "http {0}".format(e.code)
    except urllib.error.URLError as e:
        return False, "urlerror: {0}".format(e.reason)
    except Exception as e:
        return False, "{0}: {1}".format(type(e).__name__, e)


def touch_online(player_key):
    if not player_key or player_key == "unknown":
        return
    with _online_lock:
        _online_registry[player_key] = time.time()


def untouch_online(player_key):
    if not player_key or player_key == "unknown":
        return
    with _online_lock:
        _online_registry.pop(player_key, None)


def online_snapshot():
    now = time.time()
    with _online_lock:
        expired = [k for k, t in _online_registry.items()
                   if now - t > ONLINE_PLAYER_TTL_SECONDS]
        for k in expired:
            _online_registry.pop(k, None)
        players = sorted(_online_registry.keys())
    return players


@app.route("/api/tracker", methods=["POST"])
def tracker():
    body = request.get_json(silent=True) or {}
    if (body.get("secret") or "").strip() != TRACKER_SECRET:
        return jsonify({"success": False, "error": "bad secret"}), 401

    event = (body.get("event") or "").strip()
    room = (body.get("room") or "").strip()
    player_name = (body.get("player_name") or "").strip()
    playfab_id = (body.get("playfab_id") or "").strip()
    game_mode = (body.get("game_mode") or "").strip()
    scene = (body.get("scene") or "").strip()
    region = (body.get("region") or "").strip()
    platform = (body.get("platform") or "").strip()
    players = body.get("players")
    if not isinstance(players, list):
        players = []
    seconds_in_lobby = body.get("seconds_in_lobby")
    try:
        seconds_in_lobby = int(seconds_in_lobby) if seconds_in_lobby is not None else -1
    except (TypeError, ValueError):
        seconds_in_lobby = -1
    try:
        player_count = int(body.get("player_count") or 0)
        max_players = int(body.get("max_players") or 0)
    except (TypeError, ValueError):
        player_count = 0
        max_players = 0

    if event not in TRACKER_EVENT_LABELS:
        return jsonify({"success": False, "error": "unknown event"}), 400
    if not player_name and not playfab_id:
        return jsonify({"success": False, "error": "player_name or playfab_id required"}), 400

    role = lookup_role(playfab_id)

    online_key = playfab_id or player_name
    if "left" in event:
        untouch_online(online_key)
    else:
        touch_online(online_key)

    with _cooldown_lock:
        now = time.time()
        dedupe_key = "{0}|{1}|{2}".format(
            event, playfab_id or player_name or "unknown", room or "")
        last = _tracker_cooldowns.get(dedupe_key, 0)
        if now - last < TRACKER_COOLDOWN_SECONDS:
            return jsonify({
                "success": False,
                "error": "cooldown",
                "role": role,
            }), 429
        _tracker_cooldowns[dedupe_key] = now
        if len(_tracker_cooldowns) > 1000:
            cutoff = now - TRACKER_COOLDOWN_SECONDS * 2
            for k in [k for k, t in _tracker_cooldowns.items() if t < cutoff]:
                _tracker_cooldowns.pop(k, None)

    kwargs = {
        "event": event,
        "room": room,
        "player_count": player_count,
        "max_players": max_players,
        "player_name": player_name,
        "playfab_id": playfab_id,
        "role": role,
        "game_mode": game_mode,
        "region": region,
        "platform": platform,
        "players": players,
        "seconds_in_lobby": seconds_in_lobby,
        "scene": scene,
    }

    sent_vip, err_vip = False, None
    sent_all, err_all = False, None
    if role is not None:
        payload = build_embed(vip=True, **kwargs)
        sent_vip, err_vip = post_webhook(TRACKER_VIP_WEBHOOK_URL, payload)
    else:
        payload = build_embed(vip=False, **kwargs)
        sent_all, err_all = post_webhook(TRACKER_WEBHOOK_URL, payload)

    return jsonify({
        "success": True,
        "role": role,
        "webhook_sent": sent_all,
        "vip_webhook_sent": sent_vip,
        "webhook_error": err_all,
        "vip_webhook_error": err_vip,
        "lobby": "{0}/{1}".format(player_count, max_players),
    })


@app.route("/api/online-count", methods=["POST"])
def online_count_report():
    body = request.get_json(silent=True) or {}
    if (body.get("secret") or "").strip() != TRACKER_SECRET:
        return jsonify({"success": False, "error": "bad secret"}), 401
    try:
        count = int(body.get("count") or 0)
    except (TypeError, ValueError):
        count = 0
    global _online_global_count, _online_global_at
    _online_global_count = max(0, count)
    _online_global_at = time.time()
    return jsonify({"success": True, "online": _online_global_count})


@app.route("/api/online", methods=["GET"])
def online():
    now = time.time()
    if now - _online_global_at <= ONLINE_GLOBAL_TTL_SECONDS:
        return jsonify({
            "online": _online_global_count,
            "source": "global_count",
        })
    players = online_snapshot()
    return jsonify({
        "online": len(players),
        "source": "tracker_fallback",
        "players": players,
    })


@app.route("/api/tracker/tracked", methods=["GET"])
def tracked():
    data = load_tracked_players(force=True)
    return jsonify({
        "content_creators": data.get("content_creators") or [],
        "moderators": data.get("moderators") or [],
    })


@app.route("/api/tracker/refresh", methods=["POST"])
def refresh():
    body = request.get_json(silent=True) or {}
    if (body.get("secret") or "").strip() != TRACKER_SECRET:
        return jsonify({"success": False, "error": "bad secret"}), 401
    load_tracked_players(force=True)
    return jsonify({"success": True})


@app.route("/api/health", methods=["GET"])
def health():
    return jsonify({
        "status": "ok",
        "playfab_configured": bool(PLAYFAB_TITLE_ID and PLAYFAB_SECRET_KEY),
        "tracker_secret_set": TRACKER_SECRET != "CHANGE_ME",
    })


@app.route("/")
def home():
    return "Custom Player Tracker backend is online."