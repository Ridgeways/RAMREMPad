using System;
using System.Collections.Generic;

public sealed partial class TrialParagraphChrome
{
    // All bounds and targets use zero-based paragraph indices. End is exclusive.
    private readonly record struct OverviewRow(int Start, int End, int Target, TrialReviewSources Sources, int Marked);
    private TrialParagraphVisual[] overviewDocument;
    private OverviewRow[] overviewRows = Array.Empty<OverviewRow>();

    private OverviewRow[] RightRows
    {
        get
        {
            int count = RightItemCount;
            if (overviewDocument != paragraphs || overviewRows.Length != count)
            {
                overviewRows = BuildOverview(paragraphs, count);
                overviewDocument = paragraphs;
            }
            return overviewRows;
        }
    }

    private static OverviewRow[] BuildOverview(TrialParagraphVisual[] items, int count)
    {
        if (count == 0) return Array.Empty<OverviewRow>();
        int length = items.Length;
        var rows = new OverviewRow[count];
        var pins = new List<int>();
        for (int i = 0; i < length; i++)
            if (i == 0 || i == length - 1 || items[i].ReviewSources != TrialReviewSources.None)
                pins.Add(i);

        // Keep the usual uniform scale unless two targets share a tick. Reserve
        // at least half of the scale for coverage, even in a heavily edited tail.
        int bands = count, minimum = Math.Max(Math.Min(2, count), (count + 1) / 2);
        var splits = new List<int>();
        while (true)
        {
            splits.Clear();
            for (int i = pins.Count - 1; i > 0 && splits.Count < count; i--)
            {
                int left = pins[i - 1], right = pins[i];
                if (Band(left) == Band(right)) splits.Add(left + (right - left + 1) / 2);
            }
            if (bands + splits.Count <= count || bands == minimum) break;
            bands = Math.Max(minimum, count - splits.Count);
        }

        var bounds = new List<int>(count + 1);
        for (int i = 0; i <= bands; i++) bounds.Add((int)((long)i * length / bands));
        // Splits are collected from the end so the latest paragraphs stay distinct.
        for (int i = 0; i < splits.Count && bounds.Count <= count; i++) bounds.Add(splits[i]);
        bounds.Sort();
        // Moving a band boundary can itself separate two targets.
        while (bounds.Count <= count)
        {
            int widest = 0;
            for (int i = 1; i < bounds.Count - 1; i++)
                if (bounds[i + 1] - bounds[i] > bounds[widest + 1] - bounds[widest]) widest = i;
            bounds.Insert(widest + 1, bounds[widest] + (bounds[widest + 1] - bounds[widest]) / 2);
        }

        int pin = 0;
        for (int row = 0; row < count; row++)
        {
            int start = bounds[row], end = bounds[row + 1];
            int target = row == 0 ? 0 : row == count - 1 ? length - 1 : start + (end - start - 1) / 2;
            int marked = 0;
            var sources = TrialReviewSources.None;
            while (pin < pins.Count && pins[pin] < end)
            {
                int index = pins[pin++];
                var source = items[index].ReviewSources;
                if (source == TrialReviewSources.None) continue;
                // In a grouped row prefer the last cloud edit, then the last local edit.
                if ((source & TrialReviewSources.Cloud) != 0 || (sources & TrialReviewSources.Cloud) == 0)
                    target = index;
                marked++;
                sources |= source;
            }
            rows[row] = new OverviewRow(start, end, target, sources, marked);
        }
        return rows;

        int Band(int index) => (int)(((long)(index + 1) * bands - 1) / length);
    }

    private int RightRowForIndex(int index)
    {
        if ((uint)index >= (uint)paragraphs.Length) return -1;
        var rows = RightRows;
        int left = 0, right = rows.Length - 1;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (index < rows[mid].End) right = mid;
            else left = mid + 1;
        }
        return right;
    }
}
