using System;
using System.Globalization;

namespace Winhance.Core.Features.Common.Helpers;

/// <summary>How speeds are written.</summary>
public enum DataRateUnit
{
    /// <summary>B/s, KB/s, MB/s, GB/s or TB/s, whichever fits (1 KB = 1,024 bytes, as in Windows).</summary>
    Bytes,

    /// <summary>b/s, kb/s, Mb/s, Gb/s or Tb/s, whichever fits (1 kb = 1,000 bits, as internet speeds are sold).</summary>
    Bits,

    /// <summary>Always MB/s, so that numbers can be compared at a glance.</summary>
    Megabytes,
}

/// <summary>Writes a speed in the unit the user chose.</summary>
public static class DataRate
{
    private static readonly string[] ByteUnits = { "B/s", "KB/s", "MB/s", "GB/s", "TB/s", "PB/s" };
    private static readonly string[] BitUnits = { "b/s", "kb/s", "Mb/s", "Gb/s", "Tb/s", "Pb/s" };

    public static string Format(double? bytesPerSecond, DataRateUnit unit, CultureInfo? culture = null)
    {
        if (bytesPerSecond is not { } value || !double.IsFinite(value) || value < 0)
        {
            return "–";
        }

        culture ??= CultureInfo.CurrentCulture;
        return unit switch
        {
            DataRateUnit.Megabytes => (value / (1024 * 1024)).ToString("0.0", culture) + " MB/s",
            DataRateUnit.Bits => Scale(value * 8, 1000, BitUnits, culture),
            _ => Scale(value, 1024, ByteUnits, culture),
        };
    }

    public static DataRateUnit Next(DataRateUnit unit) => unit switch
    {
        DataRateUnit.Bytes => DataRateUnit.Bits,
        DataRateUnit.Bits => DataRateUnit.Megabytes,
        _ => DataRateUnit.Bytes,
    };

    private static string Scale(double value, double step, string[] units, CultureInfo culture)
    {
        var i = 0;
        // 999.95 would be written as "1000.0": the next unit begins where the text would need four digits.
        while (i < units.Length - 1 && value >= 999.5)
        {
            value /= step;
            i++;
        }

        return value.ToString(i == 0 || value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00", culture) + " " + units[i];
    }
}
