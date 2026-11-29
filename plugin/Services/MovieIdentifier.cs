using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.MergerFin.Configuration;
using Jellyfin.Plugin.MergerFin.Models;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MergerFin.Services;

/// <summary>
/// Gives a TMDb id to remote movies their own server never identified (folder named after the raw file name,
/// e.g. "Twisters.mkv (2024)", so Jellyfin finds no metadata and no poster).
/// Order: manual override (config) &gt; cached answer &gt; TMDb search through Jellyfin's own providers,
/// accepted only when the title clearly matches. Unresolved titles are listed for manual identification.
/// </summary>
public class MovieIdentifier
{
    /// <summary>New TMDb searches per sync at most (the rest waits for the next sync).</summary>
    private const int MaxSearchesPerRun = 25;

    /// <summary>A title with no confident match is searched again after this delay.</summary>
    private static readonly TimeSpan RetryNoMatchAfter = TimeSpan.FromHours(24);

    private static readonly Regex Junk = new(
        @"\.(mkv|mp4|avi|m4v|ts|par2|nfo)\b|\b(theatrical|extended|unrated|remastered|directors?\.?\s?cut|multi|truefrench|vff|vfq|vfi|vostfr|french|1080p|720p|2160p|4k|x264|x265|h264|h265|hevc|bluray|web-?dl|webrip|hdlight)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal) { "the", "le", "la", "les", "l", "a" };

    private readonly IProviderManager _providerManager;
    private readonly RemoteCatalogStore _store;
    private readonly ILogger<MovieIdentifier> _logger;
    private readonly string _cachePath;
    private readonly object _lock = new();
    private Dictionary<string, CachedMatch> _cache = new(StringComparer.OrdinalIgnoreCase);

    public MovieIdentifier(IProviderManager providerManager, RemoteCatalogStore store, ILogger<MovieIdentifier> logger)
    {
        _providerManager = providerManager;
        _store = store;
        _logger = logger;
        _cachePath = Path.Combine(store.DataDirectory, "title-matches.json");
        LoadCache();
    }

    /// <summary>
    /// Remote movies still without any id, computed from the current catalog (so the list is right even
    /// before the first sync after a restart). Titles marked "ignore" are left out.
    /// </summary>
    public List<UnidentifiedMovieInfo> Unresolved
    {
        get
        {
            var skipped = new HashSet<string>(
                (Plugin.Instance?.Configuration.TitleOverrides ?? []).Where(o => o.Skip).Select(o => o.Match.Trim()),
                StringComparer.OrdinalIgnoreCase);
            return _store.GetAllSources()
                .Where(s => string.Equals(s.ItemType, "Movie", StringComparison.OrdinalIgnoreCase) && !HasRealIds(s) && !s.ProviderIdsGuessed)
                .GroupBy(KeyFor, StringComparer.OrdinalIgnoreCase)
                .Where(g => !skipped.Contains(g.Key))
                .Select(g => new UnidentifiedMovieInfo
                {
                    Key = g.Key,
                    Title = g.First().Title,
                    Year = g.First().ProductionYear,
                    Servers = g.Select(s => s.ServerName).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    HasRemotePoster = g.Any(s => s.HasRemotePoster)
                })
                .OrderBy(u => u.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>"Title (Year)" as the remote server names it: the key shown in the UI and used by overrides.</summary>
    public static string KeyFor(IndexedRemoteSource s)
    {
        var title = (s.Title ?? string.Empty).Trim();
        return s.ProductionYear is > 1800 ? $"{title} ({s.ProductionYear.Value})" : title;
    }

    public static bool HasRealIds(IndexedRemoteSource s)
    {
        if (s.ProviderIdsGuessed)
        {
            return false;
        }

        return s.ProviderIds.Any(kv => !string.IsNullOrWhiteSpace(kv.Value) &&
            (kv.Key.Equals("Tmdb", StringComparison.OrdinalIgnoreCase) ||
             kv.Key.Equals("Imdb", StringComparison.OrdinalIgnoreCase) ||
             kv.Key.Equals("Tvdb", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Sets ProviderIds["Tmdb"] (+ <see cref="IndexedRemoteSource.ProviderIdsGuessed"/>) on unidentified movies.
    /// </summary>
    public async Task ResolveAsync(List<IndexedRemoteSource> sources, PluginConfiguration cfg, CancellationToken ct)
    {
        var overrides = (cfg.TitleOverrides ?? [])
            .Where(o => !string.IsNullOrWhiteSpace(o.Match))
            .GroupBy(o => o.Match.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

        var candidates = sources
            .Where(s => string.Equals(s.ItemType, "Movie", StringComparison.OrdinalIgnoreCase) && !HasRealIds(s))
            .ToList();

        var searches = 0;
        var cacheDirty = false;

        foreach (var src in candidates)
        {
            ct.ThrowIfCancellationRequested();

            // Start from what the remote really said, so a changed override / cache entry is re-applied cleanly.
            if (src.ProviderIdsGuessed)
            {
                src.ProviderIds.Remove("Tmdb");
                src.ProviderIdsGuessed = false;
                src.ResolvedTitle = string.Empty;
                src.ResolvedYear = null;
            }

            var key = KeyFor(src);
            CachedMatch? match = null;

            if (overrides.TryGetValue(key, out var ov) || overrides.TryGetValue(src.Title ?? string.Empty, out ov))
            {
                if (ov.Skip || string.IsNullOrWhiteSpace(ov.TmdbId))
                {
                    continue;
                }

                match = new CachedMatch { TmdbId = ParseTmdbId(ov.TmdbId), Title = ov.Title, Year = ov.Year };
            }
            else if (cfg.AutoIdentifyMovies)
            {
                var (cleanTitle, cleanYear) = CleanTitle(src.Title ?? string.Empty, src.ProductionYear);
                var cacheKey = $"{Normalize(cleanTitle)}|{cleanYear}";
                CachedMatch? cached;
                lock (_lock)
                {
                    _cache.TryGetValue(cacheKey, out cached);
                }

                if (cached != null && (!string.IsNullOrEmpty(cached.TmdbId) || DateTime.UtcNow - cached.CheckedUtc < RetryNoMatchAfter))
                {
                    match = cached;
                }
                else if (searches < MaxSearchesPerRun && !string.IsNullOrWhiteSpace(cleanTitle))
                {
                    searches++;
                    match = await SearchAsync(cleanTitle, cleanYear, ct).ConfigureAwait(false);
                    lock (_lock)
                    {
                        _cache[cacheKey] = match;
                    }

                    cacheDirty = true;
                    if (!string.IsNullOrEmpty(match.TmdbId))
                    {
                        _logger.LogInformation("MergerFin identified remote movie '{Key}' as TMDb {Tmdb} ({Title})", key, match.TmdbId, match.Title);
                    }
                }
            }

            if (match != null && !string.IsNullOrEmpty(match.TmdbId))
            {
                src.ProviderIds["Tmdb"] = match.TmdbId;
                src.ProviderIdsGuessed = true;
                var (fallbackTitle, fallbackYear) = CleanTitle(src.Title ?? string.Empty, src.ProductionYear);
                src.ResolvedTitle = string.IsNullOrWhiteSpace(match.Title) ? fallbackTitle : match.Title.Trim();
                src.ResolvedYear = match.Year ?? fallbackYear;
                continue;
            }

        }

        if (cacheDirty)
        {
            SaveCache();
        }
    }

    /// <summary>Accepts "718821", "tmdb-718821" or a themoviedb.org URL.</summary>
    public static string ParseTmdbId(string raw)
    {
        var m = Regex.Match(raw ?? string.Empty, @"(\d+)");
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    /// <summary>"Twisters.mkv" (2024) -> ("Twisters", 2024); drops a year that cannot be right.</summary>
    public static (string Title, int? Year) CleanTitle(string rawTitle, int? year)
    {
        var title = Junk.Replace(rawTitle ?? string.Empty, " ");
        title = Regex.Replace(title, @"[._]+", " ");
        title = Regex.Replace(title, @"\s+", " ").Trim(' ', '-');

        // Year in the future, or equal to a number of the title ("Blade Runner 2049 (2049)").
        if (year.HasValue &&
            (year.Value > DateTime.UtcNow.Year + 1 || year.Value < 1880 ||
             title.Split(' ').Contains(year.Value.ToString(CultureInfo.InvariantCulture))))
        {
            year = null;
        }

        return (title, year);
    }

    private async Task<CachedMatch> SearchAsync(string title, int? year, CancellationToken ct)
    {
        (double Score, string Tmdb, string Name, int? Year)? best = null;
        var years = year.HasValue ? new int?[] { year, null } : new int?[] { null };
        foreach (var y in years)
        {
            IEnumerable<MediaBrowser.Model.Providers.RemoteSearchResult> results;
            try
            {
                results = await _providerManager.GetRemoteSearchResults<Movie, MovieInfo>(
                    new RemoteSearchQuery<MovieInfo>
                    {
                        SearchInfo = new MovieInfo { Name = title, Year = y },
                        IncludeDisabledProviders = true
                    },
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "MergerFin TMDb search failed for '{Title}'", title);
                return new CachedMatch { CheckedUtc = DateTime.UtcNow };
            }

            foreach (var r in results.Take(8))
            {
                if (r.ProviderIds == null || !r.ProviderIds.TryGetValue("Tmdb", out var tmdb) || string.IsNullOrWhiteSpace(tmdb))
                {
                    continue;
                }

                var sim = Similarity(Normalize(title), Normalize(r.Name ?? string.Empty));
                var yearOk = year == null || (r.ProductionYear.HasValue && Math.Abs(r.ProductionYear.Value - year.Value) <= 1);
                var ok = (sim >= 0.85 && yearOk) || sim >= 0.97;
                var score = sim + (yearOk ? 0.1 : 0);
                if (ok && (best == null || score > best.Value.Score))
                {
                    best = (score, tmdb, r.Name ?? string.Empty, r.ProductionYear);
                }
            }
        }

        return best == null
            ? new CachedMatch { CheckedUtc = DateTime.UtcNow }
            : new CachedMatch { TmdbId = best.Value.Tmdb, Title = best.Value.Name, Year = best.Value.Year, CheckedUtc = DateTime.UtcNow };
    }

    public static string Normalize(string s)
    {
        var decomposed = (s ?? string.Empty).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !StopWords.Contains(w)));
    }

    /// <summary>1 - (edit distance / longest length): 1.0 for identical strings.</summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0)
        {
            return 1;
        }

        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }

            (prev, cur) = (cur, prev);
        }

        return 1.0 - ((double)prev[b.Length] / Math.Max(a.Length, b.Length));
    }

    private void LoadCache()
    {
        try
        {
            if (File.Exists(_cachePath))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, CachedMatch>>(File.ReadAllText(_cachePath));
                if (data != null)
                {
                    _cache = new Dictionary<string, CachedMatch>(data, StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MergerFin could not read {Path}", _cachePath);
        }
    }

    private void SaveCache()
    {
        try
        {
            string json;
            lock (_lock)
            {
                json = JsonSerializer.Serialize(_cache);
            }

            var tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MergerFin could not write {Path}", _cachePath);
        }
    }

    public class CachedMatch
    {
        public string TmdbId { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public int? Year { get; set; }

        public DateTime CheckedUtc { get; set; }
    }
}
