#!/usr/bin/env python3
"""Servers on different versions:  mixed.py <work> <old MergerFin_x folder> <new MergerFin_x folder>  (after KEEP=1 playback.py)"""
import os, shutil, sys, time
sys.argv, (W, OLD, NEW) = sys.argv[:1], [os.path.abspath(x) for x in sys.argv[1:4]]
sys.argv += [W]
import edge, playback as p
from edge import call, check, items, log, sh, until, find, playing, user_data, login, PID

def version(**which):
    for s, src in which.items():
        for d in os.listdir(f"{W}/{s}/config/plugins"):
            if d.startswith("MergerFin_"): dst = f"{W}/{s}/config/plugins/{d}"
        shutil.copy(src + "/Jellyfin.Plugin.MergerFin.dll", dst)
    edge.restart(*which)
def watch(seconds):
    """`seconds` of steady playback on b (reported every second); returns a's log for that time."""
    th = call("b", "/Users/AuthenticateByName", {"Username": "thomas", "Pw": "e2e-pass"}, token="")["AccessToken"]; film = find("b", "Movie", "Film Test")
    def ev(e, sec): call("b", "/Sessions/Playing" + e, {"ItemId": film["Id"], "MediaSourceId": film["Id"], "PlaySessionId": "m%d" % n, "PositionTicks": int(sec * 1e7), "PlayMethod": "DirectPlay"}, token=th)
    n = len(log("a")); ev("", 0)
    for k in range(1, seconds + 1): time.sleep(1); ev("/Progress", k)
    seen = len(playing()); ev("/Stopped", 40); a_film = find("a", "Movie", "Film Test")["Id"]
    ok = until(lambda: user_data(a_film)["PlaybackPositionTicks"] == 40 * 10**7 and not playing(), 12)
    return log("a")[n:], seen, bool(ok)

login()
sync = lambda: (call("b", "/MergerFin/Sync?mode=quick", method="POST"), time.sleep(8), call("b", "/MergerFin/Status")["servers"][0])[2]
version(a=OLD)
st = sync(); check(st["online"] and not st.get("lastError"), "B en 0.1.20, A en 0.1.19 : synchro OK")
l, seen, ok = watch(21)
check(seen == 1 and l.count("started playback") <= 3, f"B 0.1.20 / A 0.1.19 : {l.count('started playback')} ouverture(s) en 21 s")
check(ok, "B 0.1.20 / A 0.1.19 : reprise enregistrée pour thomas, session fermée")
cfg_new = call("b", f"/Plugins/{PID}/Configuration")
version(a=NEW, b=OLD)
st = sync(); check(st["online"] and not st.get("lastError"), "B en 0.1.19, A en 0.1.20 : synchro OK")
l, seen, ok = watch(8); check(seen == 1, "B 0.1.19 / A 0.1.20 : lecture visible chez A comme avant")
c = call("b", f"/Plugins/{PID}/Configuration"); call("b", f"/Plugins/{PID}/Configuration", c)       # saved by 0.1.19: new settings are gone from the file
version(b=NEW); c = call("b", f"/Plugins/{PID}/Configuration")
check(c["Servers"] == cfg_new["Servers"] and c["StrmOutputPath"] == cfg_new["StrmOutputPath"] and c["UseRemoteEpisodeImages"] and c["ExcludeFromIntroSkipper"], "mise à jour depuis une config 0.1.19 : serveurs gardés, nouveaux réglages actifs")
n = len(items("b", "Movie") + items("b", "Episode")); sync(); check(len(items("b", "Movie") + items("b", "Episode")) == n, "mise à jour : aucune fiche perdue ni recréée")
l, seen, ok = watch(7); check("User thomas started" in l.replace('"', "") and l.count("started playback") == 1 and ok, "les deux en 0.1.20 : retour au mode complet")
print("\nTOUT EST BON" if not p.fails else f"\n{p.fails} ÉCHEC(S)"); sys.exit(p.fails)
