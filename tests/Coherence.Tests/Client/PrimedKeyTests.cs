/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using NUnit.Framework;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Events;
using Oracle.Coherence.Client.Extend;
using Tangosol.IO;
using Tangosol.IO.Pof;
using Tangosol.Net.Messaging.Impl.NamedCache;
using Check = NUnit.Framework.Assert;
using TestLink = Tangosol.Client.ConnectionFaultTests.TestLink;

namespace Tangosol.Client;

[TestFixture]
public class PrimedKeyTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static string Name => $"dist-priming-{Guid.NewGuid():N}";

    [TestCase("full")]
    [TestCase("channel")]
    [TestCase("key")]
    public async Task LateRegistrationAfterCancellationCannotPrimeAnotherSubscriber(string hold)
    {
        using var requests = new KeyAddCapture();
        await using var link = new TestLink("60s", requests);
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        await cache.PutAsync("key", 0);
        await using var sibling = hold == "full" ? null : await cache.SubscribeAsync();
        using var caller = new CancellationTokenSource();

        // Pause a shared add, the private channel opening, or the real key add
        // before any priming event or ACK can reach the client.
        var held = hold == "key" ? requests.HoldKeyReply(link) : link.HoldReply();
        var opening = cache.SubscribePrimedKeyAsync("key", cancellationToken: caller.Token);
        try
        {
            await held.WaitAsync(Limit);
            Assert.IsFalse(opening.IsCompleted);
            caller.Cancel();
            await Check.ThatAsync(() => opening.WaitAsync(Limit), Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            link.Resume();
        }

        await using var active = await cache.SubscribePrimedKeyAsync("key").WaitAsync(Limit);
        Assert.AreEqual(new CacheValue<int>(true, 0), active.Initial);
        await cache.PutAsync("key", 1);
        using var limit = new CancellationTokenSource(Limit);
        var expected = new CacheEvent<string, int>(CacheEventKind.Updated, "key", new(true, 0), new(true, 1), false, false);
        await using var changes = active.ReadAllAsync(limit.Token).GetAsyncEnumerator();
        Assert.IsTrue(await changes.MoveNextAsync());
        Assert.AreEqual(expected, changes.Current);
        if (sibling != null)
        {
            await using var all = sibling.ReadAllAsync(limit.Token).GetAsyncEnumerator();
            Assert.IsTrue(await all.MoveNextAsync());
            Assert.AreEqual(expected, all.Current);
        }
        Assert.AreEqual(1, link.Connections);
        await cache.RemoveAsync("key");
    }

    private sealed class KeyAddCapture : MemoryStream
    {
        private readonly TaskCompletionSource<Task> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile TestLink _link;

        public Task HoldKeyReply(TestLink link)
        {
            _link = link;
            return _held.Task.Unwrap();
        }

        public override void Write(byte[] bytes, int offset, int count)
        {
            if (_link == null || _held.Task.IsCompleted)
            {
                return;
            }
            base.Write(bytes, offset, count);
            // Inspect complete outbound frames before the relay forwards this chunk.
            using var copy = new MemoryStream(GetBuffer(), 0, (int)Length);
            using var input = new DataReader(copy);
            try
            {
                while (copy.Position < copy.Length)
                {
                    int size = input.ReadPackedInt32();
                    long end = copy.Position + size;
                    if (end > copy.Length)
                    {
                        return;
                    }
                    int channel = input.ReadPackedInt32();
                    int type = input.ReadPackedInt32();
                    if (channel != 0 && type == ListenerKeyRequest.TYPE_ID)
                    {
                        var fields = new PofStreamReader.UserTypeReader(input, new SimplePofContext(), type,
                            input.ReadPackedInt32());
                        if (!fields.ReadBoolean(2) || !fields.ReadBoolean(5))
                        {
                            throw new InvalidDataException("Expected a priming key add.");
                        }
                        _held.TrySetResult(_link.HoldReply());
                        return;
                    }
                    copy.Position = end;
                }
            }
            catch (EndOfStreamException)
            {
                // The frame length itself straddled two TCP reads.
            }
            catch (Exception error)
            {
                _held.TrySetException(error);
            }
        }
    }

    [Test]
    public async Task ADisconnectedPrimeCannotMigrateToTheReplacementGeneration()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        await cache.PutAsync("key", 1);
        await using var stale = await cache.SubscribePrimedKeyAsync("key");
        var held = link.HoldReply();
        var opening = cache.SubscribePrimedKeyAsync("key");
        await held.WaitAsync(Limit);
        link.Disconnect();
        await Check.ThatAsync(() => stale.Completion.WaitAsync(Limit), Throws.TypeOf<IOException>());
        await ((Task)opening).WaitAsync(Limit).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Assert.IsTrue(opening.IsFaulted || opening.IsCanceled);
        Assert.AreEqual(1, link.Connections);

        await using var replacement = await cache.SubscribePrimedKeyAsync("key").WaitAsync(Limit);
        await stale.DisposeAsync();
        Assert.AreEqual(new CacheValue<int>(true, 1), replacement.Initial);
        await cache.RemoveAsync("key");
        await using var reader = replacement.ReadAllAsync().GetAsyncEnumerator();
        Assert.IsTrue(await reader.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.AreEqual(CacheEventKind.Deleted, reader.Current.Kind);
        Assert.AreEqual(new CacheValue<int>(true, 1), reader.Current.OldValue);
        Assert.AreEqual(2, link.Connections);
    }

    [Test]
    public async Task OverflowOfExcludedKeysAndFailedInitialDecodeLeaveSiblingsUsable()
    {
        await using var link = new TestLink("10s");
        await using var session = await Coherence.CreateBuilder().UseExtend(link.Config).ConnectAsync();
        var cache = await session.GetCacheAsync<string, int>(Name);
        Assert.Throws<ArgumentNullException>(() => cache.SubscribePrimedKeyAsync(null));
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.SubscribePrimedKeyAsync("key", 0));
        using var classic = Tangosol.Net.CacheFactory.GetCache(cache.Name);
        classic["wrong"] = "not an integer";
        await using var sibling = await cache.SubscribeAsync();
        await Check.ThatAsync(() => cache.SubscribePrimedKeyAsync("wrong"), Throws.TypeOf<InvalidCastException>());
        await using var slow = await cache.SubscribePrimedKeyAsync("key", 1);
        Assert.IsNull(slow.Initial);
        await cache.PutAsync("other", 1);
        await cache.PutAsync("other", 2);
        await Check.ThatAsync(() => slow.Completion.WaitAsync(Limit), Throws.TypeOf<IOException>());
        await using var events = sibling.ReadAllAsync().GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.AreEqual("other", events.Current.Key);
        Assert.AreEqual(1, link.Connections);
        await cache.TruncateAsync();
        await Check.ThatAsync(() => sibling.Completion.WaitAsync(Limit), Throws.TypeOf<IOException>());
    }
}
