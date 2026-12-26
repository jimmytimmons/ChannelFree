using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>A message of your own on the channels: a clip that takes the place of a station ident from one moment to another.</summary>
public sealed class Message
{
    public string Id { get; set; } = string.Empty;

    /// <summary>What the clip is called in the library when it also plays before films.</summary>
    public string Name { get; set; } = string.Empty;

    public DateTime StartUtc { get; set; }

    public DateTime EndUtc { get; set; }

    /// <summary>Channel keys; null = every channel, also ones added later.</summary>
    public List<string>? Channels { get; set; }

    /// <summary>1 = every break, 2 = every other break, and so on.</summary>
    public int Every { get; set; } = 1;

    public bool BeforeFilms { get; set; }

    /// <summary>How many breaks it was shown in, all channels together.</summary>
    public int Shown { get; set; }

    public DateTime? LastShownUtc { get; set; }

    public bool OnAt(DateTime now) => StartUtc <= now && now < EndUtc;

    public bool Covers(string channelKey) => Channels is null || Channels.Contains(channelKey, StringComparer.OrdinalIgnoreCase);
}

/// <summary>Whose turn it is on one channel. Nothing here touches Jellyfin or the disk, so it can be checked on its own.</summary>
public sealed class MessageTurns
{
    private readonly Dictionary<string, long> _shownAt = new(StringComparer.Ordinal);
    private DateTime _break = DateTime.MinValue;
    private string? _answer;
    private long _count;
    private long? _last;

    /// <summary>The message for the break that starts at <paramref name="breakStart"/>, or null for the normal ident.
    /// The same break always gets the same answer (a player that reconnects sees the same thing), as long as that message is still on.
    /// <paramref name="isNew"/> is true the first time a break gets a message.</summary>
    public string? For(DateTime breakStart, IReadOnlyList<Message> on, out bool isNew)
    {
        isNew = false;
        if (breakStart == _break)
        {
            return on.Any(m => m.Id == _answer) ? _answer : null;
        }

        _break = breakStart;
        _count++;
        var since = _last is null ? long.MaxValue : _count - _last.Value;

        // The most frequent message sets the pace, and each one keeps to its own; the one shown longest ago goes first,
        // so several messages take turns and a rare one isn't crowded out by a frequent one.
        var pace = on.Count == 0 ? 1 : on.Min(m => m.Every);
        _answer = on.Where(m => since >= pace && (!_shownAt.TryGetValue(m.Id, out var at) || _count - at >= m.Every))
            .OrderBy(m => _shownAt.GetValueOrDefault(m.Id, 0))
            .FirstOrDefault()?.Id;
        if (_answer is not null)
        {
            _last = _count;
            _shownAt[_answer] = _count;
            isNew = true;
        }

        return _answer;
    }
}

/// <summary>
/// Your own messages. A look (CablePackage/looks/{key}.mp4) is a clip without words; the words arrive as a
/// transparent picture that is laid over it. The result is CablePackage/messages/{id}.mp4, and messages.json keeps when
/// and where each one is shown. The schedule and the guide never know about any of it: a message takes the time
/// of a station ident at the moment that ident would have played.
/// </summary>
public static partial class Messages
{
    public const int Width = 1280;
    public const int Height = 720;
    public const int MaxPicture = 4 * 1024 * 1024;
    public const int MaxMessages = 200;

    /// <summary>The folder inside the film pre-roll folder. Clips in it only play while their message is on.</summary>
    public const string FilmFolder = "Messages";

    private static readonly TimeSpan SameLength = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MakeFor = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim Making = new(1, 1);
    private static readonly Dictionary<string, MessageTurns> Turns = new(StringComparer.OrdinalIgnoreCase);
    private static List<Message>? _all;

    private static string LooksDir => Path.Combine(ChannelScheduler.BaseDir(), "looks");

    private static string Dir => Path.Combine(ChannelScheduler.BaseDir(), "messages");

    private static string ListPath => Path.Combine(ChannelScheduler.BaseDir(), "messages.json");

    public static bool IsId(string? id) => id is not null && IdPattern().IsMatch(id);

    public static string ClipPath(string id) => Path.Combine(Dir, id + ".mp4");

    public static IReadOnlyList<string> Looks()
        => Directory.Exists(LooksDir)
            ? Directory.GetFiles(LooksDir, "*.mp4").Select(f => Path.GetFileNameWithoutExtension(f)).Where(k => LookPattern().IsMatch(k)).OrderBy(k => k, StringComparer.Ordinal).ToList()
            : Array.Empty<string>();

    /// <summary>Copies of every message.</summary>
    public static IReadOnlyList<Message> All()
    {
        lock (Gate)
        {
            return Load().Select(Copy).ToList();
        }
    }

    /// <summary>The clip that takes the place of <paramref name="ident"/> in this break, or null for the ident itself.</summary>
    public static Clip? ForBreak(string channelKey, DateTime breakStart, Clip ident, DateTime now, ILogger logger)
    {
        lock (Gate)
        {
            var on = Load().Where(m => m.OnAt(now) && m.Covers(channelKey) && Fits(m, ident)).ToList();
            if (!Turns.TryGetValue(channelKey, out var turns))
            {
                Turns[channelKey] = turns = new MessageTurns();
            }

            var id = turns.For(breakStart, on, out var isNew);
            if (id is null)
            {
                return null;
            }

            if (isNew)
            {
                var m = on.First(x => x.Id == id);
                m.Shown++;
                m.LastShownUtc = now;
                TrySave(logger);
            }

            return Clips.Read(ClipPath(id), "message");
        }
    }

    /// <summary>Ids of the messages that play before films right now.</summary>
    public static IReadOnlyList<string> BeforeFilms(DateTime now)
    {
        try
        {
            lock (Gate)
            {
                return Load().Where(m => m.BeforeFilms && m.OnAt(now)).Select(m => m.Id).ToList();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A list that can't be read must not cost anyone the usual pre-roll.
            return Array.Empty<string>();
        }
    }

    /// <summary>The message a library clip belongs to: "x" for "{root}/Messages/x/Hello.mp4", null for any other clip,
    /// "" for something in that folder that is no message's.</summary>
    public static string? FilmClipOf(string root, string? path)
    {
        if (!string.Equals(Seasons.TopName(root, path), FilmFolder, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var id = Seasons.TopName(Path.Combine(root, FilmFolder), path);
        return IsId(id) ? id : string.Empty;
    }

    /// <summary>Save when and where a message is shown. Its clip has to be there already.</summary>
    public static void Set(Message m, string filmFolder, ILibraryMonitor monitor, ILogger logger)
    {
        var now = DateTime.UtcNow;
        lock (Gate)
        {
            // Only those still to come or on count; the ones that are over are a line in a file.
            if (Load().Count(x => x.Id != m.Id && x.EndUtc > now) >= MaxMessages)
            {
                throw new InvalidOperationException("There are too many messages; delete some first.");
            }
        }

        // The copy for films comes first: if that fails nothing is on yet, and whoever asked is told so.
        var films = m.BeforeFilms && m.EndUtc > now;
        if (films)
        {
            PlaceFilmClip(m, filmFolder, monitor);
        }

        lock (Gate)
        {
            var all = Load();
            var old = all.FirstOrDefault(x => x.Id == m.Id);
            var next = Copy(m);
            next.Shown = old?.Shown ?? 0;
            next.LastShownUtc = old?.LastShownUtc;
            Save(all.Where(x => x.Id != m.Id).Append(next).ToList());
        }

        if (!films)
        {
            try
            {
                RemoveFilmClip(m.Id, filmFolder, monitor);
            }
            catch (Exception ex)
            {
                // It is off already; a copy that stays behind plays nowhere.
                logger.LogWarning(ex, "QuasiTV: couldn't remove a message's copy for films");
            }
        }
    }

    /// <summary>Take a message off and delete its clip.</summary>
    public static void Remove(string id, string filmFolder, ILibraryMonitor monitor)
    {
        lock (Gate)
        {
            var all = Load();
            if (all.Any(x => x.Id == id))
            {
                Save(all.Where(x => x.Id != id).ToList());
            }

            foreach (var file in new[] { ClipPath(id) + ".part.mp4", ClipPath(id) }.Where(File.Exists))
            {
                File.Delete(file);
            }
        }

        RemoveFilmClip(id, filmFolder, monitor);
    }

    /// <summary>Lay the words over a look. Returns what went wrong, or null.</summary>
    public static async Task<string?> Make(string id, string look, byte[] picture, string ffmpeg, ILogger logger, CancellationToken ct)
    {
        if (!LookPattern().IsMatch(look) || !File.Exists(Path.Combine(LooksDir, look + ".mp4")))
        {
            return "There is no look with that name.";
        }

        if (!IsPicture(picture))
        {
            return $"The words have to be a {Width}x{Height} PNG picture.";
        }

        await Making.WaitAsync(ct).ConfigureAwait(false);
        var words = Path.Combine(Path.GetTempPath(), "cablepackage-words-" + Guid.NewGuid().ToString("N") + ".png");
        var part = ClipPath(id) + ".part.mp4";
        try
        {
            Directory.CreateDirectory(Dir);
            var under = Path.Combine(LooksDir, look + ".mp4");
            var length = Clips.Read(under, "look")?.Length ?? TimeSpan.Zero;
            if (length <= TimeSpan.Zero)
            {
                return "That look can't be read.";
            }

            await File.WriteAllBytesAsync(words, picture, ct).ConfigureAwait(false);
            var error = await Run(ffmpeg, MakeArgs(under, words, part, length), ct).ConfigureAwait(false);
            if (error is not null)
            {
                logger.LogWarning("QuasiTV: message clip failed: {Error}", error);
                return "The clip couldn't be made.";
            }

            File.Move(part, ClipPath(id), overwrite: true);

            // Read here once, so a clip that would never be shown is found out now and not in the middle of a break.
            return Clips.Read(ClipPath(id), "message") is null ? "The clip can't be read." : null;
        }
        finally
        {
            TryDelete(words);
            TryDelete(part);
            Making.Release();
        }
    }

    public static List<string> MakeArgs(string look, string words, string target, TimeSpan length)
    {
        var inv = CultureInfo.InvariantCulture;
        var seconds = length.TotalSeconds;
        var end = Math.Max(0, seconds - 0.7).ToString("0.000", inv);
        return new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
            "-i", look,
            "-loop", "1", "-framerate", "30", "-i", words,
            "-filter_complex",
            $"[0:v]scale={Width}:{Height},setsar=1[b];[1:v]format=rgba,fade=t=in:st=0.6:d=0.7:alpha=1[w];[b][w]overlay=0:0:format=auto,fade=t=out:st={end}:d=0.6,format=yuv420p[v]",
            "-map", "[v]", "-map", "0:a:0", "-t", seconds.ToString("0.000", inv),
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "19", "-g", "60", "-r", "30", "-threads", "2",
            "-c:a", "copy", "-movflags", "+faststart", target
        };
    }

    /// <summary>A PNG of the right size, judged by its header; ffmpeg reads the rest.</summary>
    public static bool IsPicture(byte[] b)
    {
        ReadOnlySpan<byte> head = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52 };
        return b.Length is > 33 and <= MaxPicture
            && b.AsSpan(0, 16).SequenceEqual(head)
            && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(16, 4)) == Width
            && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(20, 4)) == Height;
    }

    /// <summary>A file name out of what somebody typed: letters, digits, spaces and a little punctuation.</summary>
    public static string FileName(string name)
    {
        var kept = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '\'' or ',' or '!' or '-' ? c : ' ').ToArray());
        kept = Spaces().Replace(kept, " ").Trim();
        return kept.Length == 0 ? "Message" : kept.Length > 60 ? kept[..60].TrimEnd() : kept;
    }

    private static bool Fits(Message m, Clip ident)
        => Clips.Read(ClipPath(m.Id), "message") is { } clip && (clip.Length - ident.Length).Duration() <= SameLength;

    private static async Task<string?> Run(string ffmpeg, List<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpeg) { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MakeFor);
        using var proc = Process.Start(psi)!;
        try
        {
            var said = await proc.StandardError.ReadToEndAsync(limit.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return proc.ExitCode == 0 ? null : said;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "it took too long";
        }
        finally
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
    }

    /// <summary>Films only take library items as pre-rolls, so the clip is copied into the pre-roll library's folder.</summary>
    private static void PlaceFilmClip(Message m, string filmFolder, ILibraryMonitor monitor)
    {
        if (filmFolder.Length == 0 || !Directory.Exists(filmFolder))
        {
            return;
        }

        var dir = Path.Combine(filmFolder, FilmFolder, m.Id);
        var file = Path.Combine(dir, FileName(m.Name) + ".mp4");
        Directory.CreateDirectory(dir);
        foreach (var other in Directory.GetFiles(dir).Where(f => f != file))
        {
            File.Delete(other);
        }

        // Under another name until it is whole, so a scan can't read half a clip.
        File.Copy(ClipPath(m.Id), file + ".part", overwrite: true);
        File.Move(file + ".part", file, overwrite: true);
        monitor.ReportFileSystemChanged(file);
    }

    private static void RemoveFilmClip(string id, string filmFolder, ILibraryMonitor monitor)
    {
        if (filmFolder.Length == 0 || !IsId(id))
        {
            return;
        }

        var dir = Path.Combine(filmFolder, FilmFolder, id);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
            monitor.ReportFileSystemChanged(dir);
        }
    }

    private static List<Message> Load()
    {
        if (_all is not null)
        {
            return _all;
        }

        if (!File.Exists(ListPath))
        {
            return _all = new List<Message>();
        }

        // An unreadable list throws: it must not be replaced by an empty one.
        return _all = JsonSerializer.Deserialize<List<Message>>(File.ReadAllText(ListPath)) ?? new List<Message>();
    }

    private static void Save(List<Message> all)
    {
        Directory.CreateDirectory(ChannelScheduler.BaseDir());
        File.WriteAllText(ListPath + ".part", JsonSerializer.Serialize(all, Json));
        File.Move(ListPath + ".part", ListPath, overwrite: true);
        _all = all;
    }

    private static void TrySave(ILogger logger)
    {
        try
        {
            Save(_all!);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "QuasiTV: couldn't save how often messages were shown");
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception)
        {
            // a leftover temp file; not important
        }
    }

    private static Message Copy(Message m) => new()
    {
        Id = m.Id, Name = m.Name, StartUtc = m.StartUtc, EndUtc = m.EndUtc, Channels = m.Channels?.ToList(),
        Every = m.Every, BeforeFilms = m.BeforeFilms, Shown = m.Shown, LastShownUtc = m.LastShownUtc
    };

    [GeneratedRegex("^[a-z0-9]{8,40}\\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}\\z")]
    private static partial Regex LookPattern();

    [GeneratedRegex(" {2,}")]
    private static partial Regex Spaces();
}
