using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.EpisodeHistory.History;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EpisodeHistory.Services;

/// <summary>
/// A show's full episode list, for "Find missing episodes": Jellyfin keeps only the episodes in the
/// library, so the list comes from TVmaze (no key needed; the JellyDVR Guides plugin already uses it
/// for episode numbers). The show is found by its TVDB or IMDb id when the library has one, else by
/// its name, which must then match exactly. Kept on disk for a day, misses too.
/// </summary>
public sealed class EpisodeLists
{
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(1);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<EpisodeLists> _logger;
    private readonly string _dir;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public EpisodeLists(IHttpClientFactory httpClientFactory, IApplicationPaths paths, ILogger<EpisodeLists> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _dir = Path.Combine(paths.DataPath, "episode-history", "tvmaze");
    }

    /// <summary>One episode as TVmaze numbers it. <c>Aired</c>: its first air date, when known.</summary>
    public sealed record Episode(int Season, int Number, string Name, DateTime? Aired);

    /// <summary>A show's list: <c>Found</c> false when TVmaze doesn't know the show (or answered with another).</summary>
    public sealed record ShowList(bool Found, int TvMazeId, string? Name, List<Episode> Episodes);

    /// <summary>The episode list of <paramref name="series"/>; null when TVmaze couldn't be reached.</summary>
    public async Task<ShowList?> GetAsync(Series series, CancellationToken ct)
    {
        var key = KeyOf(series);
        var path = Path.Combine(_dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant() + ".json");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Read(path) is { } kept)
            {
                return kept;
            }

            var fetched = await FetchAsync(series, ct).ConfigureAwait(false);
            if (fetched is not null)
            {
                Write(path, fetched);
            }

            return fetched;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string KeyOf(Series series) =>
        series.GetProviderId(MetadataProvider.Tvdb) is { Length: > 0 } tvdb ? "tvdb:" + tvdb
        : series.GetProviderId(MetadataProvider.Imdb) is { Length: > 0 } imdb ? "imdb:" + imdb
        : "name:" + EpisodeIdentity.Normalize(series.Name);

    private async Task<ShowList?> FetchAsync(Series series, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient();
        try
        {
            JsonElement? show = null;
            foreach (var (provider, param) in new[] { (MetadataProvider.Tvdb, "thetvdb"), (MetadataProvider.Imdb, "imdb") })
            {
                if (series.GetProviderId(provider) is { Length: > 0 } id)
                {
                    show = await GetJsonAsync(client, "https://api.tvmaze.com/lookup/shows?" + param + "=" + Uri.EscapeDataString(id), ct).ConfigureAwait(false);
                    if (show is not null)
                    {
                        break;
                    }
                }
            }

            if (show is null)
            {
                // By name: TVmaze matches loosely ("Task" finds "Taskmaster"), so the name must be the same.
                var byName = await GetJsonAsync(client, "https://api.tvmaze.com/singlesearch/shows?q=" + Uri.EscapeDataString(series.Name), ct).ConfigureAwait(false);
                if (byName is { } s && s.TryGetProperty("name", out var n) && EpisodeIdentity.Normalize(n.GetString()) == EpisodeIdentity.Normalize(series.Name))
                {
                    show = s;
                }
            }

            if (show is not { } found || !found.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
            {
                return new ShowList(false, 0, null, new List<Episode>());
            }

            var tvmazeId = idEl.GetInt32();
            var list = await GetJsonAsync(client, "https://api.tvmaze.com/shows/" + tvmazeId.ToString(CultureInfo.InvariantCulture) + "/episodes", ct).ConfigureAwait(false);
            var episodes = new List<Episode>();
            if (list is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    if (e.TryGetProperty("season", out var s) && s.ValueKind == JsonValueKind.Number
                        && e.TryGetProperty("number", out var num) && num.ValueKind == JsonValueKind.Number)
                    {
                        DateTime? aired = e.TryGetProperty("airdate", out var ad) && DateTime.TryParse(ad.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
                        episodes.Add(new Episode(s.GetInt32(), num.GetInt32(), e.TryGetProperty("name", out var t) ? t.GetString() ?? string.Empty : string.Empty, aired));
                    }
                }
            }

            return new ShowList(true, tvmazeId, found.TryGetProperty("name", out var nm) ? nm.GetString() : null, episodes);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("TVmaze episode list of {Show} failed: {Error}", series.Name, ex.Message);
            return null;
        }
    }

    // The JSON of a TVmaze answer; null for "not found". Other failures throw.
    private static async Task<JsonElement?> GetJsonAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return doc.RootElement.Clone();
    }

    private static ShowList? Read(string path)
    {
        try
        {
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow - Fresh)
            {
                return null;
            }

            return JsonSerializer.Deserialize<ShowList>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Write(string path, ShowList list)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list));
            File.Move(tmp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not keep the TVmaze list: {Error}", ex.Message);
        }
    }
}
