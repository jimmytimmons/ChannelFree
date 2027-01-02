using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;
using Jellyfin.Plugin.QuasiTV.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QuasiTV.Api;

/// <summary>
/// Endpoints (all require ?token=, see plugin settings page):
///   GET  /QuasiTV/channels.m3u              M3U tuner for Jellyfin Live TV
///   GET  /QuasiTV/guide.xml                 XMLTV guide
///   GET  /QuasiTV/stream/{id}               MPEG-TS, started on demand, stops when nobody's watching
///   GET  /QuasiTV/status                    now/next per channel (JSON)
///   POST /QuasiTV/control/{id}/{action}     action = restart | skip
/// </summary>
[ApiController]
[Route("QuasiTV")]
[AllowAnonymous]
public class QuasiTvController : ControllerBase
{
    private readonly ILibraryManager _library;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<QuasiTvController> _logger;

    public QuasiTvController(ILibraryManager library, IMediaEncoder mediaEncoder, ILogger<QuasiTvController> logger)
    {
        _library = library;
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    private static Configuration.PluginConfiguration Config => Plugin.Instance!.Configuration;

    private static bool TokenOk(string? token)
        => !string.IsNullOrEmpty(token) && string.Equals(token, Config.StreamToken, StringComparison.Ordinal);

    // ---------------------------------------------------------------- M3U + guide

    [HttpGet("channels.m3u")]
    public IActionResult Playlist([FromQuery] string? token)
    {
        if (!TokenOk(token))
        {
            return Unauthorized();
        }

        var baseUrl = Config.InternalUrl.TrimEnd('/');
        var sb = new StringBuilder("#EXTM3U\n");
        foreach (var ch in ChannelScheduler.GetChannels(_library))
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"#EXTINF:-1 tvg-id=\"{ch.Id}\" tvg-chno=\"{ch.Number}\" tvg-name=\"{ch.Name}\" group-title=\"Channel Free\",{ch.Name}\n");
            sb.Append(CultureInfo.InvariantCulture, $"{baseUrl}/QuasiTV/stream/{ch.Id}?token={Config.StreamToken}\n");
        }

        return Content(sb.ToString(), "audio/x-mpegurl", Encoding.UTF8);
    }

    [HttpGet("guide.xml")]
    public IActionResult Guide([FromQuery] string? token)
    {
        if (!TokenOk(token))
        {
            return Unauthorized();
        }

        var now = DateTime.UtcNow;
        var from = now.AddHours(-2);
        var until = now.AddHours(48);
        var baseUrl = Config.InternalUrl.TrimEnd('/');

        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true };
        using (var w = XmlWriter.Create(ms, settings))
        {
            w.WriteStartDocument();
            w.WriteStartElement("tv");
            w.WriteAttributeString("generator-info-name", "Channel Free");

            var channels = ChannelScheduler.GetChannels(_library);
            foreach (var ch in channels)
            {
                w.WriteStartElement("channel");
                w.WriteAttributeString("id", ch.Id);
                w.WriteElementString("display-name", ch.Name);
                w.WriteElementString("display-name", ch.Number.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
            }

            foreach (var ch in channels)
            {
                foreach (var slot in ChannelScheduler.Slots(ch, from, until))
                {
                    var item = slot.Item;
                    var ep = item as Episode;
                    var show = ep?.Series;
                    w.WriteStartElement("programme");
                    w.WriteAttributeString("start", XmlTvTime(slot.StartUtc));
                    w.WriteAttributeString("stop", XmlTvTime(slot.EndUtc));
                    w.WriteAttributeString("channel", ch.Id);
                    w.WriteElementString("title", ep is not null ? (ep.SeriesName ?? show?.Name ?? item.Name ?? "Untitled") : (item.Name ?? "Untitled"));
                    if (ep is not null && !string.IsNullOrWhiteSpace(ep.Name))
                    {
                        w.WriteElementString("sub-title", ep.Name);
                    }

                    var desc = !string.IsNullOrWhiteSpace(item.Overview) ? item.Overview : show?.Overview;
                    if (!string.IsNullOrWhiteSpace(desc))
                    {
                        w.WriteElementString("desc", desc);
                    }

                    var year = ep is not null ? show?.ProductionYear : item.ProductionYear;
                    if (year is int y)
                    {
                        w.WriteElementString("date", y.ToString(CultureInfo.InvariantCulture));
                    }

                    w.WriteElementString("category", ep is not null ? "Series" : "Movie");

                    // Wide artwork for the guide: show art for episodes, movie art for movies.
                    BaseItem artItem = show is not null && WideArt(show) is not null ? show : item;
                    var art = WideArt(artItem);
                    if (art is not null)
                    {
                        w.WriteStartElement("icon");
                        w.WriteAttributeString("src", $"{baseUrl}/Items/{artItem.Id:N}/Images/{art}");
                        w.WriteEndElement();
                    }

                    if (ep is not null && ep.IndexNumber is int epNum)
                    {
                        var season = ep.ParentIndexNumber ?? 1;
                        w.WriteStartElement("episode-num");
                        w.WriteAttributeString("system", "xmltv_ns");
                        w.WriteString(string.Format(CultureInfo.InvariantCulture, "{0}.{1}.", Math.Max(0, season - 1), Math.Max(0, epNum - 1)));
                        w.WriteEndElement();
                        w.WriteStartElement("episode-num");
                        w.WriteAttributeString("system", "onscreen");
                        w.WriteString(string.Format(CultureInfo.InvariantCulture, "S{0:00}E{1:00}", season, epNum));
                        w.WriteEndElement();
                        w.WriteElementString("previously-shown", string.Empty);
                    }

                    var rating = ep is not null ? (show?.OfficialRating ?? item.OfficialRating) : item.OfficialRating;
                    if (!string.IsNullOrWhiteSpace(rating))
                    {
                        w.WriteStartElement("rating");
                        w.WriteElementString("value", rating);
                        w.WriteEndElement();
                    }

                    w.WriteEndElement();
                }
            }

            w.WriteEndElement();
            w.WriteEndDocument();
        }

        return File(ms.ToArray(), "application/xml");
    }

    // ---------------------------------------------------------------- remote control

    [HttpGet("status")]
    public IActionResult Status([FromQuery] string? token)
    {
        if (!TokenOk(token))
        {
            return Unauthorized();
        }

        var now = DateTime.UtcNow;
        var list = ChannelScheduler.GetChannels(_library).Select(ch =>
        {
            var slots = ChannelScheduler.Slots(ch, now, now.AddHours(6)).Take(2).ToList();
            var cur = slots.ElementAtOrDefault(0);
            var next = slots.ElementAtOrDefault(1);
            return new
            {
                id = ch.Id,
                name = ch.Name,
                number = ch.Number,
                now = cur?.Item.Name,
                nowYear = cur?.Item.ProductionYear,
                nowStart = cur?.StartUtc,
                nowEnd = cur?.EndUtc,
                next = next?.Item.Name
            };
        });

        return Ok(new { serverTimeUtc = now, channels = list });
    }

    [HttpPost("control/{channelId}/{action}")]
    public IActionResult Control([FromRoute] string channelId, [FromRoute] string action, [FromQuery] string? token)
    {
        if (!TokenOk(token))
        {
            return Unauthorized();
        }

        var channel = ChannelScheduler.Find(_library, channelId);
        if (channel is null)
        {
            return NotFound();
        }

        switch (action.ToLowerInvariant())
        {
            case "restart":
                JumpManager.Clear(channel.Id);
                ChannelScheduler.Restart(channel);
                break;
            case "skip":
                JumpManager.Clear(channel.Id);
                ChannelScheduler.Skip(channel);
                break;
            default:
                return BadRequest("action must be restart or skip");
        }

        var live = StreamRegistry.Nudge(channel.Id);
        GuideRefresher.Request();
        var cur = ChannelScheduler.Current(channel, DateTime.UtcNow);
        _logger.LogInformation("QuasiTV: {Action} on {Channel} -> {Title} (live stream switched: {Live})", action, channel.Name, cur?.Item.Name, live);
        return Ok(new { ok = true, now = cur?.Item.Name, liveSwitched = live });
    }

    // ---------------------------------------------------------------- streaming

    [HttpGet("stream/{channelId}")]
    public async Task Stream([FromRoute] string channelId, [FromQuery] string? token)
    {
        if (!TokenOk(token))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var channel = ChannelScheduler.Find(_library, channelId);
        if (channel is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Backed out soon after a Record-jump and now returning? Put the channel back first.
        if (JumpManager.OnTuneIn(channel))
        {
            _logger.LogInformation("QuasiTV: returned to {Channel} after backing out of a jump; reverted to the previous program", channel.Name);
            GuideRefresher.Request(waitUntilIdle: true); // someone is tuning in right now
        }

        // Newest tune-in wins: stops any older (possibly abandoned) encoder on this channel.
        var active = StreamRegistry.Take(channel.Id);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted, active.Replaced);
        var ct = session.Token;

        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "video/mp2t";
        await Response.StartAsync(ct).ConfigureAwait(false);

        _logger.LogInformation("QuasiTV: tuned in to {Channel}", channel.Name);
        var tunedAt = DateTime.UtcNow;
        var showBanner = true; // info banner on the first program after tuning in
        DateTime? bannerSince = null;
        var workDir = Path.Combine(Path.GetTempPath(), "cablepackage", Guid.NewGuid().ToString("N"));
        var clock = new StreamClock(); // how far ahead the stream is, and its running timestamp, so items join into one continuous stream
        var quickExits = 0;
        var useHw = Config.UseHardwareEncoding && System.IO.File.Exists(Config.VaapiDevice);
        var bumperBroken = false;
        var badClips = new HashSet<string>(StringComparer.Ordinal);
        var subsWaited = new HashSet<string>(StringComparer.Ordinal); // tracks this stream already held a moment for
        var watermarkBroken = false;
        var subsBroken = new HashSet<Guid>(); // programs whose subtitles made ffmpeg fail

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = clock.Position(DateTime.UtcNow);
                var slot = ChannelScheduler.Current(channel, now);
                if (slot is null)
                {
                    // Gap (e.g. an item was deleted from the library): wait for the next program.
                    if (++quickExits >= 60)
                    {
                        break;
                    }

                    await Task.Delay(2000, ct).ConfigureAwait(false);
                    continue;
                }

                var offset = now - slot.StartUtc;
                // A slot is: clips from disk (ident, commercials), then the bumper, then the item.
                var clip = slot.ClipAt(offset, out var clipOffset);
                var onAir = clip?.Kind == "ident" ? MessageFor(channel, slot, clip, now, badClips) ?? clip : clip;
                var preRoll = slot.ClipsLength + slot.Bumper;
                var inBumper = clip is null && offset < preRoll;
                var itemOffset = offset < preRoll ? TimeSpan.Zero : offset - preRoll;
                var remaining = clip is not null ? clip.Length - clipOffset : inBumper ? preRoll - offset : slot.Play - itemOffset;
                if (remaining < TimeSpan.FromMilliseconds(300))
                {
                    await Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
                    continue;
                }

                using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
                active.CurrentRun = run;
                var switched = false;
                var progress = new FfmpegProgress();
                Task<string?>? subsSwitch = null; // set when the program is to restart in place once its subtitles are there
                var started = DateTime.UtcNow;
                var banner = string.Empty;
                var bumperRun = false;
                var clipRun = false;
                var held = false;
                var subtitles = string.Empty;
                string? subsFile = null;
                var watermark = string.Empty;

                try
                {
                    // Copying a subtitle track out of a big file takes a few seconds, so it starts during the ident or bumper.
                    var track = subsBroken.Contains(slot.Item.Id) ? null : SubtitleTrack(slot.Item);
                    var subsJob = track is null ? null : Subtitles.Prepare(track, _mediaEncoder.EncoderPath, _logger);

                    if (onAir is not null && !badClips.Contains(onAir.Path) && System.IO.File.Exists(onAir.Path))
                    {
                        clipRun = true;
                        _logger.LogInformation("QuasiTV: {Channel} {Kind} -> {Clip}", channel.Name, onAir.Kind, Path.GetFileName(onAir.Path));
                        await RunFfmpeg(onAir.Path, "0:a:0?", clipOffset, null, clock, progress, useHw, string.Empty, run.Token).ConfigureAwait(false);
                    }

                    if (inBumper && !bumperBroken)
                    {
                        showBanner = false; // the bumper already says what's on
                        var bumperArgs = Bumper.Build(slot, offset - slot.ClipsLength, Math.Clamp(Config.MaxHeight, 360, 1080), Path.Combine(workDir, "bumper"));
                        if (bumperArgs is not null)
                        {
                            bumperRun = true;
                            _logger.LogInformation("QuasiTV: {Channel} bumper -> {Title}", channel.Name, slot.Item.Name);
                            await RunBumper(bumperArgs, clock, progress, useHw, run.Token).ConfigureAwait(false);
                        }
                    }

                    if (!bumperRun && !clipRun)
                    {
                        if (inBumper || clip is not null)
                        {
                            // Bumper / clip unavailable: hold on the previous frame until the next part starts.
                            held = true;
                            await Task.Delay(remaining, run.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            if (subsJob is not null)
                            {
                                if (!subsJob.IsCompleted && subsWaited.Add(track!.Key))
                                {
                                    // Tuned in mid-program: hold briefly, then pick up at the right moment.
                                    await Task.WhenAny(subsJob, Task.Delay(SubtitleHold, run.Token)).ConfigureAwait(false);
                                    run.Token.ThrowIfCancellationRequested();
                                    clock.Held(DateTime.UtcNow - started);
                                    continue;
                                }

                                if (!subsJob.IsCompleted)
                                {
                                    // Still reading: start without them and switch over once they're there.
                                    subsSwitch = subsJob;
                                    _ = SwitchWhenReady(subsJob, run);
                                }
                                else if (await subsJob.ConfigureAwait(false) is { } assFile)
                                {
                                    subtitles = Subtitles.Filter(assFile, itemOffset);
                                    subsFile = assFile;
                                }
                            }

                            if (showBanner)
                            {
                                try
                                {
                                    // Subtitles arriving restart the program in place: the banner then carries on where it was.
                                    bannerSince ??= started;
                                    var shown = started - bannerSince.Value;
                                    banner = Banner.Filter(slot, ChannelScheduler.Next(channel, slot), now, shown, PictureWidth(slot.Item), PictureHeight(slot.Item), Path.Combine(workDir, "banner"));
                                    if (banner.Length == 0)
                                    {
                                        showBanner = false;
                                    }
                                    else if (subsFile is not null)
                                    {
                                        var quiet = Subtitles.Quiet(subsFile, itemOffset, itemOffset + Banner.Length - shown, Path.Combine(workDir, "banner", "quiet.ass"));
                                        subtitles = Subtitles.Filter(quiet, itemOffset);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    showBanner = false;
                                    _logger.LogWarning(ex, "QuasiTV: banner failed; playing without it");
                                }
                            }

                            watermark = watermarkBroken ? string.Empty : Watermark.Filter(channel.Def.Key, itemOffset, PictureHeight(slot.Item));
                            _logger.LogInformation("QuasiTV: {Channel} playing {Title} from {Offset:hh\\:mm\\:ss}{Trim}{Subs} ({Encoder})", channel.Name, slot.Item.Name, itemOffset, slot.Trimmed ? $", credits cut at {slot.Play:hh\\:mm\\:ss}" : string.Empty, subtitles.Length > 0 ? ", with subtitles" : string.Empty, useHw ? "vaapi" : "x264");
                            await RunFfmpeg(slot.Item.Path, AudioMap(slot.Item), itemOffset, slot.Trimmed ? remaining : null, clock, progress, useHw, subtitles + watermark + banner, run.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    switched = true; // Restart / Skip
                }
                finally
                {
                    active.CurrentRun = null;
                }

                var ended = DateTime.UtcNow;
                if (held)
                {
                    clock.Held(ended - started);
                }
                else
                {
                    // Stopped halfway: the last reading is a moment old. Rather half a second too many than timestamps that go back.
                    var sent = switched && progress.Sent > TimeSpan.Zero ? progress.Sent + TimeSpan.FromSeconds(0.5) : progress.Sent;
                    clock.Sent(now, remaining, sent, ended, !switched);
                }

                if (switched)
                {
                    if (subsSwitch is not { IsCompletedSuccessfully: true, Result: not null })
                    {
                        clock.Jumped(); // Restart / Skip moved the schedule
                    }

                    quickExits = 0;
                    continue;
                }

                // ffmpeg quit almost immediately: GPU encode problem, file shorter than its metadata, or unreadable.
                var expectedMin = TimeSpan.FromSeconds(Math.Min(3, remaining.TotalSeconds * 0.5));
                if (!held && progress.Sent < expectedMin)
                {
                    if (clipRun)
                    {
                        // Joining in a clip's last moments is naturally a very short run; only a clip that had time to play counts as broken.
                        if (remaining > TimeSpan.FromSeconds(2))
                        {
                            _logger.LogWarning("QuasiTV: clip {Clip} failed on {Channel}; skipping it for this stream", onAir!.Path, channel.Name);
                            badClips.Add(onAir.Path);
                        }
                        else
                        {
                            await Task.Delay(200, ct).ConfigureAwait(false);
                        }

                        continue;
                    }

                    if (bumperRun)
                    {
                        _logger.LogWarning("QuasiTV: bumper failed on {Channel}; skipping bumpers for this stream", channel.Name);
                        bumperBroken = true;
                        continue;
                    }

                    if (watermark.Length > 0)
                    {
                        _logger.LogWarning("QuasiTV: stream with the watermark failed on {Title}; leaving it off for this stream", slot.Item.Name);
                        watermarkBroken = true;
                        continue;
                    }

                    if (subtitles.Length > 0)
                    {
                        _logger.LogWarning("QuasiTV: stream with subtitles failed on {Title}; retrying without them", slot.Item.Name);
                        subsBroken.Add(slot.Item.Id);
                        continue;
                    }

                    if (banner.Length > 0)
                    {
                        _logger.LogWarning("QuasiTV: stream with info banner failed on {Title}; retrying without the banner", slot.Item.Name);
                        showBanner = false;
                        continue;
                    }

                    if (useHw)
                    {
                        _logger.LogWarning("QuasiTV: hardware encode failed on {Title}; falling back to software for this stream", slot.Item.Name);
                        useHw = false;
                        continue;
                    }

                    if (++quickExits >= 30)
                    {
                        _logger.LogWarning("QuasiTV: {Channel} keeps failing on {Title}; stopping stream", channel.Name, slot.Item.Name);
                        break;
                    }

                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
                else
                {
                    quickExits = 0;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // viewer left, or a newer tune-in replaced this stream
        }
        catch (IOException)
        {
            // viewer left mid-write
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, true);
                }
            }
            catch (IOException)
            {
                // temp files; not important
            }

            var replaced = active.Replaced.IsCancellationRequested;
            StreamRegistry.Release(channel.Id, active);
            active.Dispose();

            // Viewer left (not replaced by a newer tune-in): remember it; a later return may revert a recent jump.
            if (!replaced)
            {
                JumpManager.OnViewerLeft(channel, DateTime.UtcNow - tunedAt);
            }
        }

        _logger.LogInformation("QuasiTV: stream for {Channel} ended", channel.Name);
    }

    /// <summary>A message of yours that takes the place of this ident, or null. Whatever goes wrong with one, the ident plays.</summary>
    private Clip? MessageFor(QuasiChannel channel, Slot slot, Clip ident, DateTime now, HashSet<string> badClips)
    {
        try
        {
            var message = Messages.ForBreak(channel.Def.Key, slot.StartUtc, ident, now, _logger);
            return message is null || badClips.Contains(message.Path) ? null : message;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "QuasiTV: no message in this break on {Channel}", channel.Name);
            return null;
        }
    }

    /// <summary>Play one library item from <paramref name="offset"/>. If <paramref name="playFor"/> is set (credits cut short),
    /// stop there with a 1.5 s fade to black + audio fade.</summary>
    private async Task RunFfmpeg(string path, string audioMap, TimeSpan offset, TimeSpan? playFor, StreamClock clock, FfmpegProgress progress, bool useHw, string banner, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var maxH = Math.Clamp(Config.MaxHeight, 360, 1080);

        // deinterlace DVDs, square the pixels, cap the height, normalize to 29.97 fps
        var vf = $"yadif=deint=interlaced,scale=trunc(iw*sar/2)*2:ih,setsar=1,scale=-2:'min({maxH},ih)',fps=30000/1001" + banner;
        var af = string.Empty;

        // Starting a program from the top (after a bumper / previous show): short fade in.
        if (offset < TimeSpan.FromSeconds(0.5))
        {
            vf += ",fade=t=in:st=0:d=0.5";
            af = "afade=t=in:st=0:d=0.3";
        }

        if (playFor is TimeSpan pf && pf > TimeSpan.Zero)
        {
            var fadeAt = Math.Max(0, pf.TotalSeconds - 1.5).ToString("0.000", inv);
            var fadeLen = Math.Min(1.5, pf.TotalSeconds).ToString("0.000", inv);
            vf += $",fade=t=out:st={fadeAt}:d={fadeLen}";
            af = (af.Length > 0 ? af + "," : string.Empty) + $"afade=t=out:st={fadeAt}:d={fadeLen}";
        }

        var args = HwInit(useHw);
        // Playback speed, after a head start: the TV has its first seconds to hand sooner and starts earlier.
        args.AddRange(new[] { "-readrate", "1", "-readrate_initial_burst", clock.Burst.ToString("0.###", inv) });
        args.AddRange(new[]
        {
            "-ss", offset.TotalSeconds.ToString("0.000", inv),
            "-i", path,
            "-map", "0:v:0", "-map", audioMap
        });

        if (playFor is TimeSpan t && t > TimeSpan.Zero)
        {
            args.AddRange(new[] { "-t", t.TotalSeconds.ToString("0.000", inv) });
        }

        args.AddRange(new[] { "-vf", useHw ? vf + ",format=nv12,hwupload" : vf });
        if (af.Length > 0)
        {
            args.AddRange(new[] { "-af", af });
        }

        args.AddRange(EncoderArgs(useHw, clock.StreamSeconds));
        await Pump(args, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Play an "Up Next" bumper (inputs + filter graph from <see cref="Bumper.Build"/>).</summary>
    private async Task RunBumper(List<string> bumperArgs, StreamClock clock, FfmpegProgress progress, bool useHw, CancellationToken ct)
    {
        var args = HwInit(useHw);
        var graph = bumperArgs.ToList();
        if (useHw)
        {
            var i = graph.IndexOf("-filter_complex");
            graph[i + 1] = graph[i + 1].Replace("format=yuv420p[bv]", "format=nv12,hwupload[bv]", StringComparison.Ordinal);
        }

        args.AddRange(graph);
        args.AddRange(new[] { "-map", "[bv]", "-map", "[ba]" });
        args.AddRange(EncoderArgs(useHw, clock.StreamSeconds));
        await Pump(args, progress, ct).ConfigureAwait(false);
    }

    private static List<string> HwInit(bool useHw)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
        args.AddRange(FfmpegProgress.Args);
        if (useHw)
        {
            args.AddRange(new[] { "-init_hw_device", $"vaapi=va:{Config.VaapiDevice}", "-filter_hw_device", "va" });
        }

        return args;
    }

    /// <summary>Same output format for programs and bumpers, so they join into one continuous stream.</summary>
    private static IEnumerable<string> EncoderArgs(bool useHw, double tsOffsetSeconds)
    {
        var inv = CultureInfo.InvariantCulture;
        var kbps = Math.Clamp(Config.VideoBitrateKbps, 500, 20000);
        var args = new List<string>();
        if (useHw)
        {
            args.AddRange(new[] { "-c:v", "h264_vaapi", "-profile:v", "high", "-rc_mode", "VBR", "-bf", "0" });
        }
        else
        {
            args.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-profile:v", "high", "-level", "4.1", "-pix_fmt", "yuv420p" });
        }

        args.AddRange(new[]
        {
            // A place to cut every 1.5 s. Jellyfin hands the TV pieces of 3 s and waits for three of them: with 2 s between
            // cuts those held 10 s of program, now 9.
            "-g", "45",
            "-b:v", kbps.ToString(inv) + "k", "-maxrate", (kbps * 3 / 2).ToString(inv) + "k", "-bufsize", (kbps * 2).ToString(inv) + "k",
            "-c:a", "aac", "-ac", "2", "-ar", "48000", "-b:a", "192k",
            "-sn", "-dn",
            "-f", "mpegts", "-muxdelay", "0",
            "-output_ts_offset", tsOffsetSeconds.ToString("0.000", inv),
            "pipe:1"
        });
        return args;
    }

    private async Task Pump(List<string> args, FfmpegProgress progress, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_mediaEncoder.EncoderPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = new Process { StartInfo = psi };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data) && !progress.Read(e.Data))
            {
                _logger.LogWarning("QuasiTV ffmpeg: {Line}", e.Data);
            }
        };

        proc.Start();
        proc.BeginErrorReadLine();

        try
        {
            await proc.StandardOutput.BaseStream.CopyToAsync(Response.Body, 81920, ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // already gone
                }
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Audio track to play: the first track in a preferred language (skipping commentary),
    /// else the file's default track, else the first one. Falls back to "0:a:0?" if Jellyfin has no stream info.</summary>
    private string AudioMap(BaseItem item)
    {
        try
        {
            // Jellyfin's stream numbers also count sidecar files (an external .srt comes first and shifts everything),
            // so tracks are addressed by their position among the file's own audio tracks ("0:a:1"), not by that number.
            var audio = item.GetMediaStreams().Where(m => m.Type == MediaStreamType.Audio && !m.IsExternal).OrderBy(m => m.Index).ToList();
            if (audio.Count <= 1)
            {
                return "0:a:0?";
            }

            static bool Commentary(MediaStream m) => (m.Title ?? string.Empty).Contains("comment", StringComparison.OrdinalIgnoreCase);
            var prefs = (Config.PreferredAudioLanguages ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var lang in prefs)
            {
                var hit = audio.FirstOrDefault(m => !Commentary(m) && string.Equals(m.Language, lang, StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    return "0:a:" + audio.IndexOf(hit).ToString(CultureInfo.InvariantCulture) + "?";
                }
            }

            // No preferred language: the original beats a dub in some third language, and next to a dub a Japanese track is the original.
            var pick = audio.FirstOrDefault(m => !Commentary(m) && string.Equals(m.Language, "jpn", StringComparison.OrdinalIgnoreCase))
                ?? audio.FirstOrDefault(m => m.IsDefault && !Commentary(m)) ?? audio[0];
            return "0:a:" + audio.IndexOf(pick).ToString(CultureInfo.InvariantCulture) + "?";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "QuasiTV: no stream info for {Item}; using the first audio track", item.Name);
            return "0:a:0?";
        }
    }

    /// <summary>How long a viewer tuning in waits for subtitles before the program starts without them.</summary>
    private static readonly TimeSpan SubtitleHold = TimeSpan.FromSeconds(5);

    /// <summary>Height of the picture after scaling, so the watermark keeps its size relative to it.</summary>
    private static int PictureHeight(BaseItem item)
    {
        var max = Math.Clamp(Config.MaxHeight, 360, 1080);
        var height = item.Height;
        return height > 0 ? Math.Min(max, height) : max;
    }

    /// <summary>Width of the picture after scaling. Old DVDs have pixels that aren't square, so the shape it's meant to have counts.</summary>
    private static int PictureWidth(BaseItem item)
    {
        var shape = item.Width > 0 && item.Height > 0 ? (double)item.Width / item.Height : 16 / 9.0;
        var ratio = item.GetMediaStreams().FirstOrDefault(s => s.Type == MediaStreamType.Video)?.AspectRatio?.Split(':');
        if (ratio?.Length == 2
            && double.TryParse(ratio[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
            && double.TryParse(ratio[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
            && w > 0 && h > 0)
        {
            shape = w / h;
        }

        return (int)(PictureHeight(item) * Math.Clamp(shape, 0.5, 3));
    }

    private Subtitles.Track? SubtitleTrack(BaseItem item)
    {
        try
        {
            return Subtitles.For(item);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "QuasiTV: no subtitle info for {Item}", item.Name);
            return null;
        }
    }

    /// <summary>Restart the running program in place once its subtitles are ready.</summary>
    private static async Task SwitchWhenReady(Task<string?> job, CancellationTokenSource run)
    {
        if (await job.ConfigureAwait(false) is null)
        {
            return;
        }

        try
        {
            await run.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // that program is already over
        }
    }

    private static string? WideArt(BaseItem item)
    {
        if (item.HasImage(ImageType.Thumb, 0))
        {
            return "Thumb";
        }

        if (item.HasImage(ImageType.Backdrop, 0))
        {
            return "Backdrop";
        }

        return item.HasImage(ImageType.Primary, 0) ? "Primary" : null;
    }

    private static string XmlTvTime(DateTime utc)
        => utc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
}
