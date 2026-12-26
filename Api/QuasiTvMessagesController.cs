using Jellyfin.Plugin.QuasiTV.Channels;
using Jellyfin.Plugin.QuasiTV.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QuasiTV.Api;

/// <summary>Messages of your own on the channels, see <see cref="Messages"/>. Admins only; there is no page for it in the dashboard.</summary>
[ApiController]
[Route("QuasiTV/admin/messages")]
[Authorize(Policy = "RequiresElevation")]
public class QuasiTvMessagesController : ControllerBase
{
    private const int LongestDays = 400;

    private readonly ILibraryManager _library;
    private readonly ILibraryMonitor _monitor;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<QuasiTvMessagesController> _logger;

    public QuasiTvMessagesController(ILibraryManager library, ILibraryMonitor monitor, IMediaEncoder mediaEncoder, ILogger<QuasiTvMessagesController> logger)
    {
        _library = library;
        _monitor = monitor;
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance!.Configuration;

    private static string FilmFolder => (Config.FilmPrerollFolder ?? string.Empty).Trim();

    public sealed class ClipRequest
    {
        public string? Look { get; set; }

        /// <summary>The words: a transparent PNG of 1280x720, base64.</summary>
        public byte[]? Picture { get; set; }
    }

    public sealed class ShowRequest
    {
        public string? Name { get; set; }

        public DateTimeOffset? StartUtc { get; set; }

        public DateTimeOffset? EndUtc { get; set; }

        public List<string>? Channels { get; set; }

        public int Every { get; set; } = 1;

        public bool BeforeFilms { get; set; }
    }

    [HttpGet]
    public IActionResult List()
    {
        var now = DateTime.UtcNow;
        return Ok(new
        {
            looks = Messages.Looks(),
            idents = Config.ShowIdents,
            films = Config.FilmPrerolls && FilmFolder.Length > 0,
            messages = Messages.All().Select(m => new
            {
                id = m.Id,
                name = m.Name,
                startUtc = m.StartUtc,
                endUtc = m.EndUtc,
                channels = m.Channels,
                every = m.Every,
                beforeFilms = m.BeforeFilms,
                on = m.OnAt(now),
                clip = System.IO.File.Exists(Messages.ClipPath(m.Id)),
                shown = m.Shown,
                lastShownUtc = m.LastShownUtc
            })
        });
    }

    /// <summary>The channels that are on, with how many breaks a day have an ident a message can take the place of.</summary>
    [HttpGet("channels")]
    public IActionResult Channels()
    {
        var now = DateTime.UtcNow;
        return Ok(ChannelScheduler.GetChannels(_library).OrderBy(c => c.Number).Select(c => new
        {
            key = c.Def.Key,
            name = c.Name,
            number = c.Number,
            breaks = ChannelScheduler.Slots(c, now, now.AddDays(2)).Count(s => s.Clips?.Any(x => x.Kind == "ident") == true) / 2.0
        }));
    }

    [HttpPost("{id}/clip")]
    [RequestSizeLimit(8 * 1024 * 1024)]
    public async Task<IActionResult> MakeClip([FromRoute] string id, [FromBody] ClipRequest req, CancellationToken ct)
    {
        if (!Messages.IsId(id))
        {
            return BadRequest("That is not a message id.");
        }

        var wrong = await Messages.Make(id, req.Look ?? string.Empty, req.Picture ?? Array.Empty<byte>(), _mediaEncoder.EncoderPath, _logger, ct).ConfigureAwait(false);
        return wrong is null ? NoContent() : BadRequest(wrong);
    }

    [HttpGet("{id}/clip")]
    public IActionResult Clip([FromRoute] string id)
        => Messages.IsId(id) && System.IO.File.Exists(Messages.ClipPath(id))
            ? PhysicalFile(Messages.ClipPath(id), "video/mp4", enableRangeProcessing: true)
            : NotFound();

    [HttpPut("{id}")]
    public IActionResult Show([FromRoute] string id, [FromBody] ShowRequest req)
    {
        if (!Messages.IsId(id) || req.StartUtc is not { } start || req.EndUtc is not { } end)
        {
            return BadRequest("A message needs an id, a start and an end.");
        }

        if (end <= start || (end - start).TotalDays > LongestDays)
        {
            return BadRequest("The end has to be after the start, and within about a year of it.");
        }

        if (req.Every is < 1 or > 10 || req.Channels is { Count: 0 or > 500 })
        {
            return BadRequest("It needs at least one channel, and every 1st to 10th break.");
        }

        if (!System.IO.File.Exists(Messages.ClipPath(id)))
        {
            return Conflict("Make its clip first.");
        }

        Messages.Set(
            new Message
            {
                Id = id,
                Name = (req.Name ?? string.Empty).Trim(),
                StartUtc = start.UtcDateTime,
                EndUtc = end.UtcDateTime,
                Channels = req.Channels?.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Every = req.Every,
                BeforeFilms = req.BeforeFilms
            },
            FilmFolder,
            _monitor,
            _logger);
        return NoContent();
    }

    [HttpDelete("{id}")]
    public IActionResult Remove([FromRoute] string id)
    {
        if (!Messages.IsId(id))
        {
            return BadRequest("That is not a message id.");
        }

        Messages.Remove(id, FilmFolder, _monitor);
        return NoContent();
    }
}
