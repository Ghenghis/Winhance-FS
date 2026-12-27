using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Winhance.Infrastructure.Features.Agent.Board;

/// <summary>
/// Reads HermesProof's files as its own runtime (Node) reads them, and hashes a value as it does: names in the order of
/// their UTF-16 units, no spaces, numbers and texts written like JavaScript writes them. The last of two equal names counts
/// and half of a surrogate pair is kept, since agents cut texts in the middle of an emoji.
/// </summary>
internal static class HermesJson
{
    private const int MaxDepth = 512;

    /// <summary>The object in a file or line; null when it is damaged or something else.</summary>
    public static Dictionary<string, object?>? Parse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaxDepth });
            return reader.Read() && Value(ref reader) is Dictionary<string, object?> o && !reader.Read() ? o : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The SHA-256 HermesProof gives an object, less one of its names.</summary>
    public static string Hash(IReadOnlyDictionary<string, object?> value, string without)
    {
        var text = new StringBuilder();
        Write(value.Where(p => p.Key != without), text);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    private static object? Value(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var o = new Dictionary<string, object?>(StringComparer.Ordinal);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var name = Text(ref reader);
                    reader.Read();
                    o[name] = Value(ref reader);
                }

                return o;
            case JsonTokenType.StartArray:
                var list = new List<object?>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    list.Add(Value(ref reader));
                }

                return list;
            case JsonTokenType.String:
                return Text(ref reader);
            case JsonTokenType.Number:
                return reader.GetDouble();
            case JsonTokenType.Null:
                return null;
            default:
                return reader.TokenType == JsonTokenType.True;
        }
    }

    /// <summary>A text or name. The reader's own way refuses half a surrogate pair.</summary>
    private static string Text(ref Utf8JsonReader reader)
    {
        var raw = Encoding.UTF8.GetString(reader.ValueSpan);
        if (!reader.ValueIsEscaped)
        {
            return raw;
        }

        var text = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\')
            {
                text.Append(raw[i]);
                continue;
            }

            i++;
            switch (raw[i])
            {
                case 'b': text.Append('\b'); break;
                case 'f': text.Append('\f'); break;
                case 'n': text.Append('\n'); break;
                case 'r': text.Append('\r'); break;
                case 't': text.Append('\t'); break;
                case 'u':
                    text.Append((char)ushort.Parse(raw.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                    i += 4;
                    break;
                default: text.Append(raw[i]); break;
            }
        }

        return text.ToString();
    }

    private static void Write(IEnumerable<KeyValuePair<string, object?>> names, StringBuilder text)
    {
        var first = true;
        foreach (var (name, value) in names.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            text.Append(first ? '{' : ',');
            first = false;
            Write(name, text);
            text.Append(':');
            Write(value, text);
        }

        text.Append(first ? "{}" : "}");
    }

    private static void Write(object? value, StringBuilder text)
    {
        switch (value)
        {
            case Dictionary<string, object?> o:
                Write((IEnumerable<KeyValuePair<string, object?>>)o, text);
                break;
            case List<object?> list:
                text.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    text.Append(i > 0 ? "," : string.Empty);
                    Write(list[i], text);
                }

                text.Append(']');
                break;
            case string s:
                Write(s, text);
                break;
            case double d:
                text.Append(Number(d));
                break;
            case bool b:
                text.Append(b ? "true" : "false");
                break;
            default:
                text.Append("null");
                break;
        }
    }

    private static void Write(string value, StringBuilder text)
    {
        text.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var pair = char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]);
            if (pair)
            {
                text.Append(c).Append(value[++i]);
            }
            else if (c is '"' or '\\')
            {
                text.Append('\\').Append(c);
            }
            else if (c < ' ' || char.IsSurrogate(c))
            {
                text.Append(c switch { '\b' => "\\b", '\f' => "\\f", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", _ => $"\\u{(int)c:x4}" });
            }
            else
            {
                text.Append(c);
            }
        }

        text.Append('"');
    }

    /// <summary>A number as JavaScript writes it: the fewest digits that read back the same, with an exponent only from 1e21 and
    /// below 1e-6.</summary>
    internal static string Number(double value)
    {
        if (!double.IsFinite(value) || value == 0)
        {
            return value == 0 ? "0" : "null";
        }

        // .NET finds the same digits ("1.25E-07"), but puts them down in its own way.
        var parts = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture).Split('E');
        var dot = parts[0].IndexOf('.');
        var digits = parts[0].Replace(".", string.Empty, StringComparison.Ordinal);
        var point = (dot < 0 ? digits.Length : dot) + (parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0);
        point -= digits.Length - digits.TrimStart('0').Length;
        digits = digits.Trim('0');
        var text = point is > 21 or <= -6
            ? $"{digits[0]}{(digits.Length > 1 ? "." + digits[1..] : string.Empty)}e{(point > 0 ? "+" : "-")}{Math.Abs(point - 1)}"
            : point <= 0 ? "0." + new string('0', -point) + digits
            : point >= digits.Length ? digits.PadRight(point, '0')
            : digits[..point] + "." + digits[point..];
        return value < 0 ? "-" + text : text;
    }
}
