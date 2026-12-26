// SPDX-License-Identifier: MIT
using System.Runtime.ExceptionServices;

namespace Kiln.Host;

/// <summary>The start's file checks (a package's entries, its unpacked files, a boot mod's inputs) on several cores. What
/// is checked and what is refused stay as in a loop over them in order.</summary>
internal static class OnCores
{
    /// <summary>Runs <paramref name="job"/> for 0 to <paramref name="count"/> - 1, the calling thread among the workers,
    /// the biggest (<paramref name="size"/>) first so none of them is left alone at the end. When jobs throw, what comes
    /// out is what the lowest of them threw: every job below it has run, as before a loop's first error.</summary>
    public static void For(int count, Func<int, long> size, Action<int> job)
    {
        var workers = Math.Min(count, Environment.ProcessorCount);
        if (workers <= 1)
        {
            for (var i = 0; i < count; i++) job(i);
            return;
        }
        var order = Enumerable.Range(0, count).OrderByDescending(size).ToArray();
        var errors = new ExceptionDispatchInfo?[count];
        var failed = int.MaxValue;  // the lowest job that threw
        var next = -1;
        Parallel.For(0, workers, _ =>
        {
            for (int at; (at = Interlocked.Increment(ref next)) < order.Length;)
            {
                var i = order[at];
                if (i > Volatile.Read(ref failed)) continue;
                try { job(i); }
                catch (Exception e)
                {
                    errors[i] = ExceptionDispatchInfo.Capture(e);
                    for (var seen = Volatile.Read(ref failed); i < seen;)
                    {
                        var was = Interlocked.CompareExchange(ref failed, i, seen);
                        if (was == seen) break;
                        seen = was;
                    }
                }
            }
        });
        if (failed != int.MaxValue) errors[failed]!.Throw();
    }
}
