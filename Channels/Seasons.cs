using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// Seasonal film pre-rolls. A folder (or a clip) directly inside the pre-roll folder whose name starts with
/// two dates, "MM-DD_MM-DD" (for example "12-01_12-26 Christmas"), is in season from the first date to the
/// second, both included, every year; "12-27_01-02" runs over New Year. While any dated folder is in season
/// only its clips play; the rest of the year dated clips never play and the undated ones do.
/// Nothing here touches Jellyfin, so it can be checked on its own.
/// </summary>
public static partial class Seasons
{
    /// <summary>The window in a name such as "12-01_12-26 Christmas" as month*100+day numbers, or null when the name does not start with two real dates.</summary>
    public static (int From, int To)? Window(string? name)
    {
        var m = Dated().Match(name ?? string.Empty);
        if (!m.Success)
        {
            return null;
        }

        var from = Day(m.Groups[1].Value, m.Groups[2].Value);
        var to = Day(m.Groups[3].Value, m.Groups[4].Value);
        return from is null || to is null ? null : (from.Value, to.Value);
    }

    /// <summary>Whether <paramref name="day"/> is inside the window, both ends included. A window whose end is before its start runs over New Year.</summary>
    public static bool InSeason((int From, int To) window, DateOnly day)
    {
        var d = (day.Month * 100) + day.Day;
        return window.From <= window.To
            ? d >= window.From && d <= window.To
            : d >= window.From || d <= window.To;
    }

    /// <summary>The name of the folder or clip directly inside <paramref name="root"/> that <paramref name="path"/> belongs to ("" when the path is not inside it).</summary>
    public static string TopName(string root, string? path)
    {
        var r = (root ?? string.Empty).TrimEnd('/', '\\');
        if (r.Length == 0 || string.IsNullOrEmpty(path) || path.Length <= r.Length + 1
            || !path.StartsWith(r, StringComparison.Ordinal) || (path[r.Length] != '/' && path[r.Length] != '\\'))
        {
            return string.Empty;
        }

        var rest = path[(r.Length + 1)..];
        var cut = rest.IndexOfAny(new[] { '/', '\\' });
        return cut < 0 ? rest : rest[..cut];
    }

    /// <summary>The clips to choose from on <paramref name="day"/>: the ones in season when there are any, otherwise the undated ones.</summary>
    public static List<T> Choose<T>(IEnumerable<(string Path, T Value)> clips, string root, DateOnly day)
    {
        var seasonal = new List<T>();
        var everyday = new List<T>();
        foreach (var (path, value) in clips)
        {
            var window = Window(TopName(root, path));
            if (window is null)
            {
                everyday.Add(value);
            }
            else if (InSeason(window.Value, day))
            {
                seasonal.Add(value);
            }
        }

        return seasonal.Count > 0 ? seasonal : everyday;
    }

    private static int? Day(string month, string day)
    {
        var m = int.Parse(month, CultureInfo.InvariantCulture);
        var d = int.Parse(day, CultureInfo.InvariantCulture);
        return m is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(2024, m) ? (m * 100) + d : null;
    }

    [GeneratedRegex(@"^(\d{2})-(\d{2})_(\d{2})-(\d{2})(?!\d)")]
    private static partial Regex Dated();
}
