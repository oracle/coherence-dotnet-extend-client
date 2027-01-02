/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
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
    }
    Check((await cache.GetAsync("control", token)).Value == "before", "Lost the cache control");
    await cache.PutAsync("control", "after", token);
    Check((await cache.GetAsync("control", token)).Value == "after", "Cache writes failed");
    Console.WriteLine("Independent cache remained usable.");
}
File.WriteAllText(Path.Combine(args[2], "closed"), "");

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
    File.WriteAllText(Path.Combine(work, "published"), "");
    while (!File.Exists(Path.Combine(work, "verified")))
    {
        await Task.Delay(50, token);
    }
    Console.WriteLine("Java acknowledged both .NET publications.");
    await input.DisposeAsync();
    await Reject<ObjectDisposedException>(() => subscriber.ReceiveAsync(1, token));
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
