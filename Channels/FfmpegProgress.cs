using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>Reads ffmpeg's "-progress pipe:2" lines, which arrive between its error messages, to know how much was sent.</summary>
public sealed partial class FfmpegProgress
{
    /// <summary>ffmpeg arguments that go with this.</summary>
    public static readonly string[] Args = { "-nostats", "-stats_period", "0.2", "-progress", "pipe:2" };

    private long _micros;

    /// <summary>Length of the output so far.</summary>
    public TimeSpan Sent => TimeSpan.FromMicroseconds(Interlocked.Read(ref _micros));

    /// <summary>True if the line was a progress line, false if it is a message for the log.</summary>
    public bool Read(string line)
    {
        var m = Line().Match(line);
        if (!m.Success)
        {
            return false;
        }

        if (m.Groups[1].Value == "out_time_us" && long.TryParse(m.Groups[2].ValueSpan.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us > 0)
        {
            Interlocked.Exchange(ref _micros, us);
        }

        return true;
    }

    [GeneratedRegex(@"^(frame|fps|stream_\d+_\d+_\w+|bitrate|total_size|out_time_us|out_time_ms|out_time|dup_frames|drop_frames|speed|progress)=(.*)$")]
    private static partial Regex Line();
}
