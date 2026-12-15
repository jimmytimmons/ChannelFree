using System.Globalization;
using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// "Up Next" card, rendered live by ffmpeg in the channel stream (no pre-rendering): the coming show's artwork with a slow
/// zoom, a soft dark fade at the bottom, "Up next", the title, the episode (or the year of a film) and your own logo
/// (CablePackage/banner-logo.png), with a soft synth stinger mixed low. Same look as the tune-in <see cref="Banner"/>.
/// </summary>
public static class Bumper
{
    private static readonly object Gate = new();
    private static readonly string[] SoundExt = { ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".flac" };

    /// <summary>Folder for your own stingers (random pick per bumper); empty = bundled stinger.</summary>
    public static string SoundsDir => Path.Combine(ChannelScheduler.BaseDir(), "bumper-sounds");

    /// <summary>ffmpeg input + filter arguments (everything before the encoder options). Output labels: [bv] video, [ba] audio.</summary>
    public static List<string>? Build(Slot slot, TimeSpan offset, int height, string workDir)
    {
        var fonts = Banner.FontDir();
        if (fonts is null || slot.Bumper <= offset)
        {
            return null;
        }

        var item = slot.Item;
        var title = (item is Episode e ? e.SeriesName ?? e.Series?.Name : null) ?? item.Name ?? string.Empty;
        var detail = (item is Episode ? item.Name : item.ProductionYear?.ToString(CultureInfo.InvariantCulture)) ?? string.Empty;
        var (sound, custom) = PickSound(Stinger());
        return Compose(title, detail, Backdrop(item), Banner.Logo(), sound, custom, Plugin.Instance!.Configuration.BumperVolumeDb, slot.Bumper.TotalSeconds, offset.TotalSeconds, height, fonts, workDir);
    }

    internal static List<string> Compose(string title, string detail, string? image, string? logo, string? sound, bool custom, int volumeDb, double seconds, double offset, int height, string fonts, string workDir)
    {
        static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(workDir);
        title = Banner.Readable(fonts, title);
        detail = Banner.Readable(fonts, detail);

        // Sizes are drawn for a 720-line picture and scaled from there.
        var h = height;
        var w = (int)Math.Round(h * 16 / 9.0 / 2) * 2;
        var u = h / 720.0;
        var margin = 64 * u;

        // ---- inputs
        // The background is made ONCE (a single frame at 1.5x size), then zoompan makes the frames from it.
        var cw = w * 3 / 2;
        var ch = h * 3 / 2;
        var args = new List<string>();
        if (image is not null)
        {
            args.AddRange(new[] { "-i", image });
        }
        else
        {
            // No art: a plain dark-to-salmon gradient.
            args.AddRange(new[] { "-f", "lavfi", "-i", $"gradients=s={cw}x{ch}:c0=0x1E1E26:c1=0x8A5048:x0=0:y0={ch}:x1={cw}:y1=0:nb_colors=2:speed=0.00001:rate=1:duration=1" });
        }

        if (sound is not null)
        {
            args.AddRange(new[] { "-i", sound });
        }
        else
        {
            args.AddRange(new[] { "-f", "lavfi", "-t", N(seconds), "-i", "anullsrc=r=48000:cl=stereo" });
        }

        // ---- video
        var frames = (int)Math.Ceiling(seconds * 30000 / 1001.0);
        var v = new StringBuilder();
        v.Append(CultureInfo.InvariantCulture, $"[0:v]trim=end_frame=1,scale={cw}:{ch}:force_original_aspect_ratio=increase,crop={cw}:{ch},setsar=1,format=yuv420p[zp];");
        v.Append(CultureInfo.InvariantCulture, $"color=c=0x0A0A0E:s=16x{ch}:d=1,trim=end_frame=1,format=rgba,geq=r=10:g=10:b=14:a='240*clip((Y/H-0.4)/0.6,0,1)',scale={cw}:{ch}:flags=neighbor[zs];");
        v.Append(CultureInfo.InvariantCulture, $"[zp][zs]overlay,zoompan=z='1.0+0.06*on/{frames}':x='iw/2-(iw/zoom/2)':y='ih/2-(ih/zoom/2)':d={frames}:s={w}x{h}:fps=30000/1001");

        var logoRoom = logo is null ? 0 : (int)Math.Round(250 * u);
        if (logo is not null)
        {
            v.Append(CultureInfo.InvariantCulture, $"[zb];movie=filename='{Subtitles.Escape(logo)}',scale={logoRoom}:{(int)Math.Round(56 * u)}:force_original_aspect_ratio=decrease,format=rgba,");
            v.Append(CultureInfo.InvariantCulture, $"loop=loop=-1:size=1,setpts=N/(30*TB),trim=duration={N(seconds)},fade=t=in:st=0.7:d=0.5:alpha=1[zl];");
            v.Append(CultureInfo.InvariantCulture, $"[zb][zl]overlay=x=W-w-{N(margin)}:y=H-h-{N(42 * u)}:eof_action=pass");
        }

        var files = 0;
        void Line(string text, FontFile font, double size, string color, double baseline, double from)
        {
            var file = Path.Combine(workDir, $"b{files++}.txt");
            File.WriteAllText(file, text);
            v.Append(CultureInfo.InvariantCulture, $",drawtext=fontfile='{Subtitles.Escape(font.Path)}':textfile='{Subtitles.Escape(file)}':expansion=none:fontcolor={color}");
            v.Append(CultureInfo.InvariantCulture, $":fontsize={N(size)}:x={N(margin)}:y=h-{N(baseline)}:y_align=baseline:alpha='clip((t-{N(from)})/0.5,0,1)'");
        }

        // The lowest line stops before the logo. Without a detail line that is the title.
        var full = w - (2 * margin);
        var beside = logo is null ? full : full - logoRoom - (30 * u);
        var lift = detail.Length > 0 ? 60 * u : 0;
        var label = Banner.Font(fonts, "Gelasio-Italic.ttf", "DejaVuSans.ttf", "Up next");
        var bold = Banner.Font(fonts, "Gelasio-Bold.ttf", "DejaVuSans-Bold.ttf", title);
        var (titleText, titleSize) = Banner.Fit(bold, title, string.Empty, 90 * u, 40 * u, lift > 0 ? full : beside);
        Line("Up next", label, 38 * u, Banner.Accent, (56 * u) + lift + (titleSize * 0.8) + (16 * u), 0.3);
        Line(titleText, bold, titleSize, "white", (56 * u) + lift, 0.5);
        if (detail.Length > 0)
        {
            var plain = Banner.Font(fonts, "Gelasio-Regular.ttf", "DejaVuSans.ttf", detail);
            var (detailText, detailSize) = Banner.Fit(plain, detail, string.Empty, 33 * u, 26 * u, beside);
            Line(detailText, plain, detailSize, Banner.Soft, 56 * u, 0.7);
        }

        v.Append(CultureInfo.InvariantCulture, $",fade=t=in:st=0:d=0.5,fade=t=out:st={N(Math.Max(0.5, seconds - 0.6))}:d=0.6");
        v.Append(CultureInfo.InvariantCulture, $",trim=start={N(offset)},setpts=PTS-STARTPTS,realtime,format=yuv420p[bv];");

        // ---- audio: stinger mixed low, starts 0.3 s in, fades with the picture
        var level = custom ? "loudnorm=I=-16:TP=-2," : string.Empty;
        v.Append(CultureInfo.InvariantCulture, $"[1:a]{level}volume={Math.Clamp(volumeDb, -40, 6)}dB,aresample=48000,aformat=channel_layouts=stereo,adelay=300|300,afade=t=out:st={N(Math.Max(0.3, seconds - 0.8))}:d=0.8,apad,atrim=0:{N(seconds)},");
        v.Append(CultureInfo.InvariantCulture, $"atrim=start={N(offset)},asetpts=PTS-STARTPTS,arealtime[ba]");

        args.AddRange(new[] { "-filter_complex", v.ToString() });
        return args;
    }

    private static string? Backdrop(BaseItem item)
    {
        var owner = item is Episode ep && ep.Series is not null ? (BaseItem)ep.Series : item;
        foreach (var candidate in new[] { owner, item })
        {
            foreach (var type in new[] { ImageType.Backdrop, ImageType.Thumb })
            {
                try
                {
                    if (candidate.HasImage(type, 0))
                    {
                        var p = candidate.GetImagePath(type, 0);
                        if (!string.IsNullOrEmpty(p) && File.Exists(p))
                        {
                            return p;
                        }
                    }
                }
                catch (Exception)
                {
                    // try the next one
                }
            }
        }

        return null;
    }

    private static (string? Path, bool Custom) PickSound(string? bundled)
    {
        try
        {
            if (Directory.Exists(SoundsDir))
            {
                var files = Directory.GetFiles(SoundsDir).Where(f => SoundExt.Contains(Path.GetExtension(f).ToLowerInvariant())).ToArray();
                if (files.Length > 0)
                {
                    return (files[Random.Shared.Next(files.Length)], true);
                }
            }
        }
        catch (Exception)
        {
            // fall back to the bundled stinger
        }

        return (bundled, false);
    }

    /// <summary>The bundled stinger, written next to the plugin settings once.</summary>
    private static string? Stinger()
    {
        lock (Gate)
        {
            try
            {
                var dir = Path.Combine(ChannelScheduler.BaseDir(), "bumper");
                Directory.CreateDirectory(dir);
                var stinger = Path.Combine(dir, "stinger.mp3");
                if (!File.Exists(stinger))
                {
                    var asm = typeof(Plugin).Assembly;
                    var res = asm.GetManifestResourceNames().FirstOrDefault(r => r.EndsWith(".stinger.mp3", StringComparison.OrdinalIgnoreCase));
                    if (res is null)
                    {
                        return null;
                    }

                    using var src = asm.GetManifestResourceStream(res)!;
                    using var dst = File.Create(stinger);
                    src.CopyTo(dst);
                }

                return stinger;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
