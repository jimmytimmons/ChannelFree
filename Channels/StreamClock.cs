namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// Where a live stream is. A tune-in gets a head start: its first seconds are sent as fast as they can be made, so the
/// TV fills its buffer at once, and the stream then stays that far ahead of the clock. The schedule is read at
/// <see cref="Position"/>, not at the time of day, so nothing is played twice or cut when a program ends.
/// </summary>
public sealed class StreamClock
{
    /// <summary>How far a stream may run ahead. Players ask for 2 pieces of 3 to 6 seconds before they start.</summary>
    public static readonly TimeSpan HeadStart = TimeSpan.FromSeconds(10);

    /// <summary>A file this much shorter than Jellyfin says has still been played to its end.</summary>
    private static readonly TimeSpan ShortFile = TimeSpan.FromSeconds(5);

    /// <summary>ffmpeg counts to the start of its last picture or sound, and the two end at different moments. This much room
    /// between parts keeps timestamps from going back.</summary>
    private const double Room = 0.2;

    private bool _jumped;

    /// <summary>How far ahead of the clock the stream is.</summary>
    public TimeSpan Lead { get; private set; }

    /// <summary>The timestamp the next part starts at.</summary>
    public double StreamSeconds { get; private set; }

    /// <summary>Seconds the next part may send at full speed (0 = send at playback speed).</summary>
    public double Burst => _jumped || HeadStart - Lead < TimeSpan.FromSeconds(1) ? 0 : (HeadStart - Lead).TotalSeconds;

    /// <summary>The moment in the schedule that is sent next.</summary>
    public DateTime Position(DateTime utcNow) => utcNow + Lead;

    /// <summary>Nothing was sent for a while: the viewer's picture stands still and the schedule moves on.</summary>
    public void Held(TimeSpan wall) => StreamSeconds += wall.TotalSeconds;

    /// <summary>A part ended.</summary>
    /// <param name="from">Position at which it started.</param>
    /// <param name="planned">What was left of it.</param>
    /// <param name="sent">How much of it was sent.</param>
    /// <param name="utcNow">When it ended.</param>
    /// <param name="finished">False when it was stopped halfway.</param>
    public void Sent(DateTime from, TimeSpan planned, TimeSpan sent, DateTime utcNow, bool finished)
    {
        StreamSeconds += sent > TimeSpan.Zero ? sent.TotalSeconds + Room : 0;
        var left = planned - sent;
        var to = from + (finished && sent > TimeSpan.Zero && left > TimeSpan.Zero && left < ShortFile ? planned : sent);
        var lead = to - utcNow;
        Lead = lead < TimeSpan.Zero ? TimeSpan.Zero : lead;
    }

    /// <summary>Restart or Skip: the schedule itself moved, so follow the clock again. What the TV has buffered stays buffered.</summary>
    public void Jumped()
    {
        Lead = TimeSpan.Zero;
        _jumped = true;
    }
}
