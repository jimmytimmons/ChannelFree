using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// Subtitles for programs without audio in a preferred language (Japanese anime, foreign shows). A channel is one
/// live stream, so a viewer can't switch a subtitle track on; the text is drawn into the picture instead, and only
/// when nobody could follow the program without it.
///
/// ffmpeg's subtitle filter reads a whole file before its first frame, which is far too slow on a 1 GB episode at
/// tune-in. So the track is first copied out to a small .ass file under CablePackage/subtitles/ and reused from there.
/// </summary>
public static class Subtitles
{
    private static readonly string[] TextCodecs = { "subrip", "srt", "ass", "ssa", "webvtt", "vtt", "mov_text" };
    private static readonly string[] NoLanguage = { "und", "mul", "zxx", "mis", "unk" };
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, Lazy<Task<string?>>> Jobs = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Guid, (DateTime Modified, bool Ok)> Followable = new();

    /// <summary>A subtitle track: the file it is in and its position among that file's subtitle tracks.</summary>
    public sealed record Track(string Key, string File, int Position);

    private static string Dir => Path.Combine(ChannelScheduler.BaseDir(), "subtitles");

    private static string[] Preferred => (Plugin.Instance!.Configuration.PreferredAudioLanguages ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool In(string? language, string[] list)
        => !string.IsNullOrWhiteSpace(language) && list.Contains(language, StringComparer.OrdinalIgnoreCase);

    /// <summary>True when every audio track is labelled, and none is in a preferred language. An unlabelled track
    /// counts as understood: plenty of English files carry no label.</summary>
    internal static bool ForeignAudio(IReadOnlyList<MediaStream> streams, string[] preferred)
    {
        var audio = streams.Where(m => m.Type == MediaStreamType.Audio && !m.IsExternal).ToList();
        return preferred.Length > 0 && audio.Count > 0
            && audio.All(m => !string.IsNullOrWhiteSpace(m.Language) && !In(m.Language, NoLanguage) && !In(m.Language, preferred));
    }

    /// <summary>The best text track in a preferred language: full dialogue before forced or "signs and songs" tracks.</summary>
    internal static MediaStream? Best(IReadOnlyList<MediaStream> streams, string[] preferred)
    {
        static int Rank(MediaStream m)
        {
            var title = m.Title ?? string.Empty;
            bool Says(string word) => title.Contains(word, StringComparison.OrdinalIgnoreCase);
            return (m.IsForced || Says("sign") || Says("song") || Says("forced") ? 4 : 0)
                + (Says("comment") ? 8 : 0)
                + (m.IsHearingImpaired || Says("sdh") ? 1 : 0);
        }

        return streams
            .Where(m => m.Type == MediaStreamType.Subtitle && In(m.Language, preferred) && In(m.Codec, TextCodecs))
            .OrderBy(Rank)
            .ThenBy(m => m.IsExternal ? 1 : 0)
            .ThenBy(m => m.Index)
            .FirstOrDefault();
    }

    /// <summary>The track to draw on this program, or null when it needs none (or has none).</summary>
    public static Track? For(BaseItem item)
    {
        if (!Plugin.Instance!.Configuration.SubtitlesForForeignAudio)
        {
            return null;
        }

        var streams = item.GetMediaStreams();
        var preferred = Preferred;
        if (!ForeignAudio(streams, preferred) || Best(streams, preferred) is not { } best)
        {
            return null;
        }

        var file = best.IsExternal ? best.Path : item.Path;
        if (string.IsNullOrEmpty(file) || !File.Exists(file))
        {
            return null;
        }

        // Jellyfin's numbers also count sidecar files, so a track inside the file is found by its position there.
        var position = best.IsExternal
            ? 0
            : streams.Where(m => m.Type == MediaStreamType.Subtitle && !m.IsExternal).OrderBy(m => m.Index).ToList().IndexOf(best);
        var stamp = File.GetLastWriteTimeUtc(file).Ticks.ToString("x", CultureInfo.InvariantCulture);
        return new Track($"{item.Id:N}-{(best.IsExternal ? "x" : "i")}{best.Index}-{stamp}", file, position);
    }

    /// <summary>False when a program has only foreign audio and no subtitles we can draw: shuffled shows skip those episodes.</summary>
    public static bool CanFollow(BaseItem item)
    {
        if (!Plugin.Instance!.Configuration.SubtitlesForForeignAudio)
        {
            return true;
        }

        try
        {
            // Asked for every episode of a show at each draw, so remembered until the item changes.
            if (Followable.TryGetValue(item.Id, out var known) && known.Modified == item.DateLastSaved)
            {
                return known.Ok;
            }

            var streams = item.GetMediaStreams();
            var ok = !ForeignAudio(streams, Preferred) || Best(streams, Preferred) is not null;
            Followable[item.Id] = (item.DateLastSaved, ok);
            return ok;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>The finished .ass file for a track, copied out on first use. Null = that failed; play without.</summary>
    public static Task<string?> Prepare(Track track, string ffmpeg, ILogger logger)
        => Jobs.GetOrAdd(track.Key, _ => new Lazy<Task<string?>>(() => Task.Run(() => Extract(track, ffmpeg, logger)))).Value;

    /// <summary>Filter steps (starting with ",") that draw the file. Seeking makes ffmpeg's clock start at zero, so the
    /// clock is set to the program's own time for the subtitles and set back afterwards.</summary>
    public static string Filter(string assFile, TimeSpan offset)
    {
        var at = offset.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture);
        return $",setpts=PTS+{at}/TB,subtitles=filename='{Escape(assFile)}',setpts=PTS-{at}/TB";
    }

    /// <summary>A copy of the subtitles that stays silent between two moments of the program, so they don't run into the info banner.
    /// A line that is still up at the end of that gap comes in then.</summary>
    internal static string Quiet(string assFile, TimeSpan from, TimeSpan to, string target)
    {
        static bool Time(string s, out TimeSpan t) => TimeSpan.TryParseExact(s.Trim(), @"h\:mm\:ss\.ff", CultureInfo.InvariantCulture, out t);
        var kept = new List<string>();
        foreach (var line in File.ReadLines(assFile))
        {
            // Dialogue: layer,start,end,style,...
            var parts = line.StartsWith("Dialogue:", StringComparison.Ordinal) ? line.Split(',', 4) : Array.Empty<string>();
            if (parts.Length < 4 || !Time(parts[1], out var start) || !Time(parts[2], out var end) || start >= to || end <= from)
            {
                kept.Add(line);
            }
            else if (end - to > TimeSpan.FromSeconds(0.5))
            {
                parts[1] = to.ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture);
                kept.Add(string.Join(',', parts));
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllLines(target, kept);
        return target;
    }

    internal static string Escape(string path)
        => path.Replace("\\", "/", StringComparison.Ordinal).Replace(":", "\\:", StringComparison.Ordinal).Replace("'", "'\\\\\\''", StringComparison.Ordinal);

    private static async Task<string?> Extract(Track track, string ffmpeg, ILogger logger)
    {
        var target = Path.Combine(Dir, track.Key + ".ass");
        var partial = target + ".part";
        try
        {
            if (File.Exists(target))
            {
                return target;
            }

            Directory.CreateDirectory(Dir);
            var psi = new ProcessStartInfo(ffmpeg) { RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-i", track.File,
                "-map", "0:s:" + track.Position.ToString(CultureInfo.InvariantCulture), "-c:s", "ass", "-f", "ass", partial
            })
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi)!;
            using var limit = new CancellationTokenSource(GiveUpAfter);
            try
            {
                var error = await proc.StandardError.ReadToEndAsync(limit.Token).ConfigureAwait(false);
                await proc.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                if (proc.ExitCode != 0 || !File.Exists(partial) || new FileInfo(partial).Length == 0)
                {
                    logger.LogWarning("QuasiTV: couldn't read the subtitles of {File}: {Error}", track.File, error.Trim());
                    return null;
                }
            }
            finally
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }

            File.Move(partial, target, true);
            return target;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "QuasiTV: couldn't prepare subtitles for {File}", track.File);
            return null;
        }
    }
}
