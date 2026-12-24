using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.EpisodeHistory.Services;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.EpisodeHistory.Web;

/// <summary>
/// "Find missing episodes" and "Keep watching" (see <see cref="MissingEpisodes"/>): a show's or
/// season's missing episodes with their airings, recording the ones that fit, and the waiting list.
/// </summary>
[ApiController]
[Route("EpisodeHistory/Missing")]
public sealed class MissingController : ControllerBase
{
    private readonly MissingEpisodes _missing;

    public MissingController(MissingEpisodes missing) => _missing = missing;

    private static object AiringOut(Airings.Airing a) => new
    {
        a.ProgramId,
        a.Name,
        a.EpisodeTitle,
        a.Season,
        a.Episode,
        Start = a.StartUtc,
        End = a.EndUtc,
        a.ChannelId,
        a.ChannelName,
        a.ChannelNumber,
        a.HasLogo,
        a.CommercialFree,
        a.Recording,
        a.Busy,
        a.Tuners,
        a.Clash,
        a.Clashes,
        OnNow = a.StartUtc <= DateTime.UtcNow
    };

    /// <summary>
    /// The missing episodes of a show (<paramref name="seriesId"/>: the show, a season or an episode
    /// of it), or of one <paramref name="season"/>; seasons you have none of are left out of the
    /// counts unless <paramref name="emptySeasons"/>.
    /// </summary>
    [HttpGet]
    [Authorize]
    public async Task<IActionResult> Find([FromQuery] Guid seriesId, [FromQuery] int? season, [FromQuery] bool emptySeasons, CancellationToken cancellationToken)
    {
        if (_missing.SeriesOf(seriesId) is not { } series)
        {
            return NotFound();
        }

        var r = await _missing.FindAsync(series, season, emptySeasons, cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            r.Show,
            r.Season,
            r.Problem,
            r.Aired,
            r.Have,
            Missing = r.Episodes.Count,
            AirSoon = r.Episodes.Count(m => m.Airings.Count > 0),
            Scheduled = r.Episodes.Count(m => m.Airings.Any(a => a.Recording is not null)),
            Fit = r.Episodes.Count(m => m.Airings.All(a => a.Recording is null) && m.Airings.Any(a => !a.Clash && !(a.StartUtc <= DateTime.UtcNow))),
            r.GuideUntil,
            r.Watching,
            r.EmptySeasons,
            r.Seasons,
            Episodes = r.Episodes.Select(m => new { m.Season, m.Episode, m.Title, m.Aired, m.Waiting, Airings = m.Airings.Select(AiringOut) })
        });
    }

    /// <summary>Records every missing episode of the show or season that airs with a free tuner, at its best airing.</summary>
    [HttpPost("Record")]
    [Authorize(Policy = Policies.LiveTvManagement)]
    public async Task<IActionResult> RecordAll([FromQuery] Guid seriesId, [FromQuery] int? season, CancellationToken cancellationToken)
    {
        if (_missing.SeriesOf(seriesId) is not { } series)
        {
            return NotFound();
        }

        var r = await _missing.FindAsync(series, season, false, cancellationToken).ConfigureAwait(false);
        var set = await _missing.RecordAllAsync(r, cancellationToken).ConfigureAwait(false);
        return Ok(new { Recorded = set, Message = set == 0 ? "Nothing to record: none of them airs with a free tuner." : "Recording " + set + " missing episode" + (set == 1 ? string.Empty : "s") + "." });
    }

    /// <summary>The waiting list: every show or season being watched for, and its episodes.</summary>
    [HttpGet("Watch")]
    [Authorize]
    public IActionResult Watches() => Ok(new
    {
        Watches = _missing.Watches().OrderBy(w => w.Show, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Season ?? 0).Select(w => new
        {
            w.Key,
            w.Show,
            w.SeriesId,
            w.Season,
            Started = w.StartedUtc,
            w.Found,
            Episodes = w.Episodes.Select(e => new
            {
                e.Season,
                e.Episode,
                e.Title,
                Since = e.SinceUtc,
                LastSeen = e.LastSeenUtc,
                e.LastSeenChannel,
                ScheduledStart = e.ScheduledStartUtc,
                e.ScheduledChannel
            })
        })
    });

    /// <summary>Starts watching the guide for the missing episodes of a show, or of one season.</summary>
    [HttpPost("Watch")]
    [Authorize(Policy = Policies.LiveTvManagement)]
    public async Task<IActionResult> Watch([FromQuery] Guid seriesId, [FromQuery] int? season, CancellationToken cancellationToken)
    {
        if (_missing.SeriesOf(seriesId) is not { } series)
        {
            return NotFound();
        }

        try
        {
            var n = await _missing.WatchAsync(series, season, cancellationToken).ConfigureAwait(false);
            return Ok(new { Waiting = n, Message = n == 0 ? "Nothing missing to wait for." : "Watching the guide for " + n + " missing episode" + (n == 1 ? string.Empty : "s") + "." });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { ex.Message });
        }
    }

    /// <summary>Stops watching: the whole show, one season, or one episode (by the show's key or id).</summary>
    [HttpDelete("Watch")]
    [Authorize(Policy = Policies.LiveTvManagement)]
    public IActionResult StopWatch([FromQuery] Guid? seriesId, [FromQuery] string? key, [FromQuery] int? season, [FromQuery] int? episode)
    {
        var k = key ?? (seriesId is { } id && _missing.SeriesOf(id) is { } s ? MissingEpisodes.KeyFor(s) : null);
        if (k is null)
        {
            return NotFound();
        }

        _missing.Stop(k, season, episode);
        return NoContent();
    }

    /// <summary>Searches the guide for the waited-for episodes now, instead of at the next half-hour check.</summary>
    [HttpPost("Watch/Check")]
    [Authorize(Policy = Policies.LiveTvManagement)]
    public async Task<IActionResult> CheckNow(CancellationToken cancellationToken)
    {
        await _missing.CheckAsync(cancellationToken).ConfigureAwait(false);
        return NoContent();
    }
}
