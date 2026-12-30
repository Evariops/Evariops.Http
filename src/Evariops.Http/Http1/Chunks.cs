using Evariops.Http.Buffers;
using Evariops.Http.Protocol;

namespace Evariops.Http.Http1;

/// <summary>
/// Reads a body sent in chunks, whatever the pieces it comes in. Strict where two servers could understand a body differently: sizes are
/// hexadecimal digits, lines end with CR LF, and what is behind a size is an extension, whole. Those are read, bounded, and dropped.
/// </summary>
internal struct Chunks
{
    private enum At : byte
    {
        Size,
        SizeEnd,

        // What may be behind a size: ;name, ;name=value and ;name="value", with space around each of them, but not at the end (RFC 9112, 7.1.1)
        AfterSize,
        BeforeName,
        Name,
        AfterName,
        BeforeValue,
        Value,
        Quoted,
        Escaped,
        AfterQuoted,

        Data,
        DataEnd,
        DataEnd2,
        TrailerStart,
        Trailer,
        TrailerEnd,
        LastEnd,
        Over,
    }

    private const int MostDigits = 64; // of which the first may be zeros
    private const int MostExtensions = 16 * 1024, MostTrailers = 16 * 1024;

    private At _at;
    private long _left;
    private int _digits, _extensions, _trailers;
    private bool _hasName, _hasColon; // of the trailer that is being read, which may come in pieces

    public readonly bool IsOver => _at == At.Over;

    /// <summary>The lines behind the body, each with its end; null, there are none.</summary>
    public PooledBuffer? Trailers { get; private set; }

    /// <summary>Takes what it can of <paramref name="input"/>, and adds the bytes of the body to <paramref name="body"/>, <paramref name="room"/> at most.</summary>
    public int Read(ReadOnlySpan<byte> input, PooledBuffer body, long room)
    {
        int i = 0;
        while (i < input.Length && _at != At.Over)
        {
            byte c = input[i];
            switch (_at)
            {
                case At.Size:
                    int digit = HexValue(c);
                    if (digit <= 0xF)
                    {
                        if (++_digits > MostDigits || _left >> 56 != 0)
                            RequestException.Throw(400, "A chunk is too large.");
                        _left = (_left << 4) | (uint)digit;
                    }
                    else if (_digits == 0)
                    {
                        RequestException.Throw(400, "A chunk has no size.");
                    }
                    else if (c == '\r')
                    {
                        _at = At.SizeEnd;
                    }
                    else if (c is (byte)';' or (byte)' ' or (byte)'\t')
                    {
                        _at = c == ';' ? At.BeforeName : At.AfterSize;
                    }
                    else
                    {
                        RequestException.Throw(400, "The size of a chunk is no number.");
                    }

                    i++;
                    break;

                case >= At.AfterSize and <= At.AfterQuoted:
                    _at = ++_extensions <= MostExtensions ? Extend(_at, c) : NoExtension();
                    i++;
                    break;

                case At.SizeEnd:
                    Expect(c, '\n');
                    i++;
                    _digits = 0;
                    _at = _left == 0 ? At.TrailerStart : At.Data;
                    break;

                case At.Data:
                    int count = (int)Math.Min(Math.Min(input.Length - i, _left), room);
                    if (count == 0)
                        return i;
                    body.Write(input.Slice(i, count));
                    i += count;
                    room -= count;
                    _left -= count;
                    if (_left == 0)
                        _at = At.DataEnd;
                    break;

                case At.DataEnd:
                    Expect(c, '\r');
                    i++;
                    _at = At.DataEnd2;
                    break;

                case At.DataEnd2:
                    Expect(c, '\n');
                    i++;
                    _at = At.Size;
                    break;

                case At.TrailerStart:
                    if (c == '\r')
                    {
                        _at = At.LastEnd;
                        i++;
                    }
                    else
                    {
                        _hasName = _hasColon = false;
                        _at = At.Trailer;
                    }

                    break;

                case At.Trailer:
                    ReadOnlySpan<byte> rest = input[i..];
                    int end = rest.IndexOf((byte)'\r');
                    int length = end < 0 ? rest.Length : end;
                    if ((_trailers += length + 2) > MostTrailers)
                        RequestException.Throw(431, "The trailers are too large.");
                    ReadOnlySpan<byte> line = rest[..length];
                    if (!_hasColon)
                    {
                        int colon = line.IndexOf((byte)':');
                        ReadOnlySpan<byte> name = colon >= 0 ? line[..colon] : line;
                        _hasName |= !name.IsEmpty;
                        _hasColon = colon >= 0;
                        if (!IsPartOfName(name) || (_hasColon && !_hasName))
                            RequestException.Throw(400, "A trailer is not valid.");
                        line = colon >= 0 ? line[(colon + 1)..] : default;
                    }

                    if (!Grammar.IsValue(line))
                        RequestException.Throw(400, "A trailer is not valid.");
                    (Trailers ??= new PooledBuffer()).Write(rest[..length]);
                    i += length;
                    if (end >= 0)
                    {
                        if (!_hasColon)
                            RequestException.Throw(400, "A trailer has no value.");
                        _at = At.TrailerEnd;
                        i++;
                    }

                    break;

                case At.TrailerEnd:
                    Expect(c, '\n');
                    Trailers!.Write("\n"u8);
                    i++;
                    _at = At.TrailerStart;
                    break;

                case At.LastEnd:
                    Expect(c, '\n');
                    i++;
                    _at = At.Over;
                    break;
            }
        }

        return i;
    }

    /// <summary>One byte more of an extension, and where that is.</summary>
    private static At Extend(At at, byte c)
    {
        bool isSpace = c is (byte)' ' or (byte)'\t', isText = Grammar.IsValue([c]), isToken = Grammar.IsToken([c]);
        return at switch
        {
            At.Quoted when c == '"' => At.AfterQuoted,
            At.Quoted when c == '\\' => At.Escaped,
            At.Quoted or At.Escaped when isText => At.Quoted,
            At.BeforeName or At.BeforeValue when isSpace => at,
            At.BeforeName when isToken => At.Name,
            At.BeforeValue when isToken => At.Value,
            At.BeforeValue when c == '"' => At.Quoted,
            At.Name or At.Value when isToken => at,
            At.Name or At.AfterName when isSpace => At.AfterName,
            At.Name or At.AfterName when c == '=' => At.BeforeValue,
            At.AfterSize or At.Value or At.AfterQuoted when isSpace => At.AfterSize,
            At.AfterSize or At.Name or At.AfterName or At.Value or At.AfterQuoted when c == ';' => At.BeforeName,
            At.Name or At.Value or At.AfterQuoted when c == '\r' => At.SizeEnd,
            _ => NoExtension(),
        };
    }

    private static At NoExtension()
    {
        RequestException.Throw(400, "The extension of a chunk is not valid.");
        return default;
    }

    private static int HexValue(byte c) => (uint)(c - '0') <= 9 ? c - '0' : (uint)((c | 0x20) - 'a') <= 5 ? (c | 0x20) - 'a' + 10 : 16;

    private static bool IsPartOfName(ReadOnlySpan<byte> text) => text.IsEmpty || Grammar.IsToken(text);

    private static void Expect(byte c, char expected)
    {
        if (c != expected)
            RequestException.Throw(400, "The framing of a chunk is not valid.");
    }
}
