namespace NetPack.Syntax;

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

/// <summary>
/// Splits a list into consecutive ranges that are processed side by side. A bundle can
/// contain nearly all modules of a project, so handling them one after the other leaves
/// all but one core idle.
///
/// The ranges are in the order of the list. Whoever joins the results range by range gets
/// what a single pass would have given, no matter how many ranges there are.
/// </summary>
internal static class WorkRanges
{
    // Characters of source code. Less than that is done before another thread has started.
    private const int MinimumWeight = 32 * 1024;

    /// <summary>
    /// Determines the ranges so that each one has about the same weight (the size of the
    /// source code). There is only one if splitting is not worth it.
    /// </summary>
    public static List<Range> Split<T>(IList<T> items, Func<T, int> getWeight)
    {
        var total = 0L;

        foreach (var item in items)
        {
            total += getWeight(item);
        }

        // More ranges than cores, as the weight is only an estimate.
        var count = Math.Min(total / MinimumWeight, Environment.ProcessorCount * 3L);
        var ranges = new List<Range>();

        if (count > 1)
        {
            var target = total / count;
            var weight = 0L;
            var start = 0;

            for (var i = 0; i < items.Count; i++)
            {
                weight += getWeight(items[i]);

                if (weight >= target)
                {
                    ranges.Add(start..(i + 1));
                    start = i + 1;
                    weight = 0;
                }
            }

            if (start < items.Count)
            {
                ranges.Add(start..items.Count);
            }
        }
        else if (items.Count > 0)
        {
            ranges.Add(0..items.Count);
        }

        return ranges;
    }

    /// <summary>
    /// Processes all ranges and provides their results in the same order. An error is
    /// passed on as it is, i.e. like the one of a loop.
    /// </summary>
    public static TResult[] Run<TResult>(IReadOnlyList<Range> ranges, Func<Range, TResult> process)
    {
        var results = new TResult[ranges.Count];

        if (ranges.Count == 1)
        {
            results[0] = process(ranges[0]);
        }
        else if (ranges.Count > 1)
        {
            try
            {
                Parallel.For(0, ranges.Count, i => results[i] = process(ranges[i]));
            }
            catch (AggregateException error) when (error.InnerExceptions.Count > 0)
            {
                ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
            }
        }

        return results;
    }
}
