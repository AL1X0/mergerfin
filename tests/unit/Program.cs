using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Jellyfin.Plugin.MergerFin.Configuration;
using Jellyfin.Plugin.MergerFin.Models;
using Jellyfin.Plugin.MergerFin.Services;
using Microsoft.Extensions.Logging.Abstractions;

int fails = 0;
void Check(bool ok, string name) { Console.WriteLine((ok ? "OK   " : "FAIL ") + name); if (!ok) fails++; }

// ---------- fake remote Jellyfin ----------
var handler = new FakeHandler();
var client = new UpstreamClient(new Factory(handler), NullLogger<UpstreamClient>.Instance);
var srv = new RemoteServerConfig { Id = "alix", Name = "Alix", BaseUrl = "http://alix", ApiKey = "k" };

// 1. paging is sorted and complete
handler.Total = 450; handler.Lie = false;
var items = await client.FetchAllItemsAsync(srv, ["Movie"], CancellationToken.None);
Check(items.Count == 450, "pagination : 450 items sur 3 pages");
Check(handler.Urls.All(u => u.Contains("SortBy=DateCreated")), "pagination : tri stable demandé");

// 2. partial listing throws instead of returning a short list
handler.Lie = true;
try { await client.FetchAllItemsAsync(srv, ["Movie"], CancellationToken.None); Check(false, "liste incomplète refusée"); }
catch (InvalidDataException) { Check(true, "liste incomplète refusée"); }

// ---------- sync service internals ----------
var svc = (CatalogSyncService)RuntimeHelpers.GetUninitializedObject(typeof(CatalogSyncService));
void Set(string f, object v) => typeof(CatalogSyncService).GetField(f, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(svc, v);
Set("_client", client); Set("_logger", NullLogger<CatalogSyncService>.Instance);
Set("_massRemovalStreak", new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase));
MethodInfo M(string n) => typeof(CatalogSyncService).GetMethod(n, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!;

IndexedRemoteSource Src(int i, string lib = "Films") => new()
{
    SourceId = "s" + i, ServerId = "alix", ServerName = "Alix", ItemType = "Movie", Title = "Film " + i,
    ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = i.ToString() }, RemoteLibraryName = lib
};
var cfg = new PluginConfiguration();
var prev100 = Enumerable.Range(1, 100).Select(i => Src(i)).ToList();

// 3. mass drop held for 2 syncs, applied on the 3rd
var guard = M("ApplyMassRemovalGuard");
var dropped = prev100.Take(10).ToList();
var errs = new List<string>();
var r1 = (List<IndexedRemoteSource>)guard.Invoke(svc, [cfg, srv, prev100, dropped, errs])!;
var r2 = (List<IndexedRemoteSource>)guard.Invoke(svc, [cfg, srv, prev100, dropped, errs])!;
var r3 = (List<IndexedRemoteSource>)guard.Invoke(svc, [cfg, srv, prev100, dropped, errs])!;
Check(r1.Count == 100 && r2.Count == 100 && r3.Count == 10, $"chute massive : retenue 2 fois puis appliquée ({r1.Count},{r2.Count},{r3.Count})");
Check(errs.Count == 2, "chute massive : signalée dans LastError");
var small = (List<IndexedRemoteSource>)guard.Invoke(svc, [cfg, srv, prev100, prev100.Take(90).ToList(), new List<string>()])!;
Check(small.Count == 90, "petite baisse (10 %) : appliquée tout de suite");

// 4. grace period
var grace = M("ApplyRemovalGrace");
var prev = new List<IndexedRemoteSource> { Src(1), Src(2), Src(3) };
var upgraded = Src(3); upgraded.SourceId = "s3-new";              // same film, new file
var g1 = (List<IndexedRemoteSource>)grace.Invoke(null, [cfg, prev, new List<IndexedRemoteSource> { Src(1), upgraded }])!;
Check(g1.Any(s => s.SourceId == "s2") && g1.First(s => s.SourceId == "s2").MissingSinceUtc != null, "disparu : gardé pendant le délai de grâce");
Check(!g1.Any(s => s.SourceId == "s3"), "remplacé (nouvelle copie) : l'ancienne part tout de suite");
prev[1].MissingSinceUtc = DateTime.UtcNow.AddHours(-3);
var g2 = (List<IndexedRemoteSource>)grace.Invoke(null, [cfg, prev, new List<IndexedRemoteSource> { Src(1) }])!;
Check(!g2.Any(s => s.SourceId == "s2"), "disparu depuis plus de 2 h : retiré");

// 5. remote unreachable: whole server fails (so the caller keeps last-known items)
var sync = M("SyncServerItemsAsync");
handler.Down = true;
try { await (Task<List<IndexedRemoteSource>>)sync.Invoke(svc, [srv, prev100, new List<string>(), null, new HashSet<string>(), CancellationToken.None])!; Check(false, "serveur injoignable : échec remonté (pas de repli global)"); }
catch (HttpRequestException) { Check(true, "serveur injoignable : échec remonté (pas de repli global)"); }
handler.Down = false;

// 6. one library fails: its last-known items are kept, the other library is fresh
handler.Total = 5; handler.Lie = false; handler.FailLibrary = "lib-series";
var libErrs = new List<string>();
var prevMixed = prev100.Take(3).Concat(new[] { Src(900, "Séries"), Src(901, "Séries") }).ToList();
var res = await (Task<List<IndexedRemoteSource>>)sync.Invoke(svc, [srv, prevMixed, libErrs, null, new HashSet<string>(), CancellationToken.None])!;
Check(res.Count(s => s.RemoteLibraryName == "Séries") == 2, "bibliothèque en échec : ses titres sont gardés");
Check(res.Count(s => s.RemoteLibraryName == "Films") == 5, "autre bibliothèque : synchronisée normalement");
Check(libErrs.Count == 1 && libErrs[0].Contains("Séries"), "bibliothèque en échec : visible dans LastError");

// 7. incremental fetch sends MinDateLastSaved
handler.Urls.Clear(); handler.FailLibrary = ""; handler.Total = 450;
var seen = new HashSet<string>();
await (Task<List<IndexedRemoteSource>>)sync.Invoke(svc, [srv, prev100, new List<string>(), DateTime.UtcNow.AddHours(-2), seen, CancellationToken.None])!;
Check(handler.Urls.Where(u => u.Contains("IncludeItemTypes=Movie")).All(u => u.Contains("MinDateLastSaved=")), "incrémental : seuls les changements sont demandés (MinDateLastSaved)");
Check(handler.Urls.Where(u => u.Contains("IncludeItemTypes=Series")).All(u => !u.Contains("MinDateLastSaved=")), "incrémental : les séries restent complètes (pour leurs identifiants)");
Check(seen.Count == 10, $"incrémental : éléments vus suivis ({seen.Count})");

// 8. sync request modes
var st = new ServerSyncState();
Check(SyncRequest.Auto().ModeFor("alix", st, "fp", 6) == SyncMode.Full, "mode : premier passage = complet");
st.LastFullUtc = DateTime.UtcNow.AddHours(-1); st.LastFetchStartUtc = DateTime.UtcNow.AddMinutes(-15); st.ConfigFingerprint = "fp";
Check(SyncRequest.Auto().ModeFor("alix", st, "fp", 6) == SyncMode.Incremental, "mode : ensuite incrémental");
Check(SyncRequest.Auto().ModeFor("alix", st, "fp2", 6) == SyncMode.Full, "mode : config du serveur changée = complet");
st.LastFullUtc = DateTime.UtcNow.AddHours(-7);
Check(SyncRequest.Auto().ModeFor("alix", st, "fp", 6) == SyncMode.Full, "mode : complet dû après 6 h");
st.LastFullUtc = DateTime.UtcNow.AddHours(-1);
Check(SyncRequest.LocalOnly().ModeFor("alix", st, "fp", 6) == SyncMode.None, "mode : local = aucun appel distant");
Check(SyncRequest.ForServer("antho").ModeFor("alix", st, "fp", 6) == SyncMode.None, "mode : annonce d'Antho ne touche pas Alix");
Check(SyncRequest.Full().ModeFor("alix", st, "fp", 6) == SyncMode.Full, "mode : bouton synchro complète");
var merged = SyncRequest.LocalOnly().Merge(SyncRequest.ForServer("alix", ["x1"])).Merge(SyncRequest.ForServer("antho", ["y1"]));
Check(merged.ServerIds!.SetEquals(["alix", "antho"]) && merged.Removed["alix"].Contains("x1") && merged.Removed["antho"].Contains("y1"), "file : demandes fusionnées");
Check(SyncRequest.ForServer("alix").Merge(SyncRequest.Auto()).ServerIds == null, "file : une synchro générale englobe le reste");

// 9. titles
Check(MovieIdentifier.CleanTitle("Twisters.mkv", 2024) == ("Twisters", (int?)2024), "titre : Twisters.mkv (2024) nettoyé");
Check(MovieIdentifier.CleanTitle("Blade Runner 2049", 2049).Year == null, "titre : année = nombre du titre écartée");
Check(MovieIdentifier.CleanTitle("Suicide.Squad.THEATRICAL", 2016).Title == "Suicide Squad", "titre : points et mots parasites retirés");
Check(MovieIdentifier.Similarity(MovieIdentifier.Normalize("Jurrasic World"), MovieIdentifier.Normalize("Jurassic World")) >= 0.85, "titre : faute de frappe acceptée");
Check(MovieIdentifier.Similarity(MovieIdentifier.Normalize("Toy Story 3"), MovieIdentifier.Normalize("Toy Story")) < 0.97, "titre : suite différente non confondue sans l'année");
Check(MovieIdentifier.ParseTmdbId("https://www.themoviedb.org/movie/718821-twisters") == "718821", "titre : lien TMDb accepté");

// 10. catalog rewritten only when content changes
var tmp = Path.Combine(Path.GetTempPath(), "mfstore" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmp);
var paths = System.Reflection.DispatchProxy.Create<MediaBrowser.Common.Configuration.IApplicationPaths, PathsProxy>(); ((PathsProxy)(object)paths).Data = tmp;
var store = new RemoteCatalogStore(paths, NullLogger<RemoteCatalogStore>.Instance);
var file = Path.Combine(tmp, "mergerfin", "catalog-index.json");
store.ReplaceAll(prev100.Take(5).ToList());
var t1 = File.GetLastWriteTimeUtc(file); Thread.Sleep(30);
store.ReplaceAll(prev100.Take(5).Reverse().ToList());
Check(File.GetLastWriteTimeUtc(file) == t1, "index : même contenu = fichier pas réécrit");
store.ReplaceAll(prev100.Take(6).ToList());
Check(File.GetLastWriteTimeUtc(file) > t1, "index : contenu changé = fichier réécrit");
var store2 = new RemoteCatalogStore(paths, NullLogger<RemoteCatalogStore>.Instance);
var t2 = File.GetLastWriteTimeUtc(file);
store2.ReplaceAll(prev100.Take(6).ToList());
Check(File.GetLastWriteTimeUtc(file) == t2 && store2.GetAllSources().Count == 6, "index : rechargé au démarrage sans réécriture");

// 11. old "Source: Alix" tags are recognized as ours once the prefix is "Source : "
var managed = typeof(CatalogSyncService).GetMethod("IsMergerFinManagedTag", BindingFlags.NonPublic | BindingFlags.Static)!;
var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Alix", "Antho" };
Check((bool)managed.Invoke(null, ["Source: Alix", "Source : ", names])!, "tags : ancien « Source: Alix » remplacé");
Check((bool)managed.Invoke(null, ["Source : Antho", "Source : ", names])!, "tags : nouveau « Source : Antho » reconnu");
Check(!(bool)managed.Invoke(null, ["blender", "Source : ", names])!, "tags : les tags normaux ne sont pas touchés");
Check(!(bool)managed.Invoke(null, ["Open Source: Alixir", "Source : ", names])!, "tags : un tag qui ressemble n'est pas touché");

// 12. which apps get "Source : …" in the synopsis (auto mode)
var match = typeof(Jellyfin.Plugin.MergerFin.Api.PlaybackInfoFixFilter).GetMethod("MatchesClientList", BindingFlags.NonPublic | BindingFlags.Static)!;
var list = new PluginConfiguration().OverviewClients;
bool Ov(string c) => (bool)match.Invoke(null, [c, list])!;
Check(Ov("Swiftfin iOS") && Ov("Swiftfin iPadOS") && Ov("Streamyfin") && Ov("Fladder") && Ov("Jellyfin Android TV") && Ov("OptiFin"), "clients : apps natives -> résumé");
Check(!Ov("Jellyfin Web") && !Ov("Jellyfin iOS") && !Ov("Jellyfin for WebOS") && !Ov("Jellyfin Android") && !Ov("Jellyfin Media Player"), "clients : apps à interface web -> pastille");
Check(!Ov("Beflix") && !Ov("MergerFin Plugin") && !Ov("Jellyseerr") && !Ov(""), "clients : outils et inconnus -> résumé intact");

// 13. stream proxy: only promise ranges that work
var ctrl = typeof(Jellyfin.Plugin.MergerFin.Api.MergerFinController);
string? Ar(int code, string? range) => (string?)ctrl.GetMethod("AcceptRangesFor", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [code, range]);
Check(Ar(206, "bytes=5-") == "bytes" && Ar(200, null) == "bytes" && Ar(200, "bytes=5-") == "none" && Ar(416, "bytes=5-") == null, "flux : Accept-Ranges ne ment pas");

// 14. segments copied from the remote server
var conv = (List<MediaBrowser.Model.MediaSegments.MediaSegmentDto>)typeof(MergerFinSegmentProvider).GetMethod("Convert", BindingFlags.NonPublic | BindingFlags.Static)!
    .Invoke(null, [new[] { new RemoteMediaSegment { Type = "Intro", StartTicks = 10, EndTicks = 20 }, new RemoteMediaSegment { Type = "Outro", StartTicks = 30, EndTicks = 30 }, new RemoteMediaSegment { Type = "Nouveau", StartTicks = 1, EndTicks = 2 } }, Guid.NewGuid()])!;
Check(conv.Count == 1 && conv[0].StartTicks == 10 && conv[0].EndTicks == 20, "segments : intro reprise, vide et type inconnu écartés");

// 15. Intro Skipper exclusion
var add = typeof(IntroSkipperBridge).GetMethod("AddExclusion", BindingFlags.NonPublic | BindingFlags.Static)!;
var excl = new System.Collections.ObjectModel.Collection<string> { "/media/autre" };
Check((bool)add.Invoke(null, [excl, "/config/mergerfin-strm/"])! && !(bool)add.Invoke(null, [excl, "/config/mergerfin-strm"])! && excl.Count == 2, "Intro Skipper : dossier ajouté une seule fois");
Check(!(bool)add.Invoke(null, [excl, "  "])! && excl.Count == 2, "Intro Skipper : rien sans dossier .strm");

// 16. announcements: a re-save without change is not a change
var fp = typeof(PeerAnnounceService).GetMethod("Fingerprint", BindingFlags.NonPublic | BindingFlags.Static)!;
var film = new MediaBrowser.Controller.Entities.Movies.Movie { Path = "/m/a.mkv", Name = "A" };
film.ProviderIds["Tmdb"] = "1";
var f1 = (int)fp.Invoke(null, [film])!; film.Overview = "nouveau résumé"; film.DateLastSaved = DateTime.UtcNow;
var f2 = (int)fp.Invoke(null, [film])!; film.ProviderIds["Tmdb"] = "2";
Check(f1 == f2 && (int)fp.Invoke(null, [film])! != f2, "annonces : seul un vrai changement compte");

var end = typeof(WatchStateSyncService).GetMethod("ReachedTheEnd", BindingFlags.NonPublic | BindingFlags.Static)!;
Check((bool)end.Invoke(null, [true, 0L])! && !(bool)end.Invoke(null, [true, 500L])! && !(bool)end.Invoke(null, [false, 0L])!, "vu : seulement si le film est vraiment fini");

// 17. playback events: peer endpoint, then legacy fallback without a flood
var ph = new PlayHandler();
var pc = new UpstreamClient(new Factory(ph), NullLogger<UpstreamClient>.Instance);
ph.Status = HttpStatusCode.NoContent;
Check(await pc.SendPeerPlaystateAsync(srv, new PeerPlaystate { Event = "start" }, default), "lecture : acceptée par un serveur 0.1.20");
ph.Status = HttpStatusCode.UnprocessableEntity;
Check(!await pc.SendPeerPlaystateAsync(srv, new PeerPlaystate { Event = "start" }, default), "lecture : utilisateur inconnu -> repli");
ph.Status = HttpStatusCode.NotFound;
var r404 = await pc.SendPeerPlaystateAsync(srv, new PeerPlaystate(), default); var n404 = ph.Paths.Count;
Check(!r404 && !await pc.SendPeerPlaystateAsync(srv, new PeerPlaystate(), default) && ph.Paths.Count == n404, "lecture : ancien serveur -> repli, sans redemander à chaque fois");
ph.Status = HttpStatusCode.BadRequest; ph.Paths.Clear();
var who = new UpstreamSessionIdentity { LocalUsername = "thomas", DeviceId = "tv" };
for (var i = 0; i < 20; i++) await pc.ReportPlaystateAsync(srv, "/Sessions/Playing/Progress", new { }, who, false, default);
Check(ph.Paths.Count(p => p == "/Sessions/Playing") <= 2, $"repli : 20 progressions = {ph.Paths.Count(p => p == "/Sessions/Playing")} relance(s) au lieu de 20");
ph.Paths.Clear();
await pc.ReportPlaystateAsync(srv, "/Sessions/Playing/Progress", new { }, who, true, default);
Check(ph.Paths.Count == 1, "repli : pause et saut envoyés tout de suite");

Console.WriteLine(fails == 0 ? "\nTOUT EST BON" : $"\n{fails} ÉCHEC(S)");
return fails;

public class PathsProxy : System.Reflection.DispatchProxy
{
    public string Data = "";
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => m!.Name == "get_DataPath" ? Data : (m.ReturnType == typeof(string) ? Data : null);
}

class PlayHandler : HttpMessageHandler
{
    public HttpStatusCode Status; public List<string> Paths = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Paths.Add(req.RequestUri!.AbsolutePath);
        return Task.FromResult(new HttpResponseMessage(Status));
    }
}

class Factory(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, false); }

class FakeHandler : HttpMessageHandler
{
    public int Total; public bool Lie, Down; public string FailLibrary = ""; public List<string> Urls = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("Connection refused");
        var url = req.RequestUri!.ToString(); Urls.Add(url);
        object body;
        if (url.Contains("/Library/VirtualFolders"))
            body = new[] { new { Name = "Films", ItemId = "lib-films", CollectionType = "movies" }, new { Name = "Séries", ItemId = "lib-series", CollectionType = "tvshows" } };
        else
        {
            if (FailLibrary != "" && url.Contains("ParentId=" + FailLibrary)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query);
            int start = int.Parse(q["StartIndex"]!), limit = int.Parse(q["Limit"]!);
            var types = q["IncludeItemTypes"]!;
            var n = types.Contains("Series") ? 0 : Total;
            if (q["MinDateLastSaved"] != null) n = Math.Min(n, 10);
            var count = Lie && start >= 200 ? 0 : Math.Max(0, Math.Min(limit, n - start));
            body = new { TotalRecordCount = n, Items = Enumerable.Range(start, count).Select(i => new {
                Id = "it" + i, Name = "Film " + i, Type = "Movie", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = (1000 + i).ToString() },
                MediaSources = new[] { new { Id = "ms" + i, Path = "/media/f" + i + ".mkv", Protocol = "File" } } }) };
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) });
    }
}
