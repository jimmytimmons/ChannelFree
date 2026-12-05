using Jellyfin.Plugin.QuasiTV.Configuration;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// The "Time Machine" channel: every show in the library, but only the episodes first aired in a window of
/// a few years. The window moves forward one year each calendar month and starts over when it reaches the present.
/// Off until you turn it on in the channel editor.
/// </summary>
public static class TimeMachine
{
    public const string Key = "timemachine";

    /// <summary>The years on air in a given month. Pure, so it can be checked for any month ahead of time.</summary>
    /// <param name="year">Calendar year of the month asked about.</param>
    /// <param name="month">Calendar month (1-12) asked about.</param>
    /// <param name="firstYear">First year of the window in the starting month (and after each wrap).</param>
    /// <param name="years">Width of the window in years.</param>
    /// <param name="startYear">Calendar year the channel started in.</param>
    /// <param name="startMonth">Calendar month (1-12) the channel started in.</param>
    public static (int From, int To) Window(int year, int month, int firstYear, int years, int startYear, int startMonth)
    {
        years = Math.Clamp(years, 1, 50);
        var from = firstYear;
        var steps = ((year * 12) + month) - ((startYear * 12) + startMonth);
        var y = startYear;
        var m = startMonth;
        for (var i = 0; i < steps; i++)
        {
            m++;
            if (m > 12)
            {
                m = 1;
                y++;
            }

            // One year forward each month; past the present = back to the beginning.
            from++;
            if (from + years - 1 > y)
            {
                from = firstYear;
            }
        }

        return (from, from + years - 1);
    }

    /// <summary>The window right now. The first call remembers this month as the channel's starting month.</summary>
    public static (int From, int To) Window(PluginConfiguration cfg, DateTime now)
    {
        if (!TryParseMonth(cfg.TimeMachineStartMonth, out var sy, out var sm))
        {
            sy = now.Year;
            sm = now.Month;
            cfg.TimeMachineStartMonth = $"{sy:D4}-{sm:D2}";
            try
            {
                Plugin.Instance?.SaveConfiguration();
            }
            catch (Exception)
            {
                // read-only config: the window simply restarts with the server
            }
        }

        return Window(now.Year, now.Month, cfg.TimeMachineFirstYear, cfg.TimeMachineYears, sy, sm);
    }

    public static bool InWindow(DateTime? aired, (int From, int To) window)
        => aired is DateTime d && d.Year >= window.From && d.Year <= window.To;

    public static string Label((int From, int To) window)
        => window.From == window.To ? window.From.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{window.From}–{window.To}";

    private static bool TryParseMonth(string? text, out int year, out int month)
    {
        year = 0;
        month = 0;
        var parts = (text ?? string.Empty).Split('-');
        return parts.Length == 2
            && int.TryParse(parts[0], out year) && int.TryParse(parts[1], out month)
            && year > 1900 && month is >= 1 and <= 12;
    }
}
