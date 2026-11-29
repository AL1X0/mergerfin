#!/bin/bash
# Two throwaway Jellyfin servers (a = "Alix-test", b = "Belka-test") with the patched MergerFin.
set -e
E=$(cd "$(dirname "$0")" && pwd)
DIST=$1
docker rm -f mfe2e-a mfe2e-b >/dev/null 2>&1 || true
docker network create mfe2e >/dev/null 2>&1 || true
sudo_rm() { docker run --rm -v "$E":/e alpine rm -rf "/e/$1"; }
sudo_rm a; sudo_rm b
for s in a b; do
  mkdir -p $E/$s/config/plugins $E/$s/media/movies
  cp -r $DIST/MergerFin_* $E/$s/config/plugins/
done
mkdir -p $E/b/config/mergerfin-strm/Movies
docker run -d --name mfe2e-a --network mfe2e --network-alias a -p 127.0.0.1:18096:8096 -v $E/a/config:/config -v $E/a/media:/media jellyfin/jellyfin:latest >/dev/null
docker run -d --name mfe2e-b --network mfe2e --network-alias b -p 127.0.0.1:18097:8096 -v $E/b/config:/config -v $E/b/media:/media jellyfin/jellyfin:latest >/dev/null
# small test videos on A
mk() { docker exec mfe2e-a sh -c "mkdir -p \"/media/movies/$1\" && /usr/lib/jellyfin-ffmpeg/ffmpeg -loglevel error -y -f lavfi -i testsrc=duration=6:size=640x360:rate=24 -f lavfi -i sine=duration=6 -c:v libx264 -c:a aac -shortest \"/media/movies/$1/$2\""; }
sleep 3
mk "Big Buck Bunny (2008)" "Big Buck Bunny (2008).mkv"
mk "MOVI001" "MOVI001.mkv"
echo setup-done
