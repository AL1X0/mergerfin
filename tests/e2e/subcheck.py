"""Compare subtitle timing served natively by A and through MergerFin by B."""
import json, re, subprocess, sys, time, urllib.request

SRV = {"A": ("http://127.0.0.1:18096", open("Alix-test.token").read().strip()),
       "B": ("http://127.0.0.1:18097", open("Belka-test.token").read().strip())}

def call(who, path, body=None, raw=False):
    base, tok = SRV[who]
    req = urllib.request.Request(base + path, data=json.dumps(body).encode() if body is not None else None,
        headers={"Authorization": f'MediaBrowser Token="{tok}"', "Content-Type": "application/json"},
        method="POST" if body is not None else "GET")
    data = urllib.request.urlopen(req, timeout=120).read()
    return data if raw else json.loads(data)

def find(who, name):
    for _ in range(60):
        items = call(who, f"/Items?Recursive=true&IncludeItemTypes=Movie&SearchTerm={urllib.parse.quote(name)}")["Items"]
        if items:
            return items[0]["Id"]
        time.sleep(3)
    sys.exit(f"{name} not found on {who}")

def cues(text):
    """[(start_seconds, text)] from SRT or VTT."""
    out = []
    for m in re.finditer(r"(\d+):(\d\d):(\d\d)[.,](\d{3}) --> [^\n]*\n(T=\d+)", text):
        h, mi, s, ms, t = m.groups()
        out.append((int(h) * 3600 + int(mi) * 60 + int(s) + int(ms) / 1000, t))
    return out

def subtitle_streams(who, item):
    uid = call(who, "/Users")[0]["Id"]
    info = call(who, f"/Items/{item}/PlaybackInfo?UserId={uid}", {"UserId": uid})
    ms = info["MediaSources"][0]
    return ms["Id"], [s for s in ms["MediaStreams"] if s["Type"] == "Subtitle"]

def hls(who, item, start_s):
    """Transcode (h264/ts HLS, subtitles as HLS vtt) starting at start_s; return effective cue times."""
    uid = call(who, "/Users")[0]["Id"]
    profile = {
        "MaxStreamingBitrate": 2000000,
        "DirectPlayProfiles": [],
        "TranscodingProfiles": [{"Container": "ts", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac",
                                 "Protocol": "hls", "Context": "Streaming", "BreakOnNonKeyFrames": True}],
        "SubtitleProfiles": [{"Format": "vtt", "Method": "Hls"}],
        "CodecProfiles": [], "ContainerProfiles": [],
    }
    msid, subs = subtitle_streams(who, item)
    info = call(who, f"/Items/{item}/PlaybackInfo?UserId={uid}", {
        "UserId": uid, "DeviceProfile": profile, "StartTimeTicks": int(start_s * 1e7),
        "SubtitleStreamIndex": subs[0]["Index"], "EnableDirectPlay": False, "EnableDirectStream": False,
        "MediaSourceId": msid, "AutoOpenLiveStream": True})
    ms = info["MediaSources"][0]
    url = ms.get("TranscodingUrl")
    if not url:
        return f"no transcoding url (direct={ms.get('SupportsDirectPlay')})"
    master = call(who, url, raw=True).decode()
    main = [l for l in master.splitlines() if l and not l.startswith("#")][0]
    sub_pl = re.search(r'TYPE=SUBTITLES.*?URI="([^"]+)"', master)
    base_dir = url.split("?")[0].rsplit("/", 1)[0]
    main_pl = call(who, f"{base_dir}/{main}", raw=True).decode()
    seg = [l for l in main_pl.splitlines() if l and not l.startswith("#")][0]
    seg_bytes = None
    for _ in range(30):
        try:
            seg_bytes = call(who, f"{base_dir}/{seg}", raw=True); break
        except Exception:
            time.sleep(2)
    open(f"seg_{who}.ts", "wb").write(seg_bytes)
    pts = float(subprocess.run(["docker", "run", "--rm", "-v", f"{__import__('os').getcwd()}:/e", "--entrypoint",
        "/usr/lib/jellyfin-ffmpeg/ffprobe", "jellyfin/jellyfin:latest", "-v", "error", "-select_streams", "v:0",
        "-show_entries", "packet=pts_time", "-read_intervals", "%+#1", "-of", "csv=p=0", f"/e/seg_{who}.ts"],
        capture_output=True, text=True).stdout.split()[0].strip(","))
    if not sub_pl:
        return "no subtitle playlist"
    from urllib.parse import urljoin
    spl_url = urljoin(url, sub_pl.group(1))
    spl = call(who, spl_url, raw=True).decode()
    sseg = [l for l in spl.splitlines() if l and not l.startswith("#")][0]
    vtt = call(who, urljoin(spl_url, sseg), raw=True).decode()
    tmap = re.search(r"MPEGTS:(\d+),LOCAL:([\d:.]+)", vtt)
    mpegts = int(tmap.group(1)) / 90000 if tmap else 0.0
    # Player rule (HLS): cue shows at video time = cue_local - LOCAL + MPEGTS; relative to the first video frame:
    first = cues(vtt)[:3]
    rel = [round(c - pts + mpegts, 3) for c, _ in first]
    # Expected: a cue "T=x" must show (x - start_s) seconds after the first frame of a transcode started at start_s.
    return {"first_video_pts": pts, "timestamp_map": tmap.group(0) if tmap else None,
            "cues": [(t, r, round(int(t[2:]) - start_s, 3)) for (c, t), r in zip(first, rel)]}

print("=== waiting for the test movies on both servers")
for name in ("Sintel", "Tears of Steel"):
    a, b = find("A", name), find("B", name)
    print(f"\n##### {name}")
    for who, item in (("A", a), ("B", b)):
        msid, subs = subtitle_streams(who, item)
        print(f"  {who}: {len(subs)} subtitle stream(s): " + ", ".join(f"#{s['Index']} {s.get('Language')} ext={s.get('IsExternal')} {s.get('DeliveryMethod')}" for s in subs))
        if not subs:
            continue
        srt = call(who, f"/Videos/{item}/{msid}/Subtitles/{subs[0]['Index']}/0/Stream.srt", raw=True).decode()
        print(f"     full file   : first cues {cues(srt)[:3]}")
        try:
            print(f"     HLS @30s    : {hls(who, item, 30)}")
        except Exception as e:
            print(f"     HLS @30s    : ERROR {e}")
