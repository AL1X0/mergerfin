#!/usr/bin/env python3
"""Playback, ranges, segments and episode images between two throwaway Jellyfin servers.

  playback.py <dist folder> <folder with real Intro Skipper / Playback Reporting plugins> <work folder on disk>

a owns the files; b plays them through MergerFin. Containers are removed at the end (KEEP=1 to keep them).
"""
import hashlib, http.client, json, os, shutil, subprocess, sys, threading, time, urllib.error, urllib.request

DIST, PLUGINS, W = ([os.path.abspath(p) for p in sys.argv[1:4]] + [""] * 3)[:3]
IMG = "jellyfin/jellyfin:latest"
PORT = {"a": 18096, "b": 18097}
PID = "7f3b9c42-6a1e-4b8d-9e2a-5c1f8a3d7b01"
ISID = "c83d86bb-a1e0-4c35-a113-e2101cf4ee6b"
tok, key, fails = {}, {}, 0

def sh(*c, **k): return subprocess.run(c, capture_output=True, text=True, **k)
def check(ok, name):
    global fails
    print(("OK   " if ok else "FAIL ") + name, flush=True); fails += not ok
def call(s, path, body=None, method=None, token=None, raw=False):
    t = token or tok.get(s)
    auth = f'MediaBrowser Client="e2e", Device="{("TV" if token else "PC")}", DeviceId="{("tv" if token else "pc")}", Version="1"' + (f', Token="{t}"' if t else "")
    r = urllib.request.Request(f"http://127.0.0.1:{PORT[s]}{path}", data=json.dumps(body).encode() if body is not None else (b"" if method == "POST" else None),
                               headers={"Authorization": auth, "Content-Type": "application/json"}, method=method or ("POST" if body is not None else "GET"))
    d = urllib.request.urlopen(r, timeout=60).read()
    return d if raw else (json.loads(d) if d else None)
def until(f, secs=60, step=1):
    end = time.time() + secs
    while time.time() < end:
        try:
            v = f()
            if v: return v
        except Exception: pass
        time.sleep(step)
    return None
def items(s, kind): return call(s, f"/Items?Recursive=true&IncludeItemTypes={kind}&Fields=Path")["Items"]
def log(s): return sh("docker", "logs", f"mfe2e-{s}").stdout
def cleanup():
    sh("docker", "rm", "-f", "mfe2e-a", "mfe2e-b"); sh("docker", "network", "rm", "mfe2e")
    if os.path.isdir(W): sh("docker", "run", "--rm", "-v", f"{W}:/w", "alpine", "sh", "-c", "rm -rf /w/a /w/b")

def boot(s, name):
    until(lambda: call(s, "/System/Info/Public"), 90)
    until(lambda: call(s, "/Startup/Configuration", {"ServerName": name, "UICulture": "fr", "MetadataCountryCode": "FR", "PreferredMetadataLanguage": "fr"}) is None or True, 60)
    call(s, "/Startup/User"); call(s, "/Startup/User", {"Name": "admin", "Password": "e2e-pass"}); call(s, "/Startup/Complete", method="POST")
    tok[s] = call(s, "/Users/AuthenticateByName", {"Username": "admin", "Pw": "e2e-pass"})["AccessToken"]
    call(s, "/Auth/Keys?app=mergerfin", method="POST"); key[s] = call(s, "/Auth/Keys")["Items"][0]["AccessToken"]
    call(s, "/Users/New", {"Name": "thomas", "Password": "e2e-pass"})

def configure(s, peer, strm):
    c = call(s, f"/Plugins/{PID}/Configuration")
    c["Servers"] = [{"Id": "peer" + peer, "Name": peer.upper(), "BaseUrl": f"http://{peer}:8096", "ApiKey": key[peer], "Priority": 100, "StreamMode": "proxy", "Enabled": True, "LibraryMappings": []}]
    c["StrmOutputPath"] = strm; c["ExcludeFromIntroSkipper"] = False
    call(s, f"/Plugins/{PID}/Configuration", c)
def library(s, name, kind, path):
    call(s, f"/Library/VirtualFolders?name={name}&collectionType={kind}&paths={path}&refreshLibrary=false",
         {"LibraryOptions": {"EnableRealtimeMonitor": False, "EnableInternetProviders": False}})
def task(s, name):
    t = [x for x in call(s, "/ScheduledTasks") if x["Key"] == name or name in x["Name"]][0]["Id"]
    call(s, f"/ScheduledTasks/Running/{t}", method="POST"); time.sleep(1)
    until(lambda: call(s, f"/ScheduledTasks/{t}")["State"] == "Idle", 90)

def main():
    cleanup()
    for s in "ab":
        os.makedirs(f"{W}/{s}/config/plugins", exist_ok=True)
        for d in [DIST + "/" + x for x in os.listdir(DIST) if x.startswith("MergerFin_")] + [PLUGINS + "/" + x for x in os.listdir(PLUGINS)]:
            shutil.copytree(d, f"{W}/{s}/config/plugins/{os.path.basename(d)}")
    os.makedirs(f"{W}/a/media/Films/Film Test (2020)"); os.makedirs(f"{W}/a/media/Films/Film Partage (2022) [tmdbid-999998]"); os.makedirs(f"{W}/b/media/Local/Film Partage (2022) [tmdbid-999998]"); os.makedirs(f"{W}/a/media/Series/Serie Test [tmdbid-999999]/Season 01")
    for d in ("Movies", "Shows"): os.makedirs(f"{W}/b/config/mergerfin-strm/{d}")
    meta = ";FFMETADATA1\n" + "".join(f"[CHAPTER]\nTIMEBASE=1/1\nSTART={a}\nEND={b}\ntitle={t}\n" for a, b, t in ((0, 5, "Debut"), (5, 35, "Intro"), (35, 90, "Episode")))
    open(f"{W}/a/media/chap.txt", "w").write(meta)
    gen = "F=/usr/lib/jellyfin-ffmpeg/ffmpeg; $F -loglevel error -y -f lavfi -i testsrc2=duration=90:size=640x360:rate=24 -f lavfi -i sine=duration=90 -c:v libx264 -preset ultrafast -b:v 3M -c:a aac '/m/Films/Film Test (2020)/Film Test (2020).mkv'; " \
          "for n in 1 2 3; do $F -loglevel error -y -i '/m/Films/Film Test (2020)/Film Test (2020).mkv' -i /m/chap.txt -map 0 -map_metadata 1 -map_chapters 1 -c copy \"/m/Series/Serie Test [tmdbid-999999]/Season 01/Serie Test S01E0$n.mkv\"; done"
    sh("docker", "run", "--rm", "-v", f"{W}/a/media:/m", "--entrypoint", "sh", IMG, "-c", gen)
    film = f"{W}/a/media/Films/Film Test (2020)/Film Test (2020).mkv"
    for d in ("a/media/Films", "b/media/Local"):
        shutil.copy(film, f"{W}/{d}/Film Partage (2022) [tmdbid-999998]/Film Partage (2022).mkv")
    sh("docker", "network", "create", "mfe2e")
    for s in "ab":
        sh("docker", "run", "-d", "--name", f"mfe2e-{s}", "--memory", "600m", "--network", "mfe2e", "--network-alias", s, "-p", f"127.0.0.1:{PORT[s]}:8096",
           "-v", f"{W}/{s}/config:/config", "-v", f"{W}/{s}/media:/media", IMG)
    ts = [threading.Thread(target=boot, args=x) for x in (("a", "A-test"), ("b", "B-test"))]
    [t.start() for t in ts]; [t.join() for t in ts]
    for s in "ab":
        sc = call(s, "/System/Configuration"); sc["MinResumeDurationSeconds"] = 0; call(s, "/System/Configuration", sc)  # 90 s test movie
    configure("a", "b", ""); configure("b", "a", "/config/mergerfin-strm")
    library("a", "Films", "movies", "/media/Films"); library("a", "Series", "tvshows", "/media/Series")
    call("a", "/Library/Refresh", method="POST")
    # ids on the owner so both sides match without internet; runtimes and stills come from its scan
    until(lambda: len(items("a", "Episode")) == 3 and all(i.get("RunTimeTicks") and i["ImageTags"].get("Primary") for i in items("a", "Episode") + items("a", "Movie")), 90)
    task("a", "Detect and Analyze Media Segments")
    ep_a = sorted(items("a", "Episode"), key=lambda i: i["Path"])[0]; mv_a = [i for i in items("a", "Movie") if "Film Test" in i["Path"]][0]
    seg_a = until(lambda: call("a", f"/MediaSegments/{ep_a['Id']}", token=key["a"])["Items"], 20)
    print("     segments chez A :", [(x["Type"], x["StartTicks"] // 10**7, x["EndTicks"] // 10**7) for x in seg_a or []])

    library("b", "Local", "movies", "/media/Local"); call("b", "/Library/Refresh", method="POST")
    until(lambda: items("b", "Movie"), 40); until(lambda: call("b", "/ScheduledTasks?isHidden=false") and not any(t["State"] == "Running" for t in call("b", "/ScheduledTasks")), 40)
    library("b", "Films", "movies", "/config/mergerfin-strm/Movies"); library("b", "Series", "tvshows", "/config/mergerfin-strm/Shows")
    call("b", "/MergerFin/Sync?mode=full", method="POST")
    ok = until(lambda: len(items("b", "Episode")) == 3 and len(items("b", "Movie")) == 2, 60)
    check(bool(ok), "synchro : films et 3 épisodes chez B")
    ep_b = sorted(items("b", "Episode"), key=lambda i: i["Path"])[0]; mv_b = [i for i in items("b", "Movie") if "Film Test" in i["Path"]][0]

    # --- Intro Skipper: first the real failure, then the fix
    call("b", "/MergerFin/Sync?mode=local", method="POST")
    check(bool(until(lambda: all(i.get("RunTimeTicks") for i in items("b", "Episode") + items("b", "Movie")), 30)), "durées : connues chez B, même sans identifiant TMDb")
    task("b", "Detect and Analyze Media Segments"); n = log("b").count("Chromaprint returned 0")
    check(n > 0, f"Intro Skipper : panne reproduite sans l'exclusion ({n} avertissements)")
    c = call("b", f"/Plugins/{PID}/Configuration"); c["ExcludeFromIntroSkipper"] = True; call("b", f"/Plugins/{PID}/Configuration", c)
    call("b", "/MergerFin/Sync?mode=local", method="POST")
    until(lambda: call("b", f"/Plugins/{ISID}/Configuration")["PathExclusions"], 15)
    check(call("b", f"/Plugins/{ISID}/Configuration")["PathExclusions"] == ["/config/mergerfin-strm"], "Intro Skipper : dossier .strm exclu chez B")
    task("b", "Detect and Analyze Media Segments")
    check(log("b").count("Chromaprint returned 0") == n and "Enumerating library Local" in log("b").replace('"', ""), "Intro Skipper : plus aucune analyse des .strm, bibliothèques locales toujours parcourues")
    task("b", "TaskExtractMediaSegments")
    seg_b = call("b", f"/MediaSegments/{ep_b['Id']}")["Items"]
    strip = lambda l: sorted((x["Type"], x["StartTicks"], x["EndTicks"]) for x in l or [])
    check(bool(seg_a) and strip(seg_a) == strip(seg_b), "segments : intro de A disponible chez B, identique")

    # --- episode images (no internet provider here, so every .strm episode lacks one)
    call("b", "/MergerFin/Sync?mode=local", method="POST")
    check(bool(until(lambda: all(i["ImageTags"].get("Primary") for i in items("b", "Episode")), 45)), "vignettes : images des épisodes reprises de A")

    # --- direct play with ranges, exactly like a TV: b's /Videos/../stream
    ref = open(f"{W}/a/media/Films/Film Test (2020)/Film Test (2020).mkv", "rb").read(); size = len(ref)
    thomas = call("b", "/Users/AuthenticateByName", {"Username": "thomas", "Pw": "e2e-pass"}, token="")["AccessToken"]
    url = f"/Videos/{mv_b['Id']}/stream.mkv?static=true&mediaSourceId={mv_b['Id']}&ApiKey={thomas}"
    con = http.client.HTTPConnection("127.0.0.1", PORT["b"], timeout=30)
    def get(rng=None, method="GET", conn=None):
        c = conn or con; c.request(method, url, headers={"Range": rng} if rng else {}); return c.getresponse()
    r = get(method="HEAD"); r.read()
    check(r.status == 200 and r.getheader("Content-Length") == str(size) and r.getheader("Accept-Ranges") == "bytes", f"flux : HEAD annonce {size} octets et les Range")
    good, slow = True, 0
    for a, b in ((0, 1), (0, 65535), (size - 5000, size - 1), (size // 2, size // 2 + 500000), (1000, 2000), (size // 3, size // 3 + 99999)):
        t = time.time(); r = get(f"bytes={a}-{b}"); d = r.read(); slow = max(slow, time.time() - t)
        good &= r.status == 206 and d == ref[a:b + 1] and r.getheader("Content-Range") == f"bytes {a}-{b}/{size}" and r.getheader("Content-Length") == str(b - a + 1)
    check(good, f"flux : 6 Range successifs exacts sur une seule connexion (le plus lent {slow * 1000:.0f} ms)")
    # open-ended read, abandoned in the middle, then a jump: what a player does when seeking
    t = time.time()
    for k in range(8):
        c = http.client.HTTPConnection("127.0.0.1", PORT["b"], timeout=30); o = size * k // 9
        r = get(f"bytes={o}-", conn=c); d = r.read(200000); good &= r.status == 206 and d == ref[o:o + 200000]; c.close()
    check(good, f"flux : 8 sauts avec coupure du lecteur ({(time.time() - t) / 8 * 1000:.0f} ms par saut)")
    r = get(); h = hashlib.md5(r.read()).hexdigest()
    check(h == hashlib.md5(ref).hexdigest(), "flux : fichier complet identique")
    r = get(f"bytes={size + 10}-"); r.read(); check(r.status == 416, "flux : Range hors du fichier -> 416")
    check("range bytes=%d-: HTTP 416" % (size + 10) in log("b").replace('"', ""), "flux : échec amont journalisé avec code et durée")

    # --- playback reported as the matching user
    until(lambda: call("a", "/Users"), 10); before = len(log("a"))
    def play(ev, sec, paused=False):
        call("b", "/Sessions/Playing" + ev, {"ItemId": mv_b["Id"], "MediaSourceId": mv_b["Id"], "PlaySessionId": "ps1", "PositionTicks": int(sec * 1e7), "IsPaused": paused, "PlayMethod": "DirectPlay", "CanSeek": True}, token=thomas)
    sess = lambda: [x for x in call("a", "/Sessions") if x.get("NowPlayingItem")]
    play("", 1); s1 = until(sess, 10) or []
    check(len(s1) == 1 and s1[0].get("UserName") == "thomas", f"session chez A : {[(x.get('UserName'), x['Client'], x['DeviceName']) for x in s1]}")
    for k in range(6): time.sleep(1); play("/Progress", 20 + k * 6)       # seeks: sent at once
    time.sleep(1); s2 = sess()
    check(len(s2) == 1 and s2[0]["PlayState"]["PositionTicks"] >= 45e7, "session : toujours une seule, la position avance")
    play("/Stopped", 52); time.sleep(2)
    check(not sess(), "session : fermée à l'arrêt")
    la = log("a")[before:]
    check(la.count("started playback") == 1 and "User null" not in la and "User thomas started" in la.replace('"', ""), f"journal de A : {la.count('started playback')} ouverture, au nom de thomas")
    check("ArgumentOutOfRange" not in la, "Playback Reporting : aucune erreur chez A")
    uid = [u["Id"] for u in call("a", "/Users") if u["Name"] == "thomas"][0]
    ud = call("a", f"/Items?ids={mv_a['Id']}&userId={uid}")["Items"][0]["UserData"]
    check(ud["PlaybackPositionTicks"] == 52 * 10**7, "reprise de thomas enregistrée chez A")

    # --- a rescan of unchanged files must not wake the peers up
    before = len(log("a")); call("a", "/Library/Refresh", method="POST"); time.sleep(8)
    call("a", f"/Items/{ep_a['Id']}/Refresh?metadataRefreshMode=FullRefresh", method="POST"); time.sleep(24)
    check("MergerFin announced" not in log("a")[before:], "annonces : aucune pour des fichiers inchangés")
    errs = [l for s in "ab" for l in log(s).splitlines() if "[ERR]" in l]
    print("     erreurs dans les journaux :", len(errs), *errs[:4], sep="\n       " if errs else " ")

if __name__ == "__main__":
    try:
        main()
    finally:
        if not os.environ.get("KEEP"): cleanup()
    json.dump({"tok": tok, "key": key}, open(f"{W}/tokens.json", "w"))
    print("\nTOUT EST BON" if not fails else f"\n{fails} ÉCHEC(S)"); sys.exit(fails)
