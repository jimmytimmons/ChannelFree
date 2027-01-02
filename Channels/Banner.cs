using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// Info banner drawn into the first seconds after tuning in: title, episode and end time, what's next, and a progress
/// line, over a soft dark fade. Your own logo (CablePackage/banner-logo.png, transparent) sits bottom right.
/// (TV apps can't show live-program progress themselves, so we draw it into the picture.)
/// </summary>
public static class Banner
{
    internal const string Accent = "0xE78A79";
    internal const string Soft = "0xF4ECE4";
    private const double FadeIn = 0.4;
    private const double FadeOut = 0.5;

    private static readonly object Gate = new();
    private static string? _fontDir;

    /// <summary>How long the banner stays, or zero when it is off.</summary>
    public static TimeSpan Length => Plugin.Instance!.Configuration.ShowBanner
        ? TimeSpan.FromSeconds(Math.Clamp(Plugin.Instance!.Configuration.BannerSeconds, 2, 30))
        : TimeSpan.Zero;

    /// <summary>Returns the extra filter steps, or "" if the banner is off / fonts unavailable.
    /// <paramref name="shown"/> is how long it has been up already (the program restarts in place when subtitles arrive).
    /// Writes the text into files in <paramref name="workDir"/> (avoids ffmpeg escaping problems).</summary>
    public static string Filter(Slot slot, Slot? next, DateTime nowUtc, TimeSpan shown, int width, int height, string workDir)
    {
        var left = (Length - shown).TotalSeconds;
        var fonts = left > FadeOut ? FontDir() : null;
        if (fonts is null)
        {
            return string.Empty;
        }

        var total = (slot.EndUtc - slot.StartUtc).TotalSeconds;
        var progress = Math.Clamp((nowUtc - slot.StartUtc).TotalSeconds / Math.Max(1, total), 0, 1);
        var until = TimeZoneInfo.ConvertTimeFromUtc(slot.EndUtc, ResolveTimeZone(Plugin.Instance!.Configuration.TimeZoneId));
        return Build(Describe(slot.Item, next?.Item, until), progress, left, shown > TimeSpan.Zero, width, height, fonts, Logo(), workDir);
    }

    /// <summary>What the banner says. The next line names the episode only when the show stays the same.</summary>
    internal static Words Describe(BaseItem item, BaseItem? next, DateTime until)
    {
        var time = until.ToString("h:mm", CultureInfo.InvariantCulture);
        var detail = item is Episode ? item.Name : item.ProductionYear?.ToString(CultureInfo.InvariantCulture);
        var words = new Words(
            (item is Episode e ? e.SeriesName : null) ?? item.Name ?? string.Empty,
            detail ?? string.Empty,
            string.IsNullOrEmpty(detail) ? $"Until {time}" : $", until {time}",
            string.Empty,
            string.Empty);

        if (next is not Episode following)
        {
            return next?.Name is not { Length: > 0 } film
                ? words
                : words with { NextLabel = "Next", Next = next.ProductionYear is int year ? $"{film} ({year})" : film };
        }

        var sameShow = item is Episode current && (current.SeriesId == following.SeriesId && following.SeriesId != Guid.Empty);
        return sameShow && !string.IsNullOrEmpty(following.Name)
            ? words with { NextLabel = "Next episode", Next = following.Name }
            : words with { NextLabel = "Next", Next = following.SeriesName ?? following.Name ?? string.Empty };
    }

    internal static string Build(Words words, double progress, double seconds, bool resumed, int width, int height, string fonts, string? logo, string workDir)
    {
        static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(workDir);

        var detail = Readable(fonts, words.Detail);
        words = words with
        {
            Title = Readable(fonts, words.Title),
            Detail = detail,
            Until = detail.Length == 0 && words.Until.StartsWith(", u", StringComparison.Ordinal) ? "U" + words.Until[3..] : words.Until,
            Next = Readable(fonts, words.Next)
        };

        // Sizes are drawn for a 720-line picture and scaled from there.
        var u = height / 720.0;
        var margin = Math.Min(64 * u, width * 0.05);
        var bar = Math.Max(2, (int)Math.Round(6 * u));
        var shade = (int)Math.Round(330 * u / 2) * 2;
        var logoHeight = (int)Math.Round(50 * u);
        // The logo is at most this wide; text on the two lower lines stops before it.
        var logoRoom = logo is null ? 0 : (int)Math.Round(Math.Min(250 * u, width * 0.3));
        var full = width - (2 * margin);
        var beside = logo is null ? full : full - logoRoom - (30 * u);

        var level = (resumed ? string.Empty : $"min(1,t/{N(FadeIn)})*") + $"clip(({N(seconds)}-t)/{N(FadeOut)},0,1)";
        var fades = (resumed ? string.Empty : $",fade=t=in:st=0:d={N(FadeIn)}:alpha=1") + $",fade=t=out:st={N(seconds - FadeOut)}:d={N(FadeOut)}:alpha=1";
        var files = 0;

        string Text(string text, FontFile font, double size, string color, double x, double baseline)
        {
            var file = Path.Combine(workDir, $"t{files++}.txt");
            File.WriteAllText(file, text);
            return $",drawtext=fontfile='{Subtitles.Escape(font.Path)}':textfile='{Subtitles.Escape(file)}':expansion=none:fontcolor={color}"
                + $":fontsize={N(size)}:x={N(x)}:y=h-{N(baseline)}:y_align=baseline:alpha='{level}':enable='lt(t,{N(seconds)})'";
        }

        var title = Font(fonts, "Gelasio-Bold.ttf", "DejaVuSans-Bold.ttf", words.Title);
        var (titleText, titleSize) = Fit(title, words.Title, string.Empty, 60 * u, 40 * u, full);
        var plain = Font(fonts, "Gelasio-Regular.ttf", "DejaVuSans.ttf", words.Detail);
        var (detailText, detailSize) = Fit(plain, words.Detail, words.Until, 28 * u, 22 * u, beside);

        var text = Text(titleText, title, titleSize, "white", margin, 147 * u)
            + Text(detailText, plain, detailSize, Soft, margin, 94 * u);
        if (words.Next.Length > 0)
        {
            var slanted = Font(fonts, "Gelasio-Italic.ttf", "DejaVuSans.ttf", words.NextLabel);
            var after = (slanted.Width(words.NextLabel) * 28 * u) + (12 * u);
            var name = Font(fonts, "Gelasio-Regular.ttf", "DejaVuSans.ttf", words.Next);
            var (nextText, nextSize) = Fit(name, words.Next, string.Empty, 28 * u, 22 * u, beside - after);
            text += Text(words.NextLabel, slanted, 28 * u, Accent, margin, 48 * u)
                + Text(nextText, name, nextSize, Soft, margin + after, 48 * u);
        }

        // Wider than the picture, whose exact width isn't known here: whatever sticks out is cut off.
        var wide = (int)Math.Min(4096, Math.Ceiling(Math.Max(width, height * 16 / 9.0) * 0.75) * 2);
        var layers = "[bn0];"
            // The shade is worked out once, faded while it is still narrow, and only then widened.
            + $"color=c=black:s=16x{shade}:r=30:d={N(seconds)},format=rgba,trim=end_frame=1,"
            + $"geq=r='if(gte(Y,H-{bar}),75,10)':g='if(gte(Y,H-{bar}),75,10)':b='if(gte(Y,H-{bar}),80,14)':a='if(gte(Y,H-{bar}),245,235*Y/H)',"
            + $"loop=loop=-1:size=1,setpts=N/(30*TB),trim=duration={N(seconds)}{fades},scale={wide}:{shade}:flags=neighbor[bns];"
            + $"color=c={Accent}:s={wide}x{bar}:r=30:d={N(seconds)},format=rgba{fades}[bnp];"
            + "[bn0][bns]overlay=x=0:y=H-h:eof_action=pass[bn1];"
            + $"[bn1][bnp]overlay=x='W*{N(progress)}-w':y=H-h:eof_action=pass";
        if (logo is not null)
        {
            layers += "[bn2];"
                + $"movie=filename='{Subtitles.Escape(logo)}',scale={logoRoom}:{logoHeight}:force_original_aspect_ratio=decrease,format=rgba,"
                + $"loop=loop=-1:size=1,setpts=N/(30*TB),trim=duration={N(seconds)}{fades}[bnl];"
                + $"[bn2][bnl]overlay=x=W-w-{N(margin)}:y=H-h-{N(36 * u)}:eof_action=pass";
        }

        return layers + text;
    }

    /// <summary>Shrinks the line to fit the width, and only then shortens it. <paramref name="tail"/> is never cut.</summary>
    internal static (string Text, double Size) Fit(FontFile font, string text, string tail, double size, double smallest, double width)
    {
        var natural = font.Width(text + tail);
        if (natural * size <= width)
        {
            return (text + tail, size);
        }

        size = Math.Max(smallest, width / natural);
        var line = text + tail;
        for (var keep = text.Length - 1; keep > 0 && font.Width(line) * size > width * 1.0001; keep--)
        {
            line = text[..keep].TrimEnd() + "…" + tail;
        }

        return (line, size);
    }

    /// <summary>The banner's own font, or the plain one when it lacks a letter of the text.</summary>
    internal static FontFile Font(string dir, string name, string fallback, string text)
    {
        var font = new FontFile(Path.Combine(dir, name));
        return font.Has(text) ? font : new FontFile(Path.Combine(dir, fallback));
    }

    /// <summary>Letters neither font has (Japanese episode names, emoji) would come out as empty boxes: leave them out.</summary>
    internal static string Readable(string fonts, string text)
    {
        var widest = new FontFile(Path.Combine(fonts, "DejaVuSans.ttf"));
        return widest.Has(text) ? text : string.Concat(text.Where(c => widest.Has(c.ToString()))).Trim(' ', '-', '(', ')', ':', '·', '、');
    }

    /// <summary>Your own logo for the banner and the "Up Next" card, if there is one.</summary>
    internal static string? Logo()
    {
        var logo = Path.Combine(ChannelScheduler.BaseDir(), "banner-logo.png");
        return File.Exists(logo) ? logo : null;
    }

    internal sealed record Words(string Title, string Detail, string Until, string NextLabel, string Next);

    internal static TimeZoneInfo ResolveTimeZone(string? id)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
        }
        catch (Exception)
        {
            // fall through
        }

        return TimeZoneInfo.Local;
    }

    /// <summary>Extract the bundled fonts next to the plugin settings (once).</summary>
    internal static string? FontDir()
    {
        lock (Gate)
        {
            if (_fontDir is not null)
            {
                return _fontDir;
            }

            try
            {
                var dir = Path.Combine(ChannelScheduler.BaseDir(), "fonts");
                Directory.CreateDirectory(dir);
                var asm = typeof(Plugin).Assembly;
                foreach (var name in new[] { "DejaVuSans.ttf", "DejaVuSans-Bold.ttf", "Gelasio-Regular.ttf", "Gelasio-Bold.ttf", "Gelasio-Italic.ttf" })
                {
                    var target = Path.Combine(dir, name);
                    if (File.Exists(target))
                    {
                        continue;
                    }

                    var res = asm.GetManifestResourceNames().FirstOrDefault(r => r.EndsWith("." + name, StringComparison.OrdinalIgnoreCase));
                    if (res is null)
                    {
                        return null;
                    }

                    using var src = asm.GetManifestResourceStream(res)!;
                    using var dst = File.Create(target);
                    src.CopyTo(dst);
                }

                _fontDir = dir;
                return dir;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
