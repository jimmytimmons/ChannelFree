using Jellyfin.Plugin.QuasiTV.Channels;

var failed = 0;
void Check(string what, bool ok) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) { failed++; } }
static TimeSpan S(double s) => TimeSpan.FromSeconds(s);
var t0 = new DateTime(2027, 1, 1, 20, 0, 0, DateTimeKind.Utc);

// ---- StreamClock
var c = new StreamClock();
Check("a tune-in starts at the time of day", c.Position(t0) == t0);
Check("and may send 10 s at full speed", c.Burst == 10);

// 60 s left of a show: 1.5 s to start, 10 s sent ahead, so it is done 51.5 s later.
c.Sent(t0, S(60), S(60), t0 + S(51.5), true);
Check("a show that ended early on the clock leads to its real end", c.Position(t0 + S(51.5)) == t0 + S(60));
Check("timestamps follow what was sent, with a little room", Math.Abs(c.StreamSeconds - 60.2) < 1e-6);
Check("the lead is topped up", Math.Abs(c.Burst - 1.5) < 1e-6);

// A whole evening: programs never replayed, never skipped.
c = new StreamClock();
var clock = t0; var at = t0; var exact = true; var least = S(99);
for (var i = 0; i < 40; i++)
{
    var pos = c.Position(clock);
    exact &= i == 0 || Math.Abs((pos - at).TotalSeconds) < 0.011;
    var len = S(i % 3 == 0 ? 20 : i % 3 == 1 ? 5 : 1300);
    var burst = Math.Min(c.Burst, len.TotalSeconds);
    clock += S(1.5 + Math.Max(burst / 3, len.TotalSeconds - burst));
    c.Sent(pos, len, len, clock, true);
    at = pos + len;
    clock += S(0.01);
    if (i > 2 && c.Lead < least) { least = c.Lead; }
}

Check("40 programs in a row join up exactly", exact);
Check("and the stream stays ahead of the clock", least > S(3));

c = new StreamClock();
c.Sent(t0, S(60), S(58.5), t0 + S(50), true);
Check("a file 1.5 s shorter than its metadata counts as played", c.Position(t0 + S(50)) == t0 + S(60));
c = new StreamClock();
c.Sent(t0, S(600), S(58), t0 + S(50), true);
Check("a file that breaks off goes on where it broke off", c.Position(t0 + S(50)) == t0 + S(58));
c = new StreamClock();
c.Sent(t0, S(600), S(6), t0 + S(3), false);
Check("stopped halfway (subtitles arrived): goes on from there", c.Position(t0 + S(3)) == t0 + S(6));
c = new StreamClock();
c.Sent(t0, S(600), S(0), t0 + S(0.3), true);
Check("nothing sent: back to the clock", c.Position(t0 + S(0.3)) == t0 + S(0.3) && c.StreamSeconds == 0);
c = new StreamClock();
c.Sent(t0, S(600), S(30), t0 + S(21), false);
c.Jumped();
Check("Restart/Skip starts at the clock, not 10 s in", c.Position(t0 + S(21)) == t0 + S(21));
Check("and does not pile up a second buffer", c.Burst == 0);
c = new StreamClock();
c.Sent(t0, S(60), S(60), t0 + S(49.4), true);
Check("a little more than 10 s ahead: the end of the show is not sent twice", c.Position(t0 + S(49.4)) == t0 + S(60));
c = new StreamClock();
c.Held(S(5));
Check("a hold moves the timestamps, not the lead", c.StreamSeconds == 5 && c.Lead == TimeSpan.Zero);

// ---- FfmpegProgress
var p = new FfmpegProgress();
Check("progress lines are swallowed", p.Read("frame=12") && p.Read("out_time_us=2500000") && p.Read("progress=continue") && p.Read("stream_0_0_q=-0.0") && p.Read("speed=   1x"));
Check("and give the length sent", p.Sent == S(2.5));
Check("errors are passed on", !p.Read("[h264 @ 0x55] error while decoding MB 12 3, bytestream=-5") && !p.Read("Conversion failed!"));
Check("N/A is ignored", p.Read("out_time_us=N/A") && p.Sent == S(2.5));

Console.WriteLine(failed == 0 ? "all passed" : failed + " FAILED");
return failed == 0 ? 0 : 1;
