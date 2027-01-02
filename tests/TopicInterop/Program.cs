/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using TopicInterop;
using Oracle.Coherence.Client;
using Oracle.Coherence.Client.Extend;
using Oracle.Coherence.Client.Grpc;
using Oracle.Coherence.Client.Topics;

if (args is ["contracts"])
{
    ExtendTopicChecks.Run();
    await TopicLifetimeChecks.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));
    return;
}

if (args is not [("extend" or "grpc"), ("supported" or "unsupported"), _])
{
    throw new ArgumentException("Expected provider, topic support and working directory.");
}
var builder = Coherence.CreateBuilder();
if (args[0] == "extend")
{
    builder.UseExtend("tests/TopicInterop/extend.xml");
}
else
{
    builder.UseGrpc(new Uri("http://127.0.0.1:18946"));
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var token = deadline.Token;
await using (var session = await builder.ConnectAsync(token))
{
    // Exercise independent service and handle lifetimes, even with identical names.
    var cache = await session.GetCacheAsync<string, string>("from-java", token);
    await cache.PutAsync("control", "before", token);
    if (args[1] == "unsupported")
    {
        await Reject<NotSupportedException>(() => session.GetTopicAsync<long>("from-java", token));
        Console.WriteLine("Topic service explicitly unsupported.");
    }
    else
    {
        await ExerciseAsync(session, args[2], token);
        await CheckReassignmentAsync(session, token);
        await CheckModesAsync(session, token);
        await CheckCapacityAsync(session, token);
        await CheckLifecycleAsync(session, token);
        await CheckRecoveryAsync(session, args[0] == "grpc", args[2], token);
    }
    Check((await cache.GetAsync("control", token)).Value == "before", "Lost the cache control");
    await cache.PutAsync("control", "after", token);
    Check((await cache.GetAsync("control", token)).Value == "after", "Cache writes failed");
    Console.WriteLine("Independent cache remained usable.");
}
await File.WriteAllTextAsync(Path.Combine(args[2], "closed"), "", token);

static async Task ExerciseAsync(ICoherenceSession session, string work, CancellationToken token)
{
    await using var input = await session.GetTopicAsync<long>("from-java", token);
    Check(ReferenceEquals(input, await session.GetTopicAsync<long>("from-java", token)), "Lost shared handle");
    await Reject<InvalidOperationException>(() => session.GetTopicAsync<string>(input.Name, token));
    await using var output = await session.GetTopicAsync<long>("from-dotnet", token);
    await using var publisher = await output.CreatePublisherAsync(token);
    await Reject<ArgumentOutOfRangeException>(() => publisher.PublishAsync(1L, -1, token));
    await Reject<OperationCanceledException>(() => publisher.PublishAsync(1L, 1, new CancellationToken(true)));

    // Closing before commit must leave the same position available to a new owner.
    var original = await input.CreateSubscriberAsync("dotnet", token);
    await Reject<ArgumentOutOfRangeException>(() => original.ReceiveAsync(0, token));
    var first = await NextAsync(original, token);
    Check(first.Channel == 1 && first.Value == 9007199254740993L, "Unexpected first Java element");
    await original.DisposeAsync();
    await Reject<ObjectDisposedException>(() => first.CommitAsync(token));
    await using var subscriber = await input.CreateSubscriberAsync("dotnet", token);
    var replay = await NextAsync(subscriber, token);
    Check(replay.Channel == first.Channel && replay.Position == first.Position && replay.Value == first.Value,
        "Uncommitted delivery was not redelivered");
    await CommitAsync(replay, token);
    var second = await NextAsync(subscriber, token);
    Check(second.Channel == 1 && second.Value == 9007199254740994L && second.Position != replay.Position,
        "Unexpected second Java element");
    await CommitAsync(second, token);
    var empty = await subscriber.ReceiveAsync(1, token);
    Check(empty.Count == 0, "Expected an empty receive after the two publications");
    Console.WriteLine("Verified ordered Java deliveries, redelivery, stale receipt rejection and commits.");

    for (int n = 0; n < 2; ++n)
    {
        var result = await publisher.PublishAsync(9007199254740995L + n, 1, token);
        Check(result.Status == TopicPublishStatus.Published && result.Channel == 1, "Publication failed");
    }
    await File.WriteAllTextAsync(Path.Combine(work, "published"), "", token);
    while (!File.Exists(Path.Combine(work, "verified")))
    {
        await Task.Delay(50, token);
    }
    Console.WriteLine("Java acknowledged both .NET publications.");
    await input.DisposeAsync();
    await Reject<ObjectDisposedException>(() => subscriber.ReceiveAsync(1, token));
}

static async Task CheckModesAsync(ICoherenceSession session, CancellationToken token)
{
    await using var topic = await session.GetTopicAsync<long>("modes", token);
    var count = await topic.GetChannelCountAsync(token);
    Check(count == 2, "Unexpected number of channels");
    await Reject<ArgumentException>(() => topic.CreateSubscriberAsync(new TopicSubscriberOptions { Group = " " }, token));
    foreach (int[] invalid in new int[][] { [], [-1], [count], [0, 0] })
    {
        await Reject<ArgumentException>(() => topic.CreateSubscriberAsync(
            new TopicSubscriberOptions { Group = "invalid", Channels = invalid }, token));
    }

    int[] requested = [1];
    var opening = topic.CreateSubscriberAsync(new TopicSubscriberOptions { Group = "selected", Channels = requested }, token);
    requested[0] = 0;
    await using var selected = await opening;
    await using var all = await topic.CreateSubscriberAsync(new TopicSubscriberOptions(), token);
    await using var subset = await topic.CreateSubscriberAsync(new TopicSubscriberOptions { Channels = [1] }, token);
    Check(selected.Group == "selected" && all.Group == null && subset.Group == null, "Incorrect subscriber identity");
    Check((await topic.GetSubscriberGroupsAsync(token)).SequenceEqual(["selected"]), "Unexpected durable group");
    Check((await all.GetOwnedChannelsAsync(token)).Order().SequenceEqual([0, 1]), "Missing anonymous channels");
    foreach (var reader in new[] { selected, subset })
    {
        Check((await reader.GetOwnedChannelsAsync(token)).SequenceEqual([1]), "Incorrect selected channel");
    }

    await using var writer = await topic.CreatePublisherAsync(token);
    var zero = await writer.PublishAsync(301L, 0, token);
    var one = await writer.PublishAsync(302L, 1, token);
    var first = await NextAsync(all, token);
    var second = await NextAsync(all, token);
    var ordered = new[] { first, second }.OrderBy(row => row.Channel).ToArray();
    Check(ordered[0].Channel == 0 && ordered[0].Value == 301 && ordered[0].Position == zero.Position &&
          ordered[1].Channel == 1 && ordered[1].Value == 302 && ordered[1].Position == one.Position,
          "Default anonymous subscription missed a publication");
    foreach (var reader in new[] { selected, subset })
    {
        var row = await NextAsync(reader, token);
        Check(row.Channel == 1 && row.Value == 302 && row.Position == one.Position, "Incorrect channel delivery");
        Check(!await row.IsCommittedAsync(token), "Unexpected initial commit");
        await CommitAsync(row, token);
        Check(await row.IsCommittedAsync(token), "Missed committed position");
        Check((await reader.ReceiveAsync(2, token)).Count == 0, "Delivery on unselected channel");
    }
    Check(!await first.IsCommittedAsync(token), "Commit changed another subscriber's progress");
    await all.DisposeAsync();
    await Reject<ObjectDisposedException>(() => first.IsCommittedAsync(token));
    await using var fresh = await topic.CreateSubscriberAsync(new TopicSubscriberOptions(), token);
    await writer.PublishAsync(303L, 1, token);
    Check((await NextAsync(fresh, token)).Value == 303, "New anonymous reader inherited old deliveries");
    Console.WriteLine("Verified anonymous subscriptions, channel selection, independent progress and committed positions.");
}

static async Task CheckRecoveryAsync(ICoherenceSession witness, bool grpc, string work, CancellationToken token)
{
    await using var link = new TopicFaultLink(grpc);
    var builder = Coherence.CreateBuilder();
    if (grpc)
    {
        builder.UseGrpc(new Uri($"http://127.0.0.1:{link.Port}"));
    }
    else
    {
        string path = Path.Combine(work, "fault-link.xml");
        var config = System.Xml.Linq.XDocument.Load("tests/TopicInterop/extend.xml");
        config.Descendants(config.Root!.Name.Namespace + "port").Single().Value = link.Port.ToString();
        config.Save(path);
        builder.UseExtend(path);
    }
    await using var client = await builder.ConnectAsync(token);
    await using var independent = await witness.GetTopicAsync<long>("recover", token);
    await using var original = await client.GetTopicAsync<long>("recover", token);
    await using var writer = await original.CreatePublisherAsync(token);
    await using var reader = await original.CreateSubscriberAsync("resume", token);
    await using var auto = await client.OpenRecoveringSubscriberAsync<long>("recover",
        new TopicSubscriberOptions { Group = "auto", Channels = [1] }, maxRecoveries: 1, cancellationToken: token);
    var accepted = await writer.PublishAsync(101L, 1, token);
    var previous = await NextAsync(reader, token);
    Check(previous.Value == 101 && previous.Position == accepted.Position, "Missing initial delivery");
    await CommitAsync(previous, token);
    var initial = await NextAsync(auto, token);
    Check(initial.Position == previous.Position && initial.Value == 101, "Missing automatic reader delivery");
    await CommitAsync(initial, token);
    Check(await independent.GetRemainingMessagesAsync("resume", token) == 0, "Initial commit was not visible");

    // The server must apply the next offer before we cut the connection.
    // Only the independent session can observe that while replies are held.
    link.HoldReplies();
    var pending = writer.PublishAsync(102L, 1, token);
    while (await independent.GetRemainingMessagesAsync("resume", token) == 0)
    {
        if (pending.IsCompleted)
        {
            await pending;
            throw new InvalidDataException("Unexpected publication reply before independent readback");
        }
        await Task.Delay(25, token);
    }
    Check(!pending.IsCompleted, "Offer completed despite withheld confirmation");
    await link.DropConnectionsAsync();
    await Reject<UncertainTopicOperationException>(() => pending);
    while (original.IsActive) await Task.Delay(20, token);
    await Reject<ObjectDisposedException>(() => previous.CommitAsync(token));

    var automatic = await NextAsync(auto, token);
    Check(auto.RecoveryCount == 1 && automatic.Value == 102 && automatic.Channel == 1 &&
        (await auto.GetOwnedChannelsAsync(token)).SequenceEqual([1]), "Automatic reader lost its position or selection");
    await Reject<ObjectDisposedException>(() => initial.CommitAsync(token));
    await CommitAsync(automatic, token);
    Check(await independent.GetRemainingMessagesAsync("auto", token) == 0, "Automatic resume left a backlog");
    Console.WriteLine("Verified bounded reader recovery with a selected channel and a stale receipt.");

    // Reopen on the same session and resume the group from its last commit.
    await using var recovered = await client.GetTopicAsync<long>("recover", token);
    Check(!ReferenceEquals(original, recovered) && recovered.IsActive, "Retained failed topic binding");
    await original.DisposeAsync();
    await using var resumed = await recovered.CreateSubscriberAsync("resume", token);
    var row = await NextAsync(resumed, token);
    Check(row.Value == 102 && row.Channel == 1 && row.Position != previous.Position, "Incorrect recovery point");
    await CommitAsync(row, token);
    Check(await independent.GetRemainingMessagesAsync("resume", token) == 0 &&
        (await resumed.ReceiveAsync(1, token)).Count == 0, "Unexpected publication replay");
    Console.WriteLine("Verified lost publish confirmation, explicit reconnect, committed resume and no replay.");

    await independent.DestroyAsync(token);
    while (recovered.IsActive) await Task.Delay(20, token);
    await Reject<ObjectDisposedException>(() => row.CommitAsync(token));
    await Reject<ObjectDisposedException>(() => auto.ReceiveAsync(1, token));
    Check(auto.RecoveryCount == 1, "Reopened a destroyed topic");
    await using var replacement = await client.GetTopicAsync<long>("recover", token);
    await Reject<ObjectDisposedException>(() => recovered.DestroyAsync(token));
    Check(replacement.IsActive && (await replacement.GetSubscriberGroupsAsync(token)).Count == 0,
        "Peer destruction did not retire the group");
    Console.WriteLine("Verified peer destruction, stale delivery rejection and replacement isolation.");
}

static async Task CheckCapacityAsync(ICoherenceSession session, CancellationToken token)
{
    await using var topic = await session.GetTopicAsync<long>("capacity", token);
    await using var reader = await topic.CreateSubscriberAsync("retain", token);
    await using var writer = await topic.CreatePublisherAsync(token);
    // Java checks the service capacity at the start of a page. Keep the first
    // value uncommitted and use the other channel to require a fresh page.
    var first = await writer.PublishAsync(1234L, 0, token);
    Check(first is { Status: TopicPublishStatus.Published, Position: not null, Channel: 0 }, "Initial offer failed");
    var second = await writer.PublishAsync(1235L, 1, token);
    Check(second is { Status: TopicPublishStatus.Full, Position: null, Channel: 1 }, "Expected a full topic");
    var delivery = await NextAsync(reader, token);
    Check(delivery is { Channel: 0, Value: 1234L } && delivery.Position == first.Position, "Missing accepted value");
    await CommitAsync(delivery, token);
    Check((await reader.ReceiveAsync(2, token)).Count == 0, "Rejected publication was delivered");
    Console.WriteLine("Verified full topic, accepted position and absence of rejected publication.");
}

static async Task CheckLifecycleAsync(ICoherenceSession session, CancellationToken token)
{
    await using var topic = await session.GetTopicAsync<long>("recreate", token);
    await Reject<ArgumentException>(() => topic.EnsureSubscriberGroupAsync(" ", token));
    await Reject<OperationCanceledException>(() => topic.DestroyAsync(new CancellationToken(true)));
    Check(await topic.GetChannelCountAsync(token) == 2, "Unexpected channel count");
    await topic.EnsureSubscriberGroupAsync("erase", token);
    await topic.EnsureSubscriberGroupAsync("keep", token);
    Check((await topic.GetSubscriberGroupsAsync(token)).Order(StringComparer.Ordinal).SequenceEqual(["erase", "keep"]),
        "Missing groups before publication");
    await using var writer = await topic.CreatePublisherAsync(token);
    var offer = await writer.PublishAsync(41L, 1, token);
    Check(offer.Status == TopicPublishStatus.Published, "Missing initial offer");
    await topic.EnsureSubscriberGroupAsync("keep", token);
    Check(await topic.GetRemainingMessagesAsync("keep", token) == 1, "Ensure reset a durable group");
    await using var erased = await topic.CreateSubscriberAsync("erase", token);
    var old = await NextAsync(erased, token);
    await topic.DestroySubscriberGroupAsync("erase", token);
    await Reject<ObjectDisposedException>(() => old.CommitAsync(token));
    Check((await topic.GetSubscriberGroupsAsync(token)).SequenceEqual(["keep"]), "Unexpected groups after deletion");
    await using var kept = await topic.CreateSubscriberAsync("keep", token);
    var current = await NextAsync(kept, token);
    Check(current.Value == 41 && old.Position == current.Position, "Deleting one group affected another");
    await CommitAsync(current, token);
    Check(await topic.GetRemainingMessagesAsync("keep", token) == 0, "Unexpected remaining messages");
    await topic.DestroyAsync(token);
    await Reject<ObjectDisposedException>(() => writer.PublishAsync(42L, 1, token));
    await Reject<ObjectDisposedException>(() => kept.ReceiveAsync(1, token));
    await using var replacement = await session.GetTopicAsync<long>(topic.Name, token);
    Check(!ReferenceEquals(topic, replacement), "Reacquired destroyed handle");
    await Reject<ObjectDisposedException>(() => topic.DestroyAsync(token));
    Check((await replacement.GetSubscriberGroupsAsync(token)).Count == 0, "Old groups survived topic deletion");
    await using var next = await replacement.CreateSubscriberAsync("replacement", token);
    await using var freshWriter = await replacement.CreatePublisherAsync(token);
    var fresh = await freshWriter.PublishAsync(43L, 1, token);
    var row = await NextAsync(next, token);
    Check(row.Value == 43L && row.Position == fresh.Position, "Stale operation affected replacement");
    await CommitAsync(row, token);
    Console.WriteLine("Verified group isolation, remaining messages, destruction and fresh same-name topic.");
}

static async Task CheckReassignmentAsync(ICoherenceSession session, CancellationToken token)
{
    await using var topic = await session.GetTopicAsync<long>("handoff", token);
    await using var first = await topic.CreateSubscriberAsync("owners", token);
    await using var publisher = await topic.CreatePublisherAsync(token);
    for (int channel = 0; channel < 2; ++channel)
    {
        var offer = await publisher.PublishAsync(9007199254740997L + channel, channel, token);
        Check(offer.Status == TopicPublishStatus.Published && offer.Channel == channel, "Handoff offer failed");
    }

    var initial = new Dictionary<int, TopicElement<long>>();
    for (int i = 0; i < 2; ++i)
    {
        var row = await NextAsync(first, token);
        Check(row.Channel is 0 or 1 && row.Value == 9007199254740997L + row.Channel, "Wrong handoff value");
        initial.Add(row.Channel, row);
    }

    // Wait for actual deliveries to prove the transfer and return of the channel.
    // A timed wait or checking the final channel set alone would miss this loss.
    TopicElement<long> moved;
    await using (var second = await topic.CreateSubscriberAsync("owners", token))
    {
        moved = await NextAsync(second, token);
        var before = initial[moved.Channel];
        Check(before.Position == moved.Position && before.Value == moved.Value, "Handoff lost the original value");
    }
    var returned = await NextAsync(first, token);
    Check(returned.Channel == moved.Channel && returned.Position == moved.Position && returned.Value == moved.Value,
        "Expected the same uncommitted delivery after ownership returned");
    var stale = await initial[moved.Channel].CommitAsync(token);
    Check(stale.Status == TopicCommitStatus.Rejected, "The previous channel assignment was revived");
    await CommitAsync(initial[1 - moved.Channel], token);
    await CommitAsync(returned, token);
    Console.WriteLine("Verified reassignment, retained channel, stale rejection and same-channel return.");
}

static async Task<TopicElement<long>> NextAsync(ITopicSubscriber<long> source, CancellationToken token)
{
    while (true)
    {
        var rows = await source.ReceiveAsync(1, token);
        if (rows.Count != 0)
        {
            return rows.Single();
        }
        await Task.Delay(50, token);
    }
}

static async Task CommitAsync(TopicElement<long> delivery, CancellationToken token)
{
    var reply = await delivery.CommitAsync(token);
    Check(reply.Status == TopicCommitStatus.Committed, $"Expected a new commit, received {reply.Status}");
}

static async Task Reject<TException>(Func<Task> operation) where TException : Exception
{
    try
    {
        await operation();
    }
    catch (TException)
    {
        return;
    }
    throw new InvalidDataException($"Expected {typeof(TException).Name}");
}

static void Check(bool ok, string reason)
{
    if (!ok) throw new InvalidDataException(reason);
}
