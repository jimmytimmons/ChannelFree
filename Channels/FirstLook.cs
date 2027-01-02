using System.Globalization;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// Before Jellyfin plays a live channel it looks at the stream to learn its picture and sound format: a fixed pause of
/// 3 seconds, then 2 to 15 more, while the viewer waits. It keeps the answer in cache/mediainfo and looks again once the
/// daily cache clean-up removed it (after 30 days). Our channels always send the same format, so the answer is written
/// for it here, and kept fresh. No channel is opened for this.
/// </summary>
public static class FirstLook
{
    /// <summary>Well before the clean-up would take it.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromDays(7);

    /// <summary>Writes what is missing or old. Cheap enough to run with every library check.</summary>
    public static async Task Save(ILibraryManager library, IMediaSourceManager sources, string cachePath, ILogger logger, CancellationToken ct)
    {
        var config = Plugin.Instance?.Configuration;
        if (config is null)
        {
            return;
        }

        var height = Math.Clamp(config.MaxHeight, 360, 1080);
        var hardware = config.UseHardwareEncoding && File.Exists(config.VaapiDevice);
        var dir = Path.Combine(cachePath, "mediainfo");
        var written = 0;
        foreach (var item in library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.LiveTvChannel] }))
        {
            ct.ThrowIfCancellationRequested();
            if (item.Name is not { Length: > 0 } name || ChannelScheduler.FindByName(library, name) is null)
            {
                continue;
            }

            try
            {
                foreach (var source in await sources.GetPlaybackMediaSources(item, null!, false, false, ct).ConfigureAwait(false))
                {
                    // Another tuner may have a channel of the same name.
                    if (string.IsNullOrEmpty(source.OpenToken) || source.Path?.Contains("/QuasiTV/stream/", StringComparison.OrdinalIgnoreCase) != true)
                    {
                        continue;
                    }

                    var file = Path.Combine(dir, source.OpenToken.GetMD5().ToString("N", CultureInfo.InvariantCulture) + ".json");
                    written += await Write(file, Describe(source.Path, height, hardware), ct).ConfigureAwait(false) ? 1 : 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "QuasiTV: couldn't save the format of {Channel}", name);
            }
        }

        if (written > 0)
        {
            logger.LogInformation("QuasiTV: saved the format of {Count} channels for Jellyfin, so they start without a first look", written);
        }
    }

    /// <summary>What Jellyfin would find. The bitrate of the picture stays open, as it does there.</summary>
    internal static MediaInfo Describe(string path, int height, bool hardware)
    {
        var width = (int)Math.Round(height * 16 / 9.0 / 2) * 2;
        return new MediaInfo
        {
            Path = path,
            Protocol = MediaProtocol.Http,
            Container = "ts",
            Bitrate = 192000,
            Formats = [],
            MediaStreams =
            [
                new MediaStream
                {
                    Type = MediaStreamType.Video,
                    Index = 0,
                    Codec = "h264",
                    Profile = "High",
                    Level = hardware && height <= 720 ? 32 : 41,
                    Width = width,
                    Height = height,
                    AspectRatio = "16:9",
                    AverageFrameRate = 30000 / 1001f,
                    RealFrameRate = 30000 / 1001f,
                    PixelFormat = "yuv420p",
                    BitDepth = 8,
                    ColorRange = "tv",
                    TimeBase = "1/90000",
                    NalLengthSize = "0",
                    IsAVC = false,
                    IsAnamorphic = false
                },
                new MediaStream
                {
                    Type = MediaStreamType.Audio,
                    Index = 1,
                    Codec = "aac",
                    Profile = "LC",
                    Channels = 2,
                    ChannelLayout = "stereo",
                    SampleRate = 48000,
                    BitRate = 192000,
                    TimeBase = "1/90000"
                }
            ]
        };
    }

    /// <summary>Returns true if the file was written. Swapped into place, so Jellyfin never reads half of it.</summary>
    private static async Task<bool> Write(string file, MediaInfo info, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(info, JsonDefaults.Options);
        if (File.Exists(file)
            && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < Fresh
            && (await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false)).AsSpan().SequenceEqual(json))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var part = file + ".part";
        await File.WriteAllBytesAsync(part, json, ct).ConfigureAwait(false);
        File.Move(part, file, true);
        return true;
    }
}
