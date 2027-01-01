/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Tangosol.Util;

[TestFixture]
public class SafeClockTests
{
    [Test]
    public async Task ConcurrentReadersSeeTheCorrectedValueForEachTick()
    {
        const int workers = 4;
        var clock = new SafeClock(0);
        using var start = new Barrier(workers);
        var readers = new Task<int>[workers];
        for (int i = 0; i < workers; ++i)
        {
            readers[i] = Task.Factory.StartNew(() =>
            {
                int stale = 0;
                for (int tick = 1; tick <= 4096; ++tick)
                {
                    // All readers present the same input. None can advance to
                    // the next tick until every read of this tick has finished.
                    start.SignalAndWait();
                    if (clock.GetSafeTimeMillis(tick) != tick)
                    {
                        ++stale;
                    }
                }
                return stale;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        Assert.That(await Task.WhenAll(readers), Is.All.Zero);
    }

    [Test]
    public void SmallBackwardJitterDoesNotAdvanceTheClock()
    {
        var clock = new SafeClock(100, 5);
        Assert.AreEqual(100, clock.GetSafeTimeMillis(97));
        Assert.AreEqual(100, clock.GetSafeTimeMillis(100));
        Assert.AreEqual(101, clock.GetSafeTimeMillis(101));
        Assert.AreEqual(101, clock.GetLastSafeTimeMillis());
    }
}
