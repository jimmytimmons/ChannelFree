using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.QuasiTV.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// Film pre-rolls: one of your own clips before a movie that someone plays from the library (not on a channel).
/// Jellyfin asks every <see cref="IIntroProvider"/> what to play first when a client requests a title's intros
/// ("cinema mode"); it finds this class by itself, nothing registers it.
/// Jellyfin only plays intros that are library items, so the clips live in a library of their own whose folder
/// is <see cref="PluginConfiguration.FilmPrerollFolder"/>, and every viewer needs access to that library
/// (hide it from their home screen instead of taking it away). Episodes never get one. Off by default.
/// </summary>
public sealed class Prerolls : IIntroProvider
{
    private static readonly TimeSpan ListFor = TimeSpan.FromSeconds(60);
    private static readonly object Gate = new();
    private static (DateTime At, string Folder, List<(string Path, Guid Id)> Clips) _listed = (DateTime.MinValue, string.Empty, new List<(string Path, Guid Id)>());
    private static Guid _last;
    private readonly ILogger<Prerolls> _logger;

    public Prerolls(ILogger<Prerolls> logger)
    {
        _logger = logger;
    }

    public string Name => "Channel Free film pre-rolls";

    public Task<IEnumerable<IntroInfo>> GetIntros(BaseItem item, User user)
    {
        try
        {
            var cfg = Plugin.Instance?.Configuration;
            if (cfg is null || !Wanted(cfg, item is Movie, item?.Path, user?.Username))
            {
                return Nothing();
            }

            // A clip the viewer may not open would stop playback on some clients, so those viewers get none.
            // Dated folders ("12-01_12-26 Christmas") take over while they are in season, see Seasons.
            var folder = Folder(cfg);
            // A message of your own (see Messages) comes before both while it is on.
            // The library can go on listing a clip for a while after its file is gone.
            var clips = List(folder).Where(c => File.Exists(c.Path)).ToList();
            var ids = Mine(clips, folder, Messages.BeforeFilms(DateTime.UtcNow));
            if (ids.Count == 0)
            {
                ids = Seasons.Choose(clips.Where(c => Messages.FilmClipOf(folder, c.Path) is null), folder, Today(cfg));
            }

            ids = ids.Where(id => BaseItem.LibraryManager.GetItemById<BaseItem>(id, user) is not null).ToList();
            var pick = Pick(ids, _last, Random.Shared.Next());
            if (pick is null)
            {
                return Nothing();
            }

            _last = pick.Value;
            return Task.FromResult<IEnumerable<IntroInfo>>(new[] { new IntroInfo { ItemId = pick.Value } });
        }
        catch (Exception ex)
        {
            // A pre-roll must never stop a film from playing.
            _logger.LogWarning(ex, "Channel Free: no pre-roll this time");
            return Nothing();
        }
    }

    /// <summary>Whether this play gets a pre-roll: switched on, a folder set, a movie that is not itself a pre-roll, and a viewer on the list (an empty list is everyone).</summary>
    public static bool Wanted(PluginConfiguration cfg, bool isMovie, string? itemPath, string? userName)
    {
        var folder = Folder(cfg);
        if (!cfg.FilmPrerolls || !isMovie || folder.Length == 0 || Under(folder, itemPath))
        {
            return false;
        }

        var users = (cfg.FilmPrerollUsers ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return users.Length == 0 || users.Any(u => string.Equals(u, userName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when <paramref name="path"/> is inside <paramref name="folder"/> ("/a/pre" does not contain "/a/prerolls/x").</summary>
    public static bool Under(string folder, string? path)
    {
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(path))
        {
            return false;
        }

        var root = folder.TrimEnd('/', '\\');
        return path.Length > root.Length + 1
            && path.StartsWith(root, StringComparison.Ordinal)
            && (path[root.Length] == '/' || path[root.Length] == '\\');
    }

    /// <summary>One of <paramref name="ids"/>, never <paramref name="last"/> again when there is another to choose.</summary>
    public static Guid? Pick(IReadOnlyList<Guid> ids, Guid last, int roll)
    {
        if (ids.Count == 0)
        {
            return null;
        }

        var pool = ids.Count > 1 ? ids.Where(i => i != last).ToList() : ids;
        return pool[(int)((uint)roll % (uint)pool.Count)];
    }

    /// <summary>The clips of the messages that are on.</summary>
    public static List<T> Mine<T>(IEnumerable<(string Path, T Value)> clips, string folder, IReadOnlyList<string> on)
        => on.Count == 0
            ? new List<T>()
            : clips.Where(c => Messages.FilmClipOf(folder, c.Path) is { Length: > 0 } id && on.Contains(id)).Select(c => c.Value).ToList();

    private static string Folder(PluginConfiguration cfg) => (cfg.FilmPrerollFolder ?? string.Empty).Trim();

    /// <summary>Today's date where the viewers are (the plugin's time zone setting; a container's own clock is often UTC).</summary>
    private static DateOnly Today(PluginConfiguration cfg) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Banner.ResolveTimeZone(cfg.TimeZoneId)));

    /// <summary>Library videos inside the pre-roll folder. Asked of the library at most once a minute.</summary>
    private static List<(string Path, Guid Id)> List(string folder)
    {
        lock (Gate)
        {
            if (_listed.Folder == folder && DateTime.UtcNow - _listed.At < ListFor)
            {
                return _listed.Clips;
            }

            var clips = BaseItem.LibraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { BaseItemKind.Video, BaseItemKind.Movie },
                    Recursive = true,
                    IsVirtualItem = false
                })
                .Where(i => Under(folder, i.Path))
                .Select(i => (i.Path, i.Id))
                .ToList();
            _listed = (DateTime.UtcNow, folder, clips);
            return clips;
        }
    }

    private static Task<IEnumerable<IntroInfo>> Nothing() => Task.FromResult(Enumerable.Empty<IntroInfo>());
}
