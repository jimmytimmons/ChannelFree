using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.QuasiTV.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>A short video file played between programs: a station ident or a commercial.</summary>
public sealed class Clip
{
    public string Path { get; set; } = string.Empty;

    public long Ticks { get; set; }

    /// <summary>"ident", "commercial" or "message" (for the log).</summary>
    public string Kind { get; set; } = "ident";

    [JsonIgnore]
    public TimeSpan Length => TimeSpan.FromTicks(Ticks);
}

/// <summary>
/// Your own clips between programs, read from folders next to the plugin's settings file:
///   CablePackage/idents/                 station idents for every channel
///   CablePackage/idents/{channel key}/   idents for one channel (used instead of the shared ones when it has files)
///   CablePackage/commercials/{channel key}/   commercials, only on channels that have this folder
/// Clips never go through the library, so they never show up in the guide: the scheduler adds their
/// length to the front of the next program, like the "Up Next" bumper. Lengths are read once with ffprobe and cached.
/// </summary>
public static class Clips
{
    private static readonly string[] VideoExt = { ".mp4", ".m4v", ".mkv", ".mov", ".ts", ".webm", ".avi", ".mpg", ".mpeg" };
    private static readonly TimeSpan ListFor = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxLength = TimeSpan.FromMinutes(10);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTime At, List<Clip> Clips)> Listed = new(StringComparer.Ordinal);
    private static Dictionary<string, Probed>? _probed;
    private static Func<string?>? _ffprobe;
    private static ILogger? _logger;

    public static string IdentsDir => System.IO.Path.Combine(ChannelScheduler.BaseDir(), "idents");

    public static string CommercialsDir => System.IO.Path.Combine(ChannelScheduler.BaseDir(), "commercials");

    /// <param name="ffprobePath">Asked each time: Jellyfin only knows its ffprobe path once startup has finished.</param>
    public static void Init(Func<string?> ffprobePath, ILogger logger)
    {
        _ffprobe = ffprobePath;
        _logger = logger;
        try
        {
            // Make the folders visible so people can find where clips go. Both start empty = nothing plays.
            Directory.CreateDirectory(IdentsDir);
            Directory.CreateDirectory(CommercialsDir);
        }
        catch (Exception)
        {
            // read-only config folder: clips simply stay off
        }
    }

    /// <summary>One clip by its path, or null when it is missing or not usable.</summary>
    public static Clip? Read(string file, string kind)
    {
        lock (Gate)
        {
            var ticks = File.Exists(file) ? LengthTicks(file) : 0;
            return ticks > 0 ? new Clip { Path = file, Ticks = ticks, Kind = kind } : null;
        }
    }

    /// <summary>Idents for a channel: its own folder when that has clips, else the shared folder.</summary>
    public static IReadOnlyList<Clip> Idents(string channelKey)
    {
        var own = List(System.IO.Path.Combine(IdentsDir, channelKey), "ident");
        return own.Count > 0 ? own : List(IdentsDir, "ident");
    }

    /// <summary>Commercials for a channel: only its own folder (no folder or an empty one = no commercials).</summary>
    public static IReadOnlyList<Clip> Commercials(string channelKey)
        => List(System.IO.Path.Combine(CommercialsDir, channelKey), "commercial");

    /// <summary>Added to a channel's schedule fingerprint, so adding/removing clips or changing the settings re-plans it.
    /// Empty while nothing would play, so installs without clips keep their current plan.</summary>
    public static string Signature(string channelKey, PluginConfiguration cfg)
    {
        var idents = cfg.ShowIdents ? Idents(channelKey) : Array.Empty<Clip>();
        var ads = cfg.ShowCommercials ? Commercials(channelKey) : Array.Empty<Clip>();
        if (idents.Count == 0 && ads.Count == 0)
        {
            return string.Empty;
        }

        return $"|i{idents.Count}:{idents.Sum(c => c.Ticks)}:{cfg.IdentReplacesBumper}|a{ads.Count}:{ads.Sum(c => c.Ticks)}:{cfg.CommercialsPerBreak}|e{cfg.BreaksBetweenEpisodes}";
    }

    private static List<Clip> List(string dir, string kind)
    {
        lock (Gate)
        {
            if (Listed.TryGetValue(dir, out var hit) && DateTime.UtcNow - hit.At < ListFor)
            {
                return hit.Clips;
            }

            var clips = new List<Clip>();
            try
            {
                if (Directory.Exists(dir))
                {
                    foreach (var file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.Ordinal))
                    {
                        if (!VideoExt.Contains(System.IO.Path.GetExtension(file).ToLowerInvariant()))
                        {
                            continue;
                        }

                        var ticks = LengthTicks(file);
                        if (ticks > 0)
                        {
                            clips.Add(new Clip { Path = file, Ticks = ticks, Kind = kind });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "QuasiTV: couldn't read clips in {Dir}", dir);
            }

            Listed[dir] = (DateTime.UtcNow, clips);
            return clips;
        }
    }

    /// <summary>Clip length in ticks (0 = not usable: unreadable, no picture, no sound, or too long). Cached per file size + date.</summary>
    private static long LengthTicks(string file)
    {
        var info = new FileInfo(file);
        _probed ??= LoadCache();
        if (_probed.TryGetValue(file, out var p) && p.Size == info.Length && p.Modified == info.LastWriteTimeUtc.Ticks)
        {
            return p.Ticks;
        }

        var ffprobe = _ffprobe?.Invoke();
        if (string.IsNullOrEmpty(ffprobe))
        {
            return 0; // Jellyfin is still starting: don't cache a miss
        }

        var ticks = Probe(ffprobe, file);
        _probed[file] = new Probed { Size = info.Length, Modified = info.LastWriteTimeUtc.Ticks, Ticks = ticks };
        foreach (var gone in _probed.Keys.Where(k => !File.Exists(k)).ToList())
        {
            _probed.Remove(gone);
        }

        try
        {
            File.WriteAllText(CachePath(), JsonSerializer.Serialize(_probed));
        }
        catch (Exception)
        {
            // non-fatal: probed again after a restart
        }

        return ticks;
    }

    private static long Probe(string ffprobe, string file)
    {
        try
        {
            var psi = new ProcessStartInfo(ffprobe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-v", "error", "-show_entries", "format=duration:stream=codec_type", "-of", "json", file })
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi)!;
            proc.ErrorDataReceived += (_, _) => { };
            proc.BeginErrorReadLine();
            var read = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(15000))
            {
                proc.Kill(entireProcessTree: true);
                _logger?.LogWarning("QuasiTV: clip {File} took too long to read; skipping it", file);
                return 0;
            }

            using var doc = JsonDocument.Parse(read.GetAwaiter().GetResult());
            var kinds = doc.RootElement.TryGetProperty("streams", out var streams)
                ? streams.EnumerateArray().Select(s => s.TryGetProperty("codec_type", out var t) ? t.GetString() : null).ToList()
                : new List<string?>();
            var seconds = doc.RootElement.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var d)
                && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s2) ? s2 : 0;

            // Every part of a channel stream carries picture + sound; a silent clip would make players stumble.
            if (!kinds.Contains("video") || !kinds.Contains("audio") || seconds < 0.5 || seconds > MaxLength.TotalSeconds)
            {
                _logger?.LogWarning("QuasiTV: clip {File} skipped (needs a video and an audio track, 0.5 s to {Max} min long)", file, MaxLength.TotalMinutes);
                return 0;
            }

            return TimeSpan.FromSeconds(seconds).Ticks;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "QuasiTV: couldn't read clip {File}; skipping it", file);
            return 0;
        }
    }

    private static string CachePath() => System.IO.Path.Combine(ChannelScheduler.BaseDir(), "clips.json");

    private static Dictionary<string, Probed> LoadCache()
    {
        try
        {
            if (File.Exists(CachePath()))
            {
                return JsonSerializer.Deserialize<Dictionary<string, Probed>>(File.ReadAllText(CachePath())) ?? new();
            }
        }
        catch (Exception)
        {
            // corrupt: probe again
        }

        return new Dictionary<string, Probed>();
    }

    private sealed class Probed
    {
        public long Size { get; set; }

        public long Modified { get; set; }

        public long Ticks { get; set; }
    }
}
