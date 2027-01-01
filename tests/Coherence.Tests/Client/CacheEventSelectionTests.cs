/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Events;
using Check = NUnit.Framework.Assert;
using Change = Oracle.Coherence.Client.Events.CacheEvent<string, int>;

namespace Tangosol.Client;

[TestFixture]
public class CacheEventSelectionTests
{
    private static readonly CacheValue<int> Zero = new(true, 0);
    private static readonly CacheValue<int> One = new(true, 1);

    private static async IAsyncEnumerable<Change> Events(params Change[] changes)
    {
        await Task.Yield();
        foreach (var change in changes)
        {
            yield return change;
        }
    }

    [Test]
    public async Task ClassifiesBothSidesAndKeepsTheOriginalEvent()
    {
        Change[] changes =
        [
            new(CacheEventKind.Inserted, "key", default, One, false, false),
            new(CacheEventKind.Updated, "key", One, One, false, false),
            new(CacheEventKind.Updated, "key", One, Zero, false, false),
            new(CacheEventKind.Updated, "key", Zero, Zero, false, false),
            new(CacheEventKind.Updated, "key", Zero, One, false, false),
            new(CacheEventKind.Deleted, "key", One, default, false, false),
            new(CacheEventKind.Inserted, "key", default, Zero, false, false),
            new(CacheEventKind.Deleted, "key", Zero, default, true, true)
        ];
        var calls = new List<int>();
        var selected = Events(changes).SelectTransitions((_, value) =>
        {
            calls.Add(value);
            return value == 0;
        });
        await using var reader = selected.GetAsyncEnumerator();
        async Task ExpectAsync(int index, CacheEventTransitionKind kind, bool before, bool after)
        {
            Assert.IsTrue(await reader.MoveNextAsync());
            Assert.AreSame(changes[index], reader.Current.Change);
            Assert.AreEqual(kind, reader.Current.Kind);
            Assert.AreEqual(before, reader.Current.OldMatches);
            Assert.AreEqual(after, reader.Current.NewMatches);
        }

        await ExpectAsync(2, CacheEventTransitionKind.Entered, false, true);
        await ExpectAsync(3, CacheEventTransitionKind.Within, true, true);
        await ExpectAsync(4, CacheEventTransitionKind.Left, true, false);
        await ExpectAsync(6, CacheEventTransitionKind.Entered, false, true);
        await ExpectAsync(7, CacheEventTransitionKind.Left, true, false);
        Assert.IsFalse(await reader.MoveNextAsync());
        // Each stored side, including zero, is evaluated once. Missing sides are skipped.
        Assert.AreEqual(new[] { 1, 1, 1, 1, 0, 0, 0, 0, 1, 1, 0, 0 }, calls);
    }

    [Test]
    public async Task UsesTheChosenKeyEqualityBeforeInvokingThePredicate()
    {
        var change = new Change(CacheEventKind.Inserted, "A", default, One, false, false);
        await using var exact = Events(change).ForKey("a").GetAsyncEnumerator();
        Assert.IsFalse(await exact.MoveNextAsync());

        var skipped = change with { Key = "B" };
        var source = Events(skipped, change).ForKey("a", StringComparer.OrdinalIgnoreCase);
        await using var selected = source.SelectTransitions((key, _) =>
        {
            Assert.AreEqual("A", key);
            return true;
        }).GetAsyncEnumerator();
        Assert.IsTrue(await selected.MoveNextAsync());
        Assert.AreSame(change, selected.Current.Change);
        Assert.IsFalse(await selected.MoveNextAsync());
    }

    [Test]
    public async Task PredicateFailureStopsReadingAndDisposesTheSource()
    {
        var failure = new InvalidOperationException("predicate");
        bool disposed = false;
        async IAsyncEnumerable<Change> Source()
        {
            try
            {
                await Task.Yield();
                yield return new(CacheEventKind.Inserted, "key", default, One, false, false);
            }
            finally
            {
                disposed = true;
            }
        }

        await using var reader = Source().ForKey("key").SelectTransitions((_, _) => throw failure)
            .GetAsyncEnumerator();
        var reading = reader.MoveNextAsync().AsTask();
        await Check.ThatAsync(() => reading, Throws.TypeOf<InvalidOperationException>());
        Assert.AreSame(failure, reading.Exception!.InnerException);
        Assert.IsTrue(disposed);
    }

    [Test]
    public async Task CancellationFlowsThroughBothOperatorsToThePendingRead()
    {
        using var caller = new CancellationTokenSource();
        async IAsyncEnumerable<Change> Source([EnumeratorCancellation] CancellationToken token = default)
        {
            Assert.AreEqual(caller.Token, token);
            yield return new(CacheEventKind.Inserted, "other", default, One, false, false);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        await using var reader = Source().ForKey("key").SelectTransitions((_, _) => true)
            .GetAsyncEnumerator(caller.Token);
        var pending = reader.MoveNextAsync().AsTask();
        caller.Cancel();
        await Check.ThatAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(5)),
            Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public void RejectsNullArgumentsBeforeReading()
    {
        var source = Events();
        Assert.Throws<ArgumentNullException>(() => source.ForKey(null!));
        Assert.Throws<ArgumentNullException>(() => source.SelectTransitions(null!));
        Assert.Throws<ArgumentNullException>(() => CacheEventSelection.ForKey<string, int>(null!, "key"));
        Assert.Throws<ArgumentNullException>(() => CacheEventSelection.SelectTransitions<string, int>(
            null!, (_, _) => true));
    }
}
