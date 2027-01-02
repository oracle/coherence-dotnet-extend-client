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
        await CheckFullAsync(session, token);
        await CheckAnonymousFullAsync(session, token);
        await CheckTimestampSeekAsync(session, args[2], token);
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

static async Task CheckFullAsync(ICoherenceSession session, CancellationToken token)
{
    await using var topic = await session.GetTopicAsync<long>("full", token);
    await using var reader = await topic.CreateSubscriberAsync(
        new TopicSubscriberOptions { Group = "control", Mode = TopicSubscriberMode.Full }, token);
    await using var writer = await topic.CreatePublisherAsync(token);
    Check(reader.Mode == TopicSubscriberMode.Full, "Fell back to simple delivery");
    await reader.HeartbeatAsync(token);
    Check((await reader.GetOwnedChannelsAsync(token)).Order().SequenceEqual([0, 1]), "Missing full reader channels");
    Check((await reader.GetLastCommittedAsync(token)).Count == 0, "New group had committed positions");
    Check((await reader.GetHeadsAsync(token)).Count == 0 && (await reader.GetTailsAsync(token)).Count == 0,
        "An empty channel had stored elements");

    async Task<TopicElement<long>> Read(int channel)
    {
        while (true)
        {
            var rows = await reader.ReceiveFromChannelAsync(channel, 1, token);
            if (rows.Count != 0) return rows.Single();
            await Task.Delay(25, token);
        }
    }

    var independent = await writer.PublishAsync(77L, 0, token);
    const long start = 9_007_199_254_740_993L;
    var positions = new List<TopicPosition>();
    for (int i = 0; i < 4; i++)
    {
        var result = await writer.PublishAsync(start + i, 1, token);
        positions.Add(result.Position ?? throw new InvalidDataException("Publication has no position"));
    }
    var heads = await reader.GetHeadsAsync(token);
    var tails = await reader.GetTailsAsync(token);
    Check(heads.Count == 2 && tails[0] == independent.Position && tails[1] == positions[3], "Wrong topic boundaries");
    var peek = await reader.PeekAsync(1, positions[1], token);
    Check(peek?.Value == start + 1 && peek.Position == positions[1], "Peek missed the second value");
    var other = await Read(0);
    var first = await Read(1);
    Check(first.Position == positions[0] && first.Value == start && other.Value == 77, "Peek moved the cursor");
    await CommitAsync(first, token);
    Check((await reader.GetLastCommittedAsync(token))[1] == first.Position, "Missing committed position");
    var stale = await Read(1);
    Check(stale.Value == start + 1, "Wrong second value");
    Check(await reader.CanSeekAsync(1, token), "Initialized full reader cannot seek");

    // Check both a partially consumed channel and a fully drained one. No
    // intervening publication may wake a stalled subscriber in either case.
    for (int pass = 0; pass < 2; pass++)
    {
        Check(await reader.SeekAsync(1, first.Position, token) == first.Position, "Wrong seek result");
        Check((await stale.CommitAsync(token)).Status == TopicCommitStatus.Rejected, "Committed a pre-seek receipt");
        if (pass == 0) await CommitAsync(other, token);
        for (int i = 1; i < 4; i++)
        {
            stale = await Read(1);
            Check(stale.Value == start + i && stale.Position == positions[i], "Missing or reordered replay");
        }
        Check((await reader.ReceiveFromChannelAsync(1, 1, token)).Count == 0, "Channel failed to drain");
    }
    await CommitAsync(stale, token);
    Check(await reader.SeekAsync(1, tails[1], token) == tails[1], "Failed to seek to the tail");
    Check((await reader.ReceiveAsync(2, token)).Count == 0, "Tail seek redelivered an old value");
    await writer.PublishAsync(99L, 1, token);
    var after = await NextAsync(reader, token);
    Check(after.Value == 99 && after.Channel == 1, "Full reader failed to advance from the tail");
    await CommitAsync(after, token);
    Check(await topic.GetRemainingMessagesAsync("control", token) == 0, "Full reader left a backlog");
    Console.WriteLine("Verified full channel reads, heartbeat, positions, peek, scoped seek and ordered replay.");
}

static async Task CheckAnonymousFullAsync(ICoherenceSession session, CancellationToken token)
{
    await using var topic = await session.GetTopicAsync<long>("full-private", token);
    await using var reader = await topic.CreateSubscriberAsync(
        new TopicSubscriberOptions { Mode = TopicSubscriberMode.Full, Channels = [1] }, token);
    Check(reader.Group == null && (await topic.GetSubscriberGroupsAsync(token)).Count == 0, "Leaked an anonymous group");
    Check(!await reader.CanSeekAsync(0, token) && await reader.CanSeekAsync(1, token), "Ignored channel selection");
    await Reject<InvalidOperationException>(() => reader.ReceiveFromChannelAsync(0, 1, token));
    await using var writer = await topic.CreatePublisherAsync(token);
    await writer.PublishAsync(50L, 0, token);
    var first = await writer.PublishAsync(51L, 1, token);
    await writer.PublishAsync(52L, 1, token);
    var heads = await reader.GetHeadsAsync(token);
    Check(heads.Count == 1 && heads.ContainsKey(1), "Head snapshot leaked an unselected channel");
    await Reject<InvalidOperationException>(() => reader.SeekAsync(0, heads[1], token));
    Check((await NextAsync(reader, token)).Position == first.Position, "Anonymous reader missed its first value");
    var last = await NextAsync(reader, token);
    Check(last.Value == 52 && (await reader.ReceiveAsync(1, token)).Count == 0, "Anonymous reader failed to drain");
    await reader.SeekAsync(1, heads[1], token);
    Check((await last.CommitAsync(token)).Status == TopicCommitStatus.Rejected, "Anonymous receipt survived a seek");
    Check((await NextAsync(reader, token)).Value == 51, "Head seek skipped the first retained value");
    var replay = await NextAsync(reader, token);
    Check(replay.Value == 52 && replay.Position == last.Position, "Anonymous replay changed position");
    Check(!await reader.CanSeekByTimestampAsync(0, token) && await reader.CanSeekByTimestampAsync(1, token),
        "Timestamp seek ignored selected channels");
    var timestamp = replay.Timestamp ?? throw new InvalidDataException("Missing anonymous publication time");
    await Reject<InvalidOperationException>(() => reader.SeekAsync(0, timestamp, token));
    Check(await reader.SeekAsync(1, timestamp, token) == replay.Position, "Anonymous tail mismatch");
    Check((await replay.CommitAsync(token)).Status == TopicCommitStatus.Rejected, "Stale timestamp receipt");
    await writer.PublishAsync(53L, 1, token);
    var appended = await NextAsync(reader, token);
    Check(appended.Value == 53, "Anonymous seek skipped the next arrival");
    await CommitAsync(appended, token);
    Console.WriteLine("Verified full anonymous selection, head seek and stale receipt rejection.");
}

static async Task CheckTimestampSeekAsync(ICoherenceSession session, string work, CancellationToken token)
{
    var times = (await File.ReadAllLinesAsync(Path.Combine(work, "timestamps"), token))
        .Select(line => DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(line))).ToArray();
    await using var topic = await session.GetTopicAsync<long>("seek483", token);
    await using var reader = await topic.CreateSubscriberAsync(
        new TopicSubscriberOptions { Group = "clock", Mode = TopicSubscriberMode.Full }, token);
    Check(await reader.CanSeekByTimestampAsync(1, token), "Timestamp seek unavailable");
    Check((await reader.ReceiveFromChannelAsync(0, 1, token)).Count == 0, "Empty channel had a delivery");
    Check(await reader.SeekAsync(0, times[0], token) == null, "Empty channel reported a position");

    var rows = new List<TopicElement<long>>();
    foreach (var time in times)
    {
        var row = await NextAsync(reader, token);
        var peek = await reader.PeekAsync(1, row.Position, token);
        Check(row.Channel == 1 && row.Value == rows.Count + 1 && row.Timestamp == time && peek?.Timestamp == time,
            "Peek or delivery disagreed with the Java publication timestamp");
        rows.Add(row);
    }
    Check((await reader.ReceiveAsync(1, token)).Count == 0, "Timestamp channel failed to drain");

    async Task Expect(DateTimeOffset time, int index)
    {
        var position = await reader.SeekAsync(1, time, token);
        Check(position != null && (index == 0 || position == rows[index - 1].Position), "Wrong timestamp seek position");
        var row = await NextAsync(reader, token);
        Check(row.Position == rows[index].Position && row.Value == rows[index].Value,
            "Did not receive the first publication strictly after the timestamp");
    }

    await Expect(DateTimeOffset.UnixEpoch.AddTicks(-1), 0);
    await Expect(times[0].AddTicks(-1), 0);
    Check((await rows[2].CommitAsync(token)).Status == TopicCommitStatus.Rejected, "Timestamp seek revived a receipt");
    await Expect(times[1].AddTicks(-1), 1);
    await Expect(times[1].ToOffset(TimeSpan.FromHours(5.5)), 2);
    foreach (var time in new[] { times[2], times[2].AddDays(1) })
    {
        Check(await reader.SeekAsync(1, time, token) == rows[2].Position, "Failed to seek to the observed tail");
        Check((await reader.ReceiveAsync(1, token)).Count == 0, "Replayed a message at the tail");
    }
    await using var writer = await topic.CreatePublisherAsync(token);
    await writer.PublishAsync(4L, 1, token);
    var next = await NextAsync(reader, token);
    Check(next.Value == 4 && next.Channel == 1, "Timestamp seek skipped a later publication");
    await CommitAsync(next, token);
    Console.WriteLine("Verified Java timestamps, strict seek, empty and tail boundaries, stale receipts and append.");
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
    Check(first.Timestamp.HasValue && !await all.CanSeekByTimestampAsync(first.Channel, token),
        "Simple subscriber omitted publication time or advertised timestamp seek");
    await Reject<NotSupportedException>(() => all.SeekAsync(first.Channel, DateTimeOffset.UnixEpoch, token));
    Check(!await all.CanSeekAsync(first.Channel, token), "Simple mode advertised seek");
    await Reject<NotSupportedException>(() => all.SeekAsync(first.Channel, first.Position, token));
    await Reject<NotSupportedException>(() => all.ReceiveFromChannelAsync(first.Channel, 1, token));
    await Reject<NotSupportedException>(() => all.GetHeadsAsync(token));
    await Reject<NotSupportedException>(() => all.HeartbeatAsync(token));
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
