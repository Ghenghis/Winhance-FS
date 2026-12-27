using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace Winhance.WPF.Features.FileManager.Controls;

/// <summary>Divides an area among sizes, each getting its exact share, as close to squares as possible (squarified treemap).</summary>
internal static class TreeMapLayout
{
    /// <param name="sizes">Largest first; none below zero.</param>
    /// <returns>One rectangle for each size, in the same order.</returns>
    public static Rect[] Divide(IReadOnlyList<double> sizes, Rect area)
    {
        var result = new Rect[sizes.Count];
        var left = sizes.Sum();
        if (left <= 0 || area.Width <= 0 || area.Height <= 0)
        {
            return result;
        }

        var scale = area.Width * area.Height / left;
        for (var start = 0; start < sizes.Count;)
        {
            // A row lies along the shorter side; it takes one more as long as its boxes get squarer.
            var side = Math.Min(area.Width, area.Height);
            var end = start + 1;
            var sum = sizes[start] * scale;
            while (end < sizes.Count && Worst(sizes[start], sizes[end], sum + (sizes[end] * scale), scale, side) <= Worst(sizes[start], sizes[end - 1], sum, scale, side))
            {
                sum += sizes[end++] * scale;
            }

            var tall = area.Width >= area.Height;
            var thick = side > 0 ? Math.Min(sum / side, tall ? area.Width : area.Height) : 0;
            var at = tall ? area.Y : area.X;
            for (var i = start; i < end; i++)
            {
                var length = sum > 0 ? side * sizes[i] * scale / sum : 0;
                result[i] = tall ? new Rect(area.X, at, thick, length) : new Rect(at, area.Y, length, thick);
                at += length;
            }

            area = tall
                ? new Rect(area.X + thick, area.Y, Math.Max(0, area.Width - thick), area.Height)
                : new Rect(area.X, area.Y + thick, area.Width, Math.Max(0, area.Height - thick));
            start = end;
        }

        return result;
    }

    private static double Worst(double largest, double smallest, double sum, double scale, double side) =>
        smallest <= 0 || sum <= 0 ? double.MaxValue : Math.Max(side * side * largest * scale / (sum * sum), sum * sum / (side * side * smallest * scale));
}
