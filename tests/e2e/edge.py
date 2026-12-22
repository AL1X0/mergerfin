#!/usr/bin/env python3
"""Hard cases, on the two servers left running by `KEEP=1 playback.py … <work>`:  edge.py <work> <part>...
Parts: play stream images segments"""
import base64, http.client, os, socket, sys, time, urllib.error
import playback as p
from playback import call, check, items, log, sh, task, until, PORT, PID

W = p.W = os.path.abspath(sys.argv[1]); p.tok.clear()
def login():
    for s in "ab":
        until(lambda: call(s, "/System/Info/Public"), 60)
        p.tok[s] = until(lambda: call(s, "/Users/AuthenticateByName", {"Username": "admin", "Pw": "e2e-pass"}, token="")["AccessToken"], 40)
        until(lambda: call(s, "/Items?Limit=1"), 40)
def find(s, kind, text): return [i for i in items(s, kind) if text in i["Path"]][0]
def restart(*ss):
    sh("docker", "restart", *[f"mfe2e-{s}" for s in ss]); time.sleep(3); login()
def playing(): return [x for x in call("a", "/Sessions") if x.get("NowPlayingItem")]
def user_data(item):
    uid = [u["Id"] for u in call("a", "/Users") if u["Name"] == "thomas"][0]
    return call("a", f"/Items?ids={item}&userId={uid}")["Items"][0]["UserData"]

def play():
    th = call("b", "/Users/AuthenticateByName", {"Username": "thomas", "Pw": "e2e-pass"}, token="")["AccessToken"]
    film, part = find("b", "Movie", "Film Test"), find("b", "Movie", "/media/Local/")
    a_film, a_part = find("a", "Movie", "Film Test"), find("a", "Movie", "Film Partage")
    def ev(e, it, sec, ps, ms=None, paused=False):
        call("b", "/Sessions/Playing" + e, {"ItemId": it["Id"], "MediaSourceId": ms or it["Id"], "PlaySessionId": ps, "PositionTicks": int(sec * 1e7), "IsPaused": paused, "PlayMethod": "DirectPlay", "CanSeek": True}, token=th)
    n0 = len(log("a")); ev("", film, 1, "x1"); until(playing, 8)
    ev("/Progress", film, 5, "x1", paused=True)
    check(bool(until(lambda: playing()[0]["PlayState"]["IsPaused"], 5)), "pause visible chez A")
    ev("/Progress", film, 5, "x1"); check(bool(until(lambda: not playing()[0]["PlayState"]["IsPaused"], 5)), "reprise visible chez A")
    ev("", film, 6, "x1"); time.sleep(2)      # some apps report the start twice
    check(log("a")[n0:].count("started playback") == 1, "double « start » du lecteur : une seule ouverture chez A")
    # the friend's copy of a title that is also on b's disk (version "mf_…"), started without stopping the first one
    vers = call("b", f"/Items/{part['Id']}/PlaybackInfo", {}, token=th)["MediaSources"]; mf = [m["Id"] for m in vers if m["Id"].startswith("mf_")]
    check(len(mf) == 1, "version de l'ami proposée sur un film présent sur le disque")
    ev("", part, 2, "x2", ms=mf[0])
    check(bool(until(lambda: len(playing()) == 1 and "Partage" in playing()[0]["NowPlayingItem"]["Name"] and playing()[0]["UserName"] == "thomas", 8)), "changement de film sans arrêt : une session, bon film, bon utilisateur")
    check(user_data(a_film["Id"])["PlaybackPositionTicks"] > 0, "le film quitté garde sa reprise chez A")
    ev("/Stopped", part, 40, "x2", ms=mf[0]); check(bool(until(lambda: not playing() and user_data(a_part["Id"])["PlaybackPositionTicks"] == 40 * 10**7, 8)), "version de l'ami : reprise enregistrée chez A")
    # already seen, watched again, stopped in the middle: the resume point must survive on a
    call("b", f"/UserPlayedItems/{part['Id']}", method="POST", token=th); until(lambda: user_data(a_part["Id"])["Played"], 8)
    check(user_data(a_part["Id"])["Played"], "« marquer comme vu » chez B : transmis à A")
    ev("", part, 2, "x5", ms=mf[0]); ev("/Progress", part, 30, "x5", ms=mf[0]); time.sleep(1); ev("/Stopped", part, 45, "x5", ms=mf[0]); time.sleep(4)
    check(user_data(a_part["Id"])["PlaybackPositionTicks"] == 45 * 10**7, "film déjà vu, revu et arrêté au milieu : reprise gardée chez A")
    # local version of the same title: nothing to report
    n = len(log("a")); ev("", part, 1, "x3"); time.sleep(3); check("started playback" not in log("a")[n:], "copie locale : rien n'est signalé à A"); ev("/Stopped", part, 2, "x3")
    # A restarts in the middle
    ev("", film, 10, "x4"); until(playing, 8); restart("a"); ev("/Progress", film, 40, "x4")
    check(bool(until(lambda: playing() and playing()[0]["UserName"] == "thomas", 12)), "A redémarre en pleine lecture : la session revient, au nom de thomas")
    ev("/Stopped", film, 88, "x4"); check(bool(until(lambda: user_data(a_film["Id"])["Played"], 10)), "film fini : marqué vu chez A")
    # access control
    def code(tk):
        try: call("a", "/MergerFin/Peer/Playstate", {"event": "start"}, token=tk); return 200
        except urllib.error.HTTPError as e: return e.code
    ath = call("a", "/Users/AuthenticateByName", {"Username": "thomas", "Pw": "e2e-pass"}, token="")["AccessToken"]
    check((code(ath), code("faux"), code(p.tok["a"])) == (403, 401, 422), "Peer/Playstate : réservé aux clés admin, demande vide refusée")

def stream():
    film = find("b", "Movie", "Film Test"); th = p.tok["b"]
    sid = open(f"{W}/b/config/mergerfin-strm/" + film["Path"].split("mergerfin-strm/")[1]).read().strip().split("/")[-1]
    curl = lambda *h: sh("docker", "exec", "mfe2e-b", "curl", "-s", "-o", "/dev/null", "-w", "%{http_code}", "-r", "0-99", *sum((["-H", x] for x in h), []), f"http://127.0.0.1:8096/MergerFin/Stream/{sid}").stdout
    check(curl() == "206", "appel interne de Jellyfin : accepté sans jeton")
    check(curl("X-Forwarded-For: 1.2.3.4") == "401", "même adresse via un reverse proxy, sans jeton : refusé")
    check(curl("X-Forwarded-For: 1.2.3.4", f'Authorization: MediaBrowser Token="{th}"') == "206", "via un reverse proxy, avec jeton : accepté")
    base = f"/videos/{film['Id']}"
    m = call("b", f"{base}/master.m3u8?mediaSourceId={film['Id']}&videoCodec=h264&audioCodec=aac&videoBitrate=1000000&playSessionId=t1&segmentContainer=ts&ApiKey={th}", raw=True).decode()
    pl = [l for l in m.splitlines() if l and l[0] != "#"][0]; seg = [l for l in call("b", f"{base}/{pl}", raw=True).decode().splitlines() if l and l[0] != "#"]
    d = call("b", f"{base}/{seg[len(seg) // 2]}" if not seg[0].startswith("/") else seg[len(seg) // 2], raw=True)
    check(len(d) > 10000 and d[0] == 0x47, f"transcodage : segment du milieu lu à travers MergerFin ({len(d) // 1024} Ko)")
    call("b", f"/Videos/ActiveEncodings?deviceId=pc&playSessionId=t1", method="DELETE")
    url = f"/Videos/{film['Id']}/stream.mkv?static=true&mediaSourceId={film['Id']}&ApiKey={th}"
    def get(rng):
        c = http.client.HTTPConnection("127.0.0.1", PORT["b"], timeout=50)
        c.sock = socket.create_connection(("127.0.0.1", PORT["b"]), 50); c.sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 65536)
        c.request("GET", url, headers={"Range": rng}); return c.getresponse()
    r = get("bytes=0-"); r.read(300000); n = len(log("b")); sh("docker", "kill", "mfe2e-a")
    try: got = 300000 + len(r.read()); cut = got < film_size(film)
    except Exception: cut = True
    check(cut and "connection lost while streaming" in (until(lambda: log("b")[n:] if "MergerFin stream failed" in log("b")[n:] else "", 10) or ""), "A coupé en pleine lecture : connexion fermée net, échec journalisé")
    n = len(log("b")); t = time.time(); r = get("bytes=0-99"); r.read()
    check(r.status >= 500 and time.time() - t < 15 and "MergerFin stream failed" in log("b")[n:], f"A éteint : erreur {r.status} en {time.time() - t:.1f} s, journalisée")
    sh("docker", "start", "mfe2e-a"); login()
    n = len(log("b")); sh("docker", "pause", "mfe2e-a"); t = time.time()
    try: r = get("bytes=0-99"); r.read(); st = r.status
    finally: sh("docker", "unpause", "mfe2e-a")
    check(st >= 500 and 25 < time.time() - t < 45 and "no answer after" in log("b")[n:].replace('"', ""), f"A figé : abandon en {time.time() - t:.0f} s au lieu d'attendre sans fin")
    r = get("bytes=0-99"); check(r.status == 206 and len(r.read()) == 100, "A de retour : la lecture repart sans rien redémarrer")
def film_size(_): return os.path.getsize(f"{W}/a/media/Films/Film Test (2020)/Film Test (2020).mkv")

def images():
    ea = sorted(items("a", "Episode"), key=lambda i: i["Path"]); root = f"{W}/b/config/mergerfin-strm/Shows"
    thumbs = lambda: sorted(f for d in os.walk(root) for f in d[2] if f.endswith("-thumb.jpg"))
    png = sh("docker", "exec", "mfe2e-a", "sh", "-c", "/usr/lib/jellyfin-ffmpeg/ffmpeg -loglevel error -y -f lavfi -i testsrc2=size=600x900 -frames:v 1 /tmp/p.png && base64 -w0 /tmp/p.png").stdout
    import urllib.request
    def upload(i, kind): urllib.request.urlopen(urllib.request.Request(f"http://127.0.0.1:{PORT['a']}/Items/{i}/Images/{kind}", data=png.encode(), headers={"Content-Type": "image/png", "Authorization": f'MediaBrowser Token="{p.tok["a"]}"'}))
    season = call("a", f"/Items?ids={ea[0]['Id']}")["Items"][0]["SeasonId"]
    for e in ea[:2]: call("a", f"/Items/{e['Id']}/Images/Primary", method="DELETE")
    upload(ea[0]["Id"], "Thumb"); upload(season, "Primary")
    for e in items("b", "Episode"):
        if e["ImageTags"].get("Primary"): call("b", f"/Items/{e['Id']}/Images/Primary", method="DELETE")
    sh("docker", "exec", "mfe2e-b", "sh", "-c", "find /config/mergerfin-strm -name '*-thumb.jpg' -delete"); restart("b")
    call("b", "/MergerFin/Sync?mode=full", method="POST")
    check(bool(until(lambda: len(thumbs()) == 3 and all(e["ImageTags"].get("Primary") for e in items("b", "Episode")), 50)), "vignettes : repli sur Thumb puis sur l'affiche de la saison")
    refreshed = log("b").count("MergerFin reused"); call("b", "/MergerFin/Sync?mode=local", method="POST"); time.sleep(8)
    check(log("b").count("MergerFin reused") == refreshed, "vignettes : rien n'est retéléchargé ensuite")
    # a real removal and a real addition on A are still announced
    old = f"/media/Series/Serie Test [tmdbid-999999]/Season 01/Serie Test S01E03.mkv"
    sh("docker", "exec", "mfe2e-a", "mv", old, old.replace("E03", "E04")); call("a", "/Library/Refresh", method="POST")
    ok = until(lambda: any("E04" in e["Path"] for e in items("b", "Episode")) and not any("E03" in f for f in thumbs()), 110)
    names = sorted(f for d in os.walk(root) for f in d[2] if f.endswith(".strm"))
    check(bool(ok) and not any("E03" in n for n in names), "ajout et retrait réels annoncés ; .strm et vignette de l'ancien épisode supprimés")

def segments():
    e = sorted(items("b", "Episode"), key=lambda i: i["Path"])[0]; seg = lambda: [(x["Type"], x["StartTicks"], x["EndTicks"]) for x in call("b", f"/MediaSegments/{e['Id']}")["Items"]]
    before = seg(); sh("docker", "stop", "-t", "2", "mfe2e-a"); sh("docker", "restart", "mfe2e-b"); time.sleep(3)
    until(lambda: call("b", "/System/Info/Public"), 60); p.tok["b"] = until(lambda: call("b", "/Users/AuthenticateByName", {"Username": "admin", "Pw": "e2e-pass"}, token="")["AccessToken"], 40)
    t = time.time(); task("b", "TaskExtractMediaSegments")
    check(bool(before) and seg() == before, f"segments : conservés quand A est éteint (tâche finie en {time.time() - t:.0f} s)")
    sh("docker", "start", "mfe2e-a"); login()

if __name__ == "__main__":
    login()
    for part in sys.argv[2:]:
        print(f"--- {part}", flush=True); t = time.time()
        try: {"play": play, "stream": stream, "images": images, "segments": segments}[part]()
        except Exception as e: import traceback; traceback.print_exc(limit=-2); check(False, f"{part} : interrompu ({e})")
        print(f"     ({time.time() - t:.0f} s)")
    print("\nTOUT EST BON" if not p.fails else f"\n{p.fails} ÉCHEC(S)"); sys.exit(p.fails)
