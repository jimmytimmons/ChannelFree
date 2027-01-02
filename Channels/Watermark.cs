using System.Globalization;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// The station's mark in the bottom right corner, now and then. The picture is your own transparent PNG,
/// CablePackage/watermark.png (or watermark-&lt;channel key&gt;.png for one channel); without the file nothing is drawn.
/// It fades in for a few seconds and leaves again, so it never sits on a TV long enough to burn in.
/// </summary>
public static class Watermark
{
    private const double FirstAt = 180; // seconds into a program: past the cold open and the info banner
    private const double Fade = 1.2;

    /// <summary>Filter steps that draw the mark, or an empty string when there is none to draw.</summary>
    public static string Filter(string channelKey, TimeSpan offset, int pictureHeight)
    {
        var config = Plugin.Instance!.Configuration;
        if (config.WatermarkEveryMinutes <= 0 || config.WatermarkSeconds <= 0)
        {
            return string.Empty;
        }

        var dir = ChannelScheduler.BaseDir();
        var file = Path.Combine(dir, $"watermark-{channelKey}.png");
        if (!File.Exists(file))
        {
            file = Path.Combine(dir, "watermark.png");
        }

        return File.Exists(file) ? Build(file, offset, pictureHeight, config.WatermarkEveryMinutes * 60, config.WatermarkSeconds) : string.Empty;
    }

    internal static string Build(string file, TimeSpan offset, int pictureHeight, double every, double seconds)
    {
        static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        seconds = Math.Max(seconds, 2 * Fade);
        every = Math.Max(every, seconds + 1);
        var height = Math.Max(16, (int)Math.Round(pictureHeight * 0.06));
        var margin = Math.Max(8, (int)Math.Round(pictureHeight * 0.05));

        // Counted in the program's own time, so tuning in (or a restart for subtitles) doesn't bring it up again.
        var clock = $"(T+{N(offset.TotalSeconds - FirstAt)})";
        var turn = $"mod({clock},{N(every)})";
        var level = $"gte({clock},0)*clip(min({turn},{N(seconds)}-{turn})/{N(Fade)},0,1)";

        // Nothing is drawn until the mark is due: working out an invisible one slows down the first seconds after tuning in.
        var since = offset.TotalSeconds - FirstAt;
        var due = since < 0 ? -since : since % every < seconds ? 0 : every - (since % every);

        // One still picture repeated for ever; only its transparency changes. Drawn small first, so that costs next to nothing.
        return "[wmbase];"
            + $"movie=filename='{Subtitles.Escape(file)}',scale=-1:{height},format=rgba,loop=loop=-1:size=1,setpts=(N/10+{N(due)})/TB,"
            + $"geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)':a='alpha(X,Y)*{level}'[wm];"
            + $"[wmbase][wm]overlay=x=W-w-{margin}:y=H-h-{margin}:shortest=1";
    }
}
