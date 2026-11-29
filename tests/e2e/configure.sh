#!/bin/bash
set -e
E=$(cd "$(dirname "$0")" && pwd)
H='Authorization: MediaBrowser Client="e2e", Device="e2e", DeviceId="e2e", Version="1"'
PID=7f3b9c42-6a1e-4b8d-9e2a-5c1f8a3d7b01
wait_up() { for i in $(seq 1 90); do curl -sf "http://127.0.0.1:$1/System/Info/Public" >/dev/null && return 0; sleep 2; done; echo "server $1 not up"; exit 1; }
setup() { # port name
  local P=$1 N=$2
  wait_up $P
  for i in $(seq 1 60); do curl -sf -X POST "http://127.0.0.1:$P/Startup/Configuration" -H "$H" -H 'Content-Type: application/json' -d "{\"ServerName\":\"$N\",\"UICulture\":\"fr-FR\",\"MetadataCountryCode\":\"FR\",\"PreferredMetadataLanguage\":\"fr\"}" >/dev/null && break; sleep 2; done
  curl -sf "http://127.0.0.1:$P/Startup/User" -H "$H" >/dev/null || true
  curl -sf -X POST "http://127.0.0.1:$P/Startup/User" -H "$H" -H 'Content-Type: application/json' -d '{"Name":"admin","Password":"e2e-pass"}' >/dev/null
  curl -sf -X POST "http://127.0.0.1:$P/Startup/Complete" -H "$H" >/dev/null
  local TOK=$(curl -sf -X POST "http://127.0.0.1:$P/Users/AuthenticateByName" -H "$H" -H 'Content-Type: application/json' -d '{"Username":"admin","Pw":"e2e-pass"}' | python3 -c 'import sys,json;print(json.load(sys.stdin)["AccessToken"])')
  echo "$TOK" > $E/$N.token
  curl -sf -X POST "http://127.0.0.1:$P/Auth/Keys?app=mergerfin" -H "Authorization: MediaBrowser Token=\"$TOK\"" >/dev/null
  curl -sf "http://127.0.0.1:$P/Auth/Keys" -H "Authorization: MediaBrowser Token=\"$TOK\"" | python3 -c 'import sys,json;print(json.load(sys.stdin)["Items"][0]["AccessToken"])' > $E/$N.apikey
}
setup 18096 Alix-test
setup 18097 Belka-test
TA=$(cat $E/Alix-test.token); TB=$(cat $E/Belka-test.token)
KA=$(cat $E/Alix-test.apikey); KB=$(cat $E/Belka-test.apikey)
LIB='{"LibraryOptions":{"EnableRealtimeMonitor":false,"EnableInternetProviders":true}}'
curl -sf -X POST "http://127.0.0.1:18096/Library/VirtualFolders?name=Films&collectionType=movies&paths=%2Fmedia%2Fmovies&refreshLibrary=true" -H "Authorization: MediaBrowser Token=\"$TA\"" -H 'Content-Type: application/json' -d "$LIB"
curl -sf -X POST "http://127.0.0.1:18097/Library/VirtualFolders?name=Films%20amis&collectionType=movies&paths=%2Fconfig%2Fmergerfin-strm%2FMovies&refreshLibrary=true" -H "Authorization: MediaBrowser Token=\"$TB\"" -H 'Content-Type: application/json' -d "$LIB"
# plugin configs: each server points to the other
conf() { # port token peerName peerUrl peerKey strmPath
  curl -sf "http://127.0.0.1:$1/Plugins/$PID/Configuration" -H "Authorization: MediaBrowser Token=\"$2\"" | python3 -c "
import sys,json
c=json.load(sys.stdin)
c['Servers']=[{'Id':'peer$3','Name':'$3','BaseUrl':'$4','ApiKey':'$5','AccessToken':'','Priority':100,'StreamMode':'proxy','Enabled':True,'LibraryMappings':[],'PublicUrl':'http://127.0.0.1:$7'}]
c['StrmOutputPath']='$6'
print(json.dumps(c))" > $E/conf.json
  curl -sf -X POST "http://127.0.0.1:$1/Plugins/$PID/Configuration" -H "Authorization: MediaBrowser Token=\"$2\"" -H 'Content-Type: application/json' -d @$E/conf.json
}
conf 18096 "$TA" Belka http://b:8096 "$KB" "" 18097
conf 18097 "$TB" Alix http://a:8096 "$KA" /config/mergerfin-strm 18096
echo configured
