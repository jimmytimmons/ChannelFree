using System.Buffers.Binary;

namespace Jellyfin.Plugin.QuasiTV.Channels;

/// <summary>
/// Just enough of a TrueType reader to know how wide a line of text will be, and whether the font has every letter
/// of it. ffmpeg can't shrink text to fit, so the size has to be right before it starts. Kerning is ignored.
/// </summary>
public sealed class FontFile
{
    private readonly byte[] _data;
    private readonly int _hmtx;
    private readonly int _wideGlyphs;
    private readonly int _cmap;
    private readonly int _segments;
    private readonly double _unitsPerEm;

    public FontFile(string path)
    {
        Path = path;
        _data = File.ReadAllBytes(path);
        var tables = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0, n = U16(4); i < n; i++)
        {
            var at = 12 + (i * 16);
            tables[System.Text.Encoding.ASCII.GetString(_data, at, 4)] = checked((int)U32(at + 8));
        }

        _unitsPerEm = U16(tables["head"] + 18);
        _wideGlyphs = U16(tables["hhea"] + 34);
        _hmtx = tables["hmtx"];

        // The Unicode table for the basic plane (format 4), which every ordinary text font has.
        var cmap = tables["cmap"];
        for (int i = 0, n = U16(cmap + 2); i < n; i++)
        {
            var at = cmap + checked((int)U32(cmap + 4 + (i * 8) + 4));
            if (U16(at) == 4)
            {
                _cmap = at;
                _segments = U16(at + 6) / 2;
                return;
            }
        }

        throw new InvalidDataException("no usable character table in " + path);
    }

    public string Path { get; }

    /// <summary>Width of the text at font size 1.</summary>
    public double Width(string text)
    {
        double units = 0;
        foreach (var c in text)
        {
            units += U16(_hmtx + (Math.Min(Glyph(c), _wideGlyphs - 1) * 4));
        }

        return units / _unitsPerEm;
    }

    public bool Has(string text) => text.All(c => Glyph(c) != 0);

    private int Glyph(char c)
    {
        var ends = _cmap + 14;
        var starts = ends + (_segments * 2) + 2;
        var deltas = starts + (_segments * 2);
        var ranges = deltas + (_segments * 2);
        for (var i = 0; i < _segments; i++)
        {
            if (c > U16(ends + (i * 2)))
            {
                continue;
            }

            var start = U16(starts + (i * 2));
            if (c < start)
            {
                return 0;
            }

            var delta = U16(deltas + (i * 2));
            var range = U16(ranges + (i * 2));
            if (range == 0)
            {
                return (c + delta) & 0xFFFF;
            }

            var glyph = U16(ranges + (i * 2) + range + ((c - start) * 2));
            return glyph == 0 ? 0 : (glyph + delta) & 0xFFFF;
        }

        return 0;
    }

    private int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(at, 2));

    private uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(at, 4));
}
