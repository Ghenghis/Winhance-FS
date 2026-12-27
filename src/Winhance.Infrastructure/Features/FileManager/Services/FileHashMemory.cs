using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Remembers the hashes of files that were read before, so that a scan reads only what is new or changed. A file counts
/// as unchanged only when it is the same file on the same drive with the same size, write time and change time: Windows
/// sets the change time at every write, also when a program puts the write time back. What may be deleted is always
/// read again by the caller; this only saves time while looking. Thread-safe.
/// </summary>
public sealed class FileHashMemory
{
    /// <summary>Most files remembered; those not seen for longest are forgotten first.</summary>
    public const int Most = 300_000;

    private const uint Magic = 0x31484657; // "WFH1"

    private readonly object _gate = new();
    private readonly string _file;
    private Dictionary<Stamp, Entry>? _entries;
    private uint _run;
    private bool _changed;

    public FileHashMemory(string file) => _file = file ?? throw new ArgumentNullException(nameof(file));

    /// <summary>What makes a file the same file with the same content.</summary>
    public readonly record struct Stamp(ulong Volume, ulong IdHigh, ulong IdLow, long Size, long Written, long Changed);

    private sealed class Entry
    {
        public string? Quick;
        public string? Full;
        public uint Seen;
    }

    /// <summary>Reads what identifies an open file, or null on a drive that does not tell it reliably.</summary>
    public static Stamp? Of(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 0, out BasicInfo basic, Marshal.SizeOf<BasicInfo>())
            || !GetFileInformationByHandleEx(handle, 18, out IdInfo id, Marshal.SizeOf<IdInfo>())
            || basic.ChangeTime == 0 || (id.High == 0 && id.Low == 0))
        {
            return null; // FAT and some network drives keep no change time
        }

        return new Stamp(id.Volume, id.High, id.Low, RandomAccess.GetLength(handle), basic.LastWriteTime, basic.ChangeTime);
    }

    public string? Find(Stamp stamp, bool full)
    {
        lock (_gate)
        {
            if (!Entries().TryGetValue(stamp, out var entry))
            {
                return null;
            }

            entry.Seen = _run;
            return full ? entry.Full : entry.Quick;
        }
    }

    public void Keep(Stamp stamp, bool full, string hash)
    {
        lock (_gate)
        {
            var entries = Entries();
            if (!entries.TryGetValue(stamp, out var entry))
            {
                entries[stamp] = entry = new Entry();
            }

            entry.Seen = _run;
            if (full)
            {
                entry.Full = hash;
            }
            else
            {
                entry.Quick = hash;
            }

            _changed = true;
        }
    }

    /// <summary>Saves what was learnt. A failure only means that the next scan reads more.</summary>
    public bool Save()
    {
        lock (_gate)
        {
            if (!_changed || _entries == null)
            {
                return true;
            }

            var temp = _file + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                using var memory = new MemoryStream();
                using (var writer = new BinaryWriter(memory, Encoding.ASCII, true))
                {
                    var kept = _entries.OrderByDescending(e => e.Value.Seen).Take(Most).ToList();
                    writer.Write(Magic);
                    writer.Write(_run);
                    writer.Write(kept.Count);
                    foreach (var (s, e) in kept)
                    {
                        writer.Write(s.Volume);
                        writer.Write(s.IdHigh);
                        writer.Write(s.IdLow);
                        writer.Write(s.Size);
                        writer.Write(s.Written);
                        writer.Write(s.Changed);
                        writer.Write(e.Seen);
                        writer.Write(e.Quick ?? string.Empty);
                        writer.Write(e.Full ?? string.Empty);
                    }
                }

                var data = memory.ToArray();
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data);
                    stream.Write(SHA256.HashData(data));
                    stream.Flush(true);
                }

                File.Move(temp, _file, true);
                _changed = false;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException)
                {
                    // Written over the next time.
                }

                return false;
            }
        }
    }

    private Dictionary<Stamp, Entry> Entries()
    {
        if (_entries != null)
        {
            return _entries;
        }

        _entries = new Dictionary<Stamp, Entry>();
        try
        {
            var all = File.ReadAllBytes(_file);
            if (all.Length > 44 && SHA256.HashData(all.AsSpan(0, all.Length - 32)).AsSpan().SequenceEqual(all.AsSpan(all.Length - 32)))
            {
                using var reader = new BinaryReader(new MemoryStream(all, 0, all.Length - 32), Encoding.ASCII);
                if (reader.ReadUInt32() == Magic)
                {
                    _run = reader.ReadUInt32();
                    for (var left = reader.ReadInt32(); left > 0; left--)
                    {
                        var stamp = new Stamp(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64());
                        var seen = reader.ReadUInt32();
                        var (quick, full) = (reader.ReadString(), reader.ReadString());
                        _entries[stamp] = new Entry { Seen = seen, Quick = quick.Length > 0 ? quick : null, Full = full.Length > 0 ? full : null };
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _entries.Clear(); // none yet, or damaged: files are read as the first time
        }

        _run++;
        return _entries;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo
    {
        public ulong Volume, Low, High;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out IdInfo info, int size);
}
