using System;
using System.IO;
using System.Text;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>What the head of a GGUF model file says about it. Any part may be missing.</summary>
internal sealed record GgufInfo
{
    public string? Architecture { get; init; }

    public string? Name { get; init; }

    /// <summary>Gets <c>model</c>, <c>projector</c>, <c>adapter</c>...</summary>
    public string? Type { get; init; }

    public string? SizeLabel { get; init; }

    public string? Quantization { get; init; }

    /// <summary>Gets how many files the model is split into; 0 when it is one file.</summary>
    public int SplitCount { get; init; }
}

/// <summary>
/// Reads the head of a GGUF file (versions 2 and 3, little-endian). The file is not trusted: every length is checked
/// against what is left of the file and against a limit before anything is read or skipped, and at most
/// <see cref="MaxRead"/> bytes and <see cref="MaxKeys"/> keys are looked at.
/// </summary>
internal static class GgufHeader
{
    public const int MaxRead = 8 << 20;
    public const int MaxKeys = 4096;
    public const int MaxText = 64 << 10;

    private const uint StringType = 8;
    private const uint ArrayType = 9;

    /// <summary>The names llama.cpp gives the values of <c>general.file_type</c>.</summary>
    private static readonly string?[] FileTypes =
    {
        "F32", "F16", "Q4_0", "Q4_1", null, null, null, "Q8_0", "Q5_0", "Q5_1", "Q2_K", "Q3_K_S", "Q3_K_M", "Q3_K_L", "Q4_K_S", "Q4_K_M",
        "Q5_K_S", "Q5_K_M", "Q6_K", "IQ2_XXS", "IQ2_XS", "Q2_K_S", "IQ3_XS", "IQ3_XXS", "IQ1_S", "IQ4_NL", "IQ3_S", "IQ3_M", "IQ2_S", "IQ2_M",
        "IQ4_XS", "IQ1_M", "BF16", null, null, null, "TQ1_0", "TQ2_0",
    };

    /// <summary>The head of a file; null when it is not a GGUF file, is damaged or cannot be read.</summary>
    public static GgufInfo? Read(string path)
    {
        try
        {
            using var file = new FileStream(ExactPath.For(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 << 10);
            return Read(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static GgufInfo? Read(Stream file)
    {
        var reader = new Reader(file);
        try
        {
            if (reader.UInt32() != 0x46554747 || reader.UInt32() is not (2 or 3))
            {
                return null;
            }

            reader.UInt64(); // tensors
            var keys = reader.UInt64();
            var info = new GgufInfo();
            for (ulong i = 0; i < Math.Min(keys, MaxKeys); i++)
            {
                var key = reader.Text();
                var type = reader.UInt32();
                switch (key)
                {
                    case "general.architecture" when type == StringType:
                        info = info with { Architecture = reader.Text() };
                        break;
                    case "general.name" when type == StringType:
                        info = info with { Name = reader.Text() };
                        break;
                    case "general.type" when type == StringType:
                        info = info with { Type = reader.Text() };
                        break;
                    case "general.size_label" when type == StringType:
                        info = info with { SizeLabel = reader.Text() };
                        break;
                    case "general.file_type" when type == 4:
                        var kind = reader.UInt32() & ~1024u; // 1024: the type was guessed
                        info = info with { Quantization = kind < FileTypes.Length ? FileTypes[kind] : null };
                        break;
                    case "split.count" when type == 2:
                        info = info with { SplitCount = BitConverter.ToUInt16(reader.Bytes(2)) };
                        break;
                    default:
                        if (!reader.Skip(type))
                        {
                            return info; // what was read before the end of what is worth reading
                        }

                        break;
                }
            }

            return info;
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>Reads within the file and the limits; a length beyond either ends the reading.</summary>
    private sealed class Reader(Stream file)
    {
        private readonly byte[] _buffer = new byte[MaxText];
        private int _left = MaxRead;

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if (count > _left)
            {
                throw new EndOfStreamException();
            }

            _left -= count;
            file.ReadExactly(_buffer, 0, count);
            return _buffer.AsSpan(0, count);
        }

        public uint UInt32() => BitConverter.ToUInt32(Bytes(4));

        public ulong UInt64() => BitConverter.ToUInt64(Bytes(8));

        public string Text()
        {
            var length = UInt64();
            return length <= MaxText ? Encoding.UTF8.GetString(Bytes((int)length)) : throw new EndOfStreamException();
        }

        /// <summary>Passes over a value. False when it is of an unknown kind or longer than what may be read.</summary>
        public bool Skip(uint type)
        {
            if (type == StringType)
            {
                return Jump(UInt64(), 1);
            }

            if (type != ArrayType)
            {
                return SizeOf(type) is > 0 and var size && Jump(1, size);
            }

            var of = UInt32();
            var count = UInt64();
            if (of != StringType)
            {
                return SizeOf(of) is > 0 and var each && Jump(count, each);
            }

            for (ulong i = 0; i < count; i++)
            {
                if (_left < 8 || !Jump(UInt64(), 1))
                {
                    return false;
                }
            }

            return true;
        }

        private bool Jump(ulong count, int size)
        {
            var rest = (ulong)Math.Max(file.Length - file.Position, 0);
            if (count > rest / (ulong)size)
            {
                return false;
            }

            file.Seek((long)count * size, SeekOrigin.Current);
            return true;
        }

        private static int SizeOf(uint type) => type switch
        {
            0 or 1 or 7 => 1,
            2 or 3 => 2,
            4 or 5 or 6 => 4,
            10 or 11 or 12 => 8,
            _ => 0,
        };
    }
}
