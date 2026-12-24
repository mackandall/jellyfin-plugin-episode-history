using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.EpisodeHistory.History;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.EpisodeHistory.Services;

/// <summary>
/// "Find missing episodes": a show's (or one season's) episodes that have aired but were never
/// recorded or watched here, by TVmaze's episode list against the library and the history, each
/// with its airings in the guide. And "Keep watching": a waiting list of missing episodes the
/// guide is searched for every half hour; one that turns up is recorded at its best airing with a
/// free tuner (as a re-record picks one) and reported to JellyDVR Schedule's alerts, or reported
/// as found with no free tuner. An episode leaves the list once it is in the library or history.
/// Specials (season 0) are left out.
/// </summary>
public sealed class MissingEpisodes : IHostedService, IDisposable
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ILibraryManager _libraryManager;
    private readonly HistoryStore _store;
    private readonly EpisodeLists _lists;
    private readonly Airings _airings;
    private readonly RecordingRepair _repair;
    private readonly AlertInbox _alerts;
    private readonly ILogger<MissingEpisodes> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly string _path;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private Timer? _timer;

    public MissingEpisodes(
        ILibraryManager libraryManager,
        HistoryStore store,
        EpisodeLists lists,
        Airings airings,
        RecordingRepair repair,
        AlertInbox alerts,
        IApplicationPaths paths,
        IServiceProvider serviceProvider,
        ILogger<MissingEpisodes> logger)
    {
        _serviceProvider = serviceProvider;
        _libraryManager = libraryManager;
        _store = store;
        _lists = lists;
        _airings = airings;
        _repair = repair;
        _alerts = alerts;
        _logger = logger;
        _path = Path.Combine(paths.DataPath, "episode-history", "missing-watch.json");
    }

    // ---- Finding ------------------------------------------------------------------------------

    /// <summary>One missing episode and its airings still to come. <c>Waiting</c>: on the keep-watching list.</summary>
    public sealed record Missing(int Season, int Episode, string Title, DateTime? Aired, List<Airings.Airing> Airings, bool Waiting);

    /// <summary>A season: episodes aired, how many you have, how many are missing, how many of those air soon.</summary>
    public sealed record SeasonCount(int Season, int Aired, int Have, int Missing, int AirSoon, bool Watching);

    /// <summary>
    /// What Find missing found. <c>Problem</c>: why there is no list (TVmaze unreachable, or it
    /// doesn't know the show). <c>EmptySeasons</c>: seasons you have none of, left out of the counts
    /// unless asked for.
    /// </summary>
    public sealed record Report(
        string Show,
        int? Season,
        string? Problem,
        int Aired,
        int Have,
        List<Missing> Episodes,
        List<SeasonCount> Seasons,
        List<int> EmptySeasons,
        DateTime? GuideUntil,
        bool Watching);

    /// <summary>The series item for an id (a series, a season or an episode of it).</summary>
    public Series? SeriesOf(Guid id) => _libraryManager.GetItemById(id) switch
    {
        Series s => s,
        Season s => s.Series,
        Episode e => e.Series,
        _ => null
    };

    /// <summary>
    /// The missing episodes of <paramref name="series"/>, or of one <paramref name="season"/>.
    /// Seasons you have none of count only with <paramref name="emptySeasons"/> (or when asked by number).
    /// </summary>
    public async Task<Report> FindAsync(Series series, int? season, bool emptySeasons, CancellationToken ct)
    {
        var list = await _lists.GetAsync(series, ct).ConfigureAwait(false);
        var watching = Watches();
        var watch = watching.FirstOrDefault(w => w.Key == KeyOf(series) && (w.Season is null || w.Season == season));
        if (list is null || !list.Found)
        {
            return new Report(series.Name, season, list is null ? "TVmaze couldn't be reached; try again in a while." : "TVmaze doesn't know this show, so its episode list isn't known.", 0, 0, new(), new(), new(), null, watch is not null);
        }

        var today = DateTime.UtcNow.Date;
        var aired = list.Episodes
            .Where(e => e.Season > 0 && e.Number > 0 && e.Aired is { } d && d.Date <= today && (season is null || e.Season == season))
            .DistinctBy(e => (e.Season, e.Number))
            .OrderBy(e => e.Season).ThenBy(e => e.Number)
            .ToList();
        var had = Had(series);
        var bySeason = aired.GroupBy(e => e.Season).ToDictionary(g => g.Key, g => g.ToList());
        var empty = bySeason.Where(kv => season is null && !kv.Value.Any(e => had(e))).Select(kv => kv.Key).OrderBy(s => s).ToList();
        var counted = aired.Where(e => emptySeasons || !empty.Contains(e.Season)).ToList();
        var missing = counted.Where(e => !had(e)).ToList();

        var show = ShowIdentity(series);
        var identities = missing.Select(e => IdentityOf(series, e)).ToList();
        var (airings, until) = await _airings.FindManyAsync(show, identities, ct).ConfigureAwait(false);
        var waitingEps = watching.Where(w => w.Key == KeyOf(series)).SelectMany(w => w.Episodes).Select(e => (e.Season, e.Episode)).ToHashSet();
        var now = DateTime.UtcNow;
        var result = missing.Select((e, i) => new Missing(
                e.Season,
                e.Number,
                e.Name,
                e.Aired,
                airings.TryGetValue(i, out var a) ? a.Where(x => x.EndUtc > now).ToList() : new List<Airings.Airing>(),
                waitingEps.Contains((e.Season, e.Number))))
            .ToList();
        var seasons = counted.GroupBy(e => e.Season).OrderBy(g => g.Key).Select(g =>
            {
                var miss = result.Where(m => m.Season == g.Key).ToList();
                return new SeasonCount(
                    g.Key,
                    g.Count(),
                    g.Count() - miss.Count,
                    miss.Count,
                    miss.Count(m => m.Airings.Count > 0),
                    watching.Any(w => w.Key == KeyOf(series) && (w.Season is null || w.Season == g.Key)));
            })
            .ToList();
        return new Report(series.Name, season, null, counted.Count, counted.Count - missing.Count, result, seasons, emptySeasons ? new() : empty, until, watch is not null);
    }

    /// <summary>
    /// Records each missing episode of the report that airs with a free tuner and has no recording
    /// set, at its best airing (commercial-free, soonest). How many were set.
    /// </summary>
    public async Task<int> RecordAllAsync(Report report, CancellationToken ct)
    {
        var set = 0;
        foreach (var m in report.Episodes)
        {
            if (m.Airings.Any(a => a.Recording is not null))
            {
                continue;
            }

            if (Airings.Best(m.Airings, DateTime.UtcNow, a => !a.Clash && a.Recording is null) is { } best)
            {
                await _repair.ScheduleAsync(best.ProgramId.ToString("N"), ct).ConfigureAwait(false);
                set++;
                _logger.LogInformation("Recording missing episode {Show} S{Season}E{Episode} at {Start:u}", report.Show, m.Season, m.Episode, best.StartUtc);
            }
        }

        return set;
    }

    // Whether an episode was had: in the library (by number, or by title for shows numbered
    // differently here), or recorded or watched before (the history).
    private Func<EpisodeLists.Episode, bool> Had(Series series)
    {
        var ids = SameShow(series).Select(s => s.Id).ToArray();
        var episodes = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                AncestorIds = ids,
                IsVirtualItem = false,
                Recursive = true
            })
            .OfType<Episode>()
            .ToList();
        var numbers = episodes.Where(e => e.ParentIndexNumber is > 0 && e.IndexNumber is > 0)
            .SelectMany(e => Enumerable.Range(e.IndexNumber!.Value, Math.Max(1, (e.IndexNumberEnd ?? e.IndexNumber.Value) - e.IndexNumber.Value + 1)).Select(n => (e.ParentIndexNumber!.Value, n)))
            .ToHashSet();
        // Each part of a joined two-part episode ("Part One; Part Two") counts as had.
        var titles = episodes.SelectMany(e => Airings.TitleParts(e.Name).Append(EpisodeIdentity.Normalize(e.Name))).Where(t => t.Length >= 3).ToHashSet(StringComparer.Ordinal);
        var names = new[] { series.Name, series.OriginalTitle }.Select(EpisodeIdentity.Normalize).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        var history = _store.LoadAllShared()
            .Where(r => !r.Identity.IsMovie && (names.Contains(EpisodeIdentity.Normalize(r.Identity.SeriesName)) || names.Contains(EpisodeIdentity.Normalize(r.Identity.SeriesAlt))))
            .Select(r => r.Identity)
            .ToList();
        return e =>
        {
            if (numbers.Contains((e.Season, e.Number)))
            {
                return true;
            }

            var title = EpisodeIdentity.Normalize(e.Name);
            if (title.Length >= 3 && titles.Contains(title))
            {
                return true;
            }

            var id = IdentityOf(series, e);
            return history.Any(h => h.SameEpisode(id));
        };
    }

    // Every show item of the same name (one per library folder it is in).
    private IEnumerable<Series> SameShow(Series series)
    {
        var name = EpisodeIdentity.Normalize(series.Name);
        return _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Series }, Recursive = true })
            .OfType<Series>()
            .Where(s => s.Id.Equals(series.Id) || EpisodeIdentity.Normalize(s.Name) == name)
            .Append(series)
            .DistinctBy(s => s.Id);
    }

    private static EpisodeIdentity ShowIdentity(Series series) =>
        new(null, series.Name, FolderName(series.Path), null, null, null, false, null);

    private static EpisodeIdentity IdentityOf(Series series, EpisodeLists.Episode e) =>
        new(null, series.Name, FolderName(series.Path), e.Season, e.Number, e.Name, false, null);

    private static string? FolderName(string? path) =>
        string.IsNullOrEmpty(path) ? null : Path.GetFileName(path.TrimEnd('/', '\\'));

    private static string KeyOf(Series series) => EpisodeIdentity.Normalize(series.Name);

    // ---- Keep watching ------------------------------------------------------------------------

    /// <summary>One episode waited for: since when, when and where the guide last had it, a recording set for it.</summary>
    public sealed class WaitingEpisode
    {
        public int Season { get; set; }

        public int Episode { get; set; }

        public string Title { get; set; } = string.Empty;

        public DateTime SinceUtc { get; set; }

        public DateTime? LastSeenUtc { get; set; }

        public string? LastSeenChannel { get; set; }

        /// <summary>The guide entry a recording was set for (dash-less id), until it is over.</summary>
        public string? ScheduledProgramId { get; set; }

        public DateTime? ScheduledStartUtc { get; set; }

        public string? ScheduledChannel { get; set; }

        /// <summary>Airings not to record: their recording was cancelled by hand.</summary>
        public List<string> Passed { get; set; } = new();

        /// <summary>Airings already reported as found with no free tuner (reported once each).</summary>
        public List<string> Reported { get; set; } = new();
    }

    /// <summary>A show (or one season of it) being watched for.</summary>
    public sealed class Watch
    {
        public string Key { get; set; } = string.Empty;

        public string Show { get; set; } = string.Empty;

        public Guid SeriesId { get; set; }

        public int? Season { get; set; }

        public DateTime StartedUtc { get; set; }

        public int Found { get; set; }

        public List<WaitingEpisode> Episodes { get; set; } = new();
    }

    /// <summary>Every watch, as saved.</summary>
    public List<Watch> Watches()
    {
        lock (_lock)
        {
            try
            {
                return File.Exists(_path) ? JsonSerializer.Deserialize<List<Watch>>(File.ReadAllText(_path)) ?? new() : new();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not read the missing-episode waiting list: {Error}", ex.Message);
                return new();
            }
        }
    }

    private void Save(List<Watch> watches)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(watches, JsonOptions));
            File.Move(tmp, _path, true);
        }
    }

    // Changes the list under one lock, read-modify-write.
    private void Update(Action<List<Watch>> change)
    {
        lock (_lock)
        {
            var watches = Watches();
            change(watches);
            watches.RemoveAll(w => w.Episodes.Count == 0);
            Save(watches);
        }
    }

    /// <summary>Starts watching for the missing episodes of a show or season; how many are waited for.</summary>
    public async Task<int> WatchAsync(Series series, int? season, CancellationToken ct)
    {
        var report = await FindAsync(series, season, false, ct).ConfigureAwait(false);
        if (report.Problem is not null)
        {
            throw new ArgumentException(report.Problem);
        }

        var now = DateTime.UtcNow;
        var count = 0;
        Update(watches =>
        {
            var key = KeyOf(series);
            // A season watch inside a show watch is the show watch; a show watch takes in its season watches.
            if (watches.Any(w => w.Key == key && w.Season is null))
            {
                season = null;
            }

            var w = watches.FirstOrDefault(x => x.Key == key && x.Season == season);
            if (w is null)
            {
                w = new Watch { Key = key, Show = series.Name, SeriesId = series.Id, Season = season, StartedUtc = now };
                watches.Add(w);
            }

            if (season is null)
            {
                foreach (var other in watches.Where(x => x.Key == key && x.Season is not null).ToList())
                {
                    w.Episodes.AddRange(other.Episodes);
                    w.Found += other.Found;
                    watches.Remove(other);
                }
            }

            foreach (var m in report.Episodes)
            {
                if (!w.Episodes.Any(e => e.Season == m.Season && e.Episode == m.Episode))
                {
                    w.Episodes.Add(new WaitingEpisode { Season = m.Season, Episode = m.Episode, Title = m.Title, SinceUtc = now });
                }
            }

            w.Episodes = w.Episodes.DistinctBy(e => (e.Season, e.Episode)).OrderBy(e => e.Season).ThenBy(e => e.Episode).ToList();
            count = w.Episodes.Count;
        });
        _logger.LogInformation("Watching the guide for {Count} missing episode(s) of {Show}{Season}", count, series.Name, season is { } s ? " season " + s : string.Empty);
        _ = Task.Run(() => CheckAsync(CancellationToken.None), CancellationToken.None);
        return count;
    }

    /// <summary>Stops watching: a whole show (season null and episode null), one season, or one episode.</summary>
    public void Stop(string key, int? season, int? episode)
    {
        Update(watches =>
        {
            foreach (var w in watches.Where(w => w.Key == key))
            {
                if (season is null)
                {
                    w.Episodes.Clear();
                }
                else if (episode is null)
                {
                    w.Episodes.RemoveAll(e => e.Season == season);
                }
                else
                {
                    w.Episodes.RemoveAll(e => e.Season == season && e.Episode == episode);
                }
            }
        });
    }

    /// <summary>The key a show is watched by (its normalised name).</summary>
    public static string KeyFor(Series series) => KeyOf(series);

    /// <summary>
    /// One search of the guide for every waited-for episode: drops those now had, notes where the
    /// guide has them, records a found one at its best airing with a free tuner, and reports what
    /// happened to JellyDVR Schedule's alerts.
    /// </summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        if (!await _checkLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var timers = await TimerLists.LiveAsync(_serviceProvider.GetRequiredService<MediaBrowser.Controller.LiveTv.ILiveTvManager>(), _libraryManager, ct).ConfigureAwait(false);
            var timerPrograms = timers
                .Where(t => t.Status is MediaBrowser.Model.LiveTv.RecordingStatus.New or MediaBrowser.Model.LiveTv.RecordingStatus.InProgress)
                .Select(t => t.ProgramId)
                .Where(p => !string.IsNullOrEmpty(p))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var watch in Watches())
            {
                if (SeriesOf(watch.SeriesId) is not { } series)
                {
                    continue; // the show is gone from the library: wait until it's back
                }

                await CheckOneAsync(watch, series, timerPrograms, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Missing-episode guide check failed");
        }
        finally
        {
            _checkLock.Release();
        }
    }

    private async Task CheckOneAsync(Watch watch, Series series, HashSet<string> timerPrograms, CancellationToken ct)
    {
        var had = Had(series);
        var now = DateTime.UtcNow;
        var waiting = watch.Episodes.ToList();
        var identities = waiting.Select(e => IdentityOf(series, new EpisodeLists.Episode(e.Season, e.Episode, e.Title, null))).ToList();
        var (airings, _) = await _airings.FindManyAsync(ShowIdentity(series), identities, ct).ConfigureAwait(false);
        var gone = new List<(int, int)>();
        var changes = new Dictionary<(int, int), Action<WaitingEpisode>>();
        for (var i = 0; i < waiting.Count; i++)
        {
            var e = waiting[i];
            var label = string.Format(CultureInfo.InvariantCulture, "{0} S{1}E{2}", watch.Show, e.Season, e.Episode) + (string.IsNullOrEmpty(e.Title) ? string.Empty : " " + e.Title);
            var alertKey = string.Format(CultureInfo.InvariantCulture, "missing:{0}:{1}:{2}", watch.Key, e.Season, e.Episode);
            if (had(new EpisodeLists.Episode(e.Season, e.Episode, e.Title, null)))
            {
                gone.Add((e.Season, e.Episode));
                _alerts.Send(new AlertInbox.Report { Kind = AlertInbox.Missing, Key = alertKey + ":clash", Title = label, Fixed = true });
                continue;
            }

            var list = airings.TryGetValue(i, out var a) ? a : new List<Airings.Airing>();
            var seen = list.FirstOrDefault();
            string? scheduled = e.ScheduledProgramId;
            var passed = new List<string>(e.Passed);
            var reported = new List<string>(e.Reported);
            DateTime? scheduledStart = e.ScheduledStartUtc;
            string? scheduledChannel = e.ScheduledChannel;

            // A recording set earlier: over (recorded or failed: look again), or cancelled by hand (don't use that airing).
            if (scheduled is not null && !timerPrograms.Contains(scheduled))
            {
                if (scheduledStart is { } st && st > now)
                {
                    passed.Add(scheduled);
                    _alerts.Send(new AlertInbox.Report { Kind = AlertInbox.Missing, Key = alertKey + ":rec", Title = label, Fixed = true });
                }

                scheduled = null;
                scheduledStart = null;
                scheduledChannel = null;
            }

            if (scheduled is null)
            {
                var upcoming = list.Where(x => x.StartUtc > now.AddMinutes(2) && !passed.Contains(x.ProgramId.ToString("N"))).ToList();
                if (upcoming.FirstOrDefault(x => x.Recording is not null) is { } already)
                {
                    scheduled = already.ProgramId.ToString("N");
                    scheduledStart = already.StartUtc;
                    scheduledChannel = Where(already);
                }
                else if (Airings.Best(upcoming, now, x => !x.Clash) is { } best)
                {
                    try
                    {
                        await _repair.ScheduleAsync(best.ProgramId.ToString("N"), ct).ConfigureAwait(false);
                        scheduled = best.ProgramId.ToString("N");
                        scheduledStart = best.StartUtc;
                        scheduledChannel = Where(best);
                        _logger.LogInformation("Missing episode found: recording {Label} at {Start:u} on {Channel}", label, best.StartUtc, scheduledChannel);
                        _alerts.Send(new AlertInbox.Report { Kind = AlertInbox.Missing, Key = alertKey + ":clash", Title = label, Fixed = true });
                        _alerts.Send(new AlertInbox.Report
                        {
                            Kind = AlertInbox.Missing,
                            Key = alertKey + ":rec",
                            Title = "Missing episode found: " + label,
                            Text = string.Format(CultureInfo.InvariantCulture, "Waited for since {0:MMM d}.", e.SinceUtc.ToLocalTime()),
                            Next = string.Format(CultureInfo.InvariantCulture, "Recording {0:ddd MMM d, h:mm tt}", best.StartUtc.ToLocalTime()),
                            Where = scheduledChannel,
                            AiredUtc = best.StartUtc,
                            ProgramId = best.ProgramId
                        });
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Could not record missing episode {Label}", label);
                    }
                }
                else if (upcoming.FirstOrDefault(x => !reported.Contains(x.ProgramId.ToString("N"))) is { } clash)
                {
                    // Found, but every tuner is taken at each airing: say so once per airing (and
                    // record it on a later check if a tuner comes free).
                    reported.AddRange(upcoming.Select(x => x.ProgramId.ToString("N")));

                    _alerts.Send(new AlertInbox.Report
                    {
                        Kind = AlertInbox.Missing,
                        Key = alertKey + ":clash",
                        Title = "Missing episode found, no free tuner: " + label,
                        Text = string.Format(CultureInfo.InvariantCulture, "{0:ddd MMM d, h:mm tt} clashes with {1}.", clash.StartUtc.ToLocalTime(), clash.Clashes.Count > 0 ? string.Join(", ", clash.Clashes) : clash.Busy + " recordings"),
                        Next = "Still waiting for a later airing; record it by hand to take a tuner.",
                        Where = Where(clash),
                        AiredUtc = clash.StartUtc,
                        ProgramId = clash.ProgramId
                    });
                }
            }

            var lastSeen = seen?.StartUtc ?? e.LastSeenUtc;
            var lastChannel = seen is null ? e.LastSeenChannel : Where(seen);
            changes[(e.Season, e.Episode)] = x =>
            {
                x.ScheduledProgramId = scheduled;
                x.ScheduledStartUtc = scheduledStart;
                x.ScheduledChannel = scheduledChannel;
                x.Passed = passed.Distinct().TakeLast(50).ToList();
                x.Reported = reported.Distinct().TakeLast(50).ToList();
                x.LastSeenUtc = lastSeen;
                x.LastSeenChannel = lastChannel;
            };
        }

        Update(watches =>
        {
            if (watches.FirstOrDefault(w => w.Key == watch.Key && w.Season == watch.Season) is not { } w)
            {
                return;
            }

            w.Found += gone.Count;
            w.Episodes.RemoveAll(e => gone.Contains((e.Season, e.Episode)));
            foreach (var e in w.Episodes)
            {
                if (changes.TryGetValue((e.Season, e.Episode), out var change))
                {
                    change(e);
                }
            }
        });
        if (gone.Count > 0)
        {
            _logger.LogInformation("{Count} waited-for episode(s) of {Show} are in now", gone.Count, watch.Show);
        }
    }

    private static string? Where(Airings.Airing a) =>
        string.Join(" ", new[] { a.ChannelName, a.ChannelNumber }.Where(x => !string.IsNullOrEmpty(x))) is { Length: > 0 } s ? s : null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = CheckAsync(CancellationToken.None), null, FirstCheck, CheckEvery);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _checkLock.Dispose();
    }
}
