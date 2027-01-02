# Java and .NET Topics interoperability

The fixture runs the same asynchronous application against Extend and gRPC. Each test starts a fresh Java member with private paged topics and durable groups. Only the selected provider handles the .NET application traffic. The cache control uses the same session and name as the input topic.

## Run locally

Use the .NET 11 SDK with .NET 10 and 11 runtimes, Python 3, Maven and JDK 21. From the repository root run the full matrix or select a single provider and runtime.

```sh
python3 tests/scripts/test-topics.py
python3 tests/scripts/test-topics.py --provider extend --framework net10.0
python3 tests/scripts/test-topics.py --provider grpc --framework net11.0
```

Use `--version` with an exact value from `python3 tests/scripts/coherence-releases.py` to narrow the run to one CE version. CI provides that resolver's output to both the cache and Topics jobs. Leave loopback ports 18944–18946 free. Each case uses stock Maven artifacts and a separate temporary working directory.

| CE line | Extend | gRPC |
| --- | --- | --- |
| 14.1.1.0.x | Explicitly unsupported | No published proxy, checked by the [cache suite](../GrpcFixture/README.md) |
| 14.1.2.0.x | Explicitly unsupported | Explicitly unsupported |
| 15.1.1.0.x, 26.1.0.0.x, 26.10 and patches, 27.01-SNAPSHOT | Bidirectional Java exchange | Bidirectional Java exchange |

The driver checks 22 combinations across both runtimes. Each negative control must observe `NotSupportedException` and successful cache operations before and after. Startup, connection and download failures fail the run.

## Shared API

Given an open typed session, application code is the same for either provider.

```csharp
await using var topic = await session.GetTopicAsync<long>("prices");
await topic.EnsureSubscriberGroupAsync("analytics");
await using var reader = await topic.CreateSubscriberAsync("analytics");
await using var writer = await topic.CreatePublisherAsync();

int channels = await topic.GetChannelCountAsync();
var result = await writer.PublishAsync(9007199254740993L, channel: channels - 1);
Console.WriteLine(result.Status);
foreach (var element in await reader.ReceiveAsync(limit: 8))
{
    Console.WriteLine((element.Channel, element.Value));
    var progress = await element.CommitAsync();
    Console.WriteLine(progress.Status);
}
```

Create the durable group before publishing the messages it needs to see. A receive can return an empty list. Process elements in channel order and commit only after successful processing. A commit covers preceding messages in that channel. Use the delivery's own `CommitAsync` and inspect its status. A position belongs to one channel on one topic. A subscriber cannot transfer its deliveries to another subscriber.

## Subscriber options

```csharp
await using var live = await topic.CreateSubscriberAsync(
    new TopicSubscriberOptions { Channels = [0] });
var owned = await live.GetOwnedChannelsAsync();
await using var durable = await session.OpenRecoveringSubscriberAsync<long>(
    "prices", new TopicSubscriberOptions { Group = "analytics", Channels = [0] },
    maxRecoveries: 2);
```

Omit `Group` to start a private anonymous subscription. It has no durable restart point. Omit `Channels` to use the default allocation. The client copies an explicit selection at open and rejects empty, duplicate, negative or out-of-range channels. A selection limits delivery. It does not remove messages on other channels from the durable group's backlog.

`GetOwnedChannelsAsync` gives a snapshot. An anonymous reader uses its selected channels or the channel count at open when the connector returns an empty assignment. Named groups can reassign channels. `element.IsCommittedAsync()` checks progress on the original subscriber. It cannot give a stale element the right to commit.

## Full subscriber controls

`CreateSubscriberAsync("analytics")` keeps the default simple reader. Select the full protocol explicitly when the application needs to poll a channel directly, inspect progress or move the cursor.

```csharp
await using var full = await topic.CreateSubscriberAsync(new TopicSubscriberOptions
{
    Group = "auditor",
    Mode = TopicSubscriberMode.Full,
    Channels = [0]
});

await full.HeartbeatAsync();
var progress = await full.GetLastCommittedAsync();
if (progress.TryGetValue(0, out var committed) && await full.CanSeekAsync(0))
{
    var actual = await full.SeekAsync(0, committed);
    var batch = await full.ReceiveFromChannelAsync(0, limit: 8);
}
```

* `GetHeadsAsync` returns the boundaries before the first retained page on each populated channel. Use those boundaries for seek. `GetTailsAsync` returns the last published positions. `GetLastCommittedAsync` reports committed group progress. Each snapshot is limited to the current assignment and can omit channels without a position.
* `PeekAsync(channel, position)` inspects an available value at an element position without advancing the cursor. A peek has no commit method. Retention can change while peeking. The server may reject a position whose value has expired.
* `ReceiveFromChannelAsync` checks ownership. `ReceiveAsync` on a full reader rotates through assigned channels and returns the first nonempty batch. An empty poll is a possible result even after seek.
* `CanSeekAsync` checks the active full reader and current ownership. A named subscriber has to initialize and confirm a durable subscription. An anonymous reader initializes without a durable ID. A change of assignment can still prevent a subsequent operation. A replacement reader checks its own binding.
* `SeekAsync` returns the server's actual position. Delivery resumes **after** that position. Rewinding can move durable group progress backwards and cannot restore data the server has discarded. Coordinate with other group members. Existing receipts on the affected channel lose their commit rights. After a seek the client checks server progress. Some releases can acknowledge a rewind but skip a previously committed value. If progress remains ahead of the acknowledged position or verification fails, the reader raises `UncertainTopicOperationException` and stops further reads and commits. Reopen the reader and reconcile group progress explicitly. The client never resends a seek.

### Seek by publication time

Deliveries and peeks expose the server publication time as a UTC `DateTimeOffset?` when available. Use a full subscriber and check the channel before seeking. For example, to resume after a known instant on channel 0, use the following code.

```csharp
if (await full.CanSeekByTimestampAsync(0))
{
    var cursor = await full.SeekAsync(0, publishedAt);
    // A null cursor means the channel was empty and the reader did not move.
}
```

Here `publishedAt` is a `DateTimeOffset`. A timestamp seek selects the first retained message **strictly later** than that instant. Publications can share the same millisecond. Use position seek to resume after a particular message.

The client first reads the tail and peeks at its timestamp. At or beyond that time it seeks once to the observed position, leaving later appends eligible even if their timestamps precede the requested time. On an empty channel it sends no seek. If the observed tail cannot be verified, the operation fails before sending a seek. Retention and ownership can still change during the operation. The same receipt and uncertain outcome rules apply as for position seek.

### Reconcile a rewind

If a group has already committed past a requested position, verify progress before resuming. In a five-message test, CE 15.1.1-0-6, 26.1.0-0-0 and 26.10 acknowledged a rewind from message 3 to message 2 while retaining the commit at 3. The client raised `UncertainTopicOperationException`. A fresh Java reader resumed at 4. The tested 27.01 development snapshot moved the commit back to 2 and resumed at 3.

After a rewind before the first message, the 15.1.1 and 26.1.0 builds still reported two remaining messages even though the group could read all five again. Use committed positions and actual delivery to reconcile an uncertain rewind. Treat `GetRemainingMessagesAsync` as advisory after a seek.

## Lifetime and recovery

* The shared handle belongs to a session and name. Its type cannot change while it is active. Disposing it closes its local children and preserves the remote topic and durable groups.
* `IsActive` reflects the last observed local binding state. After a disconnect or a peer destroy retires the binding, call `GetTopicAsync` again on the same session for a fresh handle. Open a new subscriber to resume the group's last committed position. After an interrupted receive on an otherwise live topic, dispose and replace just the subscriber.
* An opt-in `OpenRecoveringSubscriberAsync` reader can rejoin a named group on receive after a confirmed transport loss. Each replacement attempt consumes one unit of its lifetime budget. `RecoveryCount` counts successful rejoins. Process uncommitted redeliveries safely. Neither commits nor offers are retried. Disposing this reader leaves the shared topic open.
* Recovery stops if the durable group is missing. Group lookup and join are separate server operations. Coordinate group deletion and recreation externally, including during an outage. A replacement group with the same name is indistinguishable by name alone.
* A full topic returns `TopicPublishStatus.Full` without a position. A lost confirmation after dispatch raises `UncertainTopicOperationException`. The application must reconcile the outcome before deciding whether to retry. The client does not resend.
* `GetSubscriberGroupsAsync` returns a snapshot. `GetRemainingMessagesAsync` reports the uncommitted backlog of one group across channels. `DestroySubscriberGroupAsync` closes local subscribers in that group and deletes the group's progress for all users.
* `DestroyAsync` destroys the topic for all clients. A confirmed or uncertain destroy retires the local handle. Both protocols destroy by name, so coordinate destruction and recreation with other applications. A check on the client cannot prevent a concurrent server-side replacement.

## Evidence and limits

* Java publishes two ordered 64-bit values on channel 1. The .NET subscriber closes without committing. A replacement must receive the original value at the same position. The old delivery cannot be committed. The replacement commits both messages and checks for an empty receive.
* .NET publishes two different values on channel 1. Java checks the values and order, commits them and verifies both durable groups have no remaining messages before and after .NET closes.
* On a third topic, two .NET subscribers share a group. Deliveries prove transfer and return of one channel. An old receipt for that channel must stay invalid, while a retained channel and the new delivery must commit. Java checks the group after close.
* Two anonymous subscribers and one named group verify selected and default channels, private progress, commit queries, group visibility and the starting point of a new anonymous subscription.
* A dedicated service with two channels and a one-unit capacity retains a message on one channel. An offer on the second channel must report full without delivering the rejected value.
* The lifecycle test checks channel count, group enumeration, create-before-publish, remaining messages, deletion of one group, topic destruction and immediate reuse of the name.
* The [loopback fault fixture](TopicFaultLink.cs) withholds replies to a publication until an independent session observes the new backlog. It drops the connections and verifies the uncertain outcome, explicit reacquisition and an opt-in reader's automatic resume from its selected channel without replay. A peer then destroys the topic. The test checks that stale deliveries and handles cannot affect the replacement.
* Local checks cover shared handle lifetime, cancellation before and after dispatch, and Extend wire and ownership events. The gRPC stream checks run in [GrpcInterop](../GrpcInterop/GrpcTopicChecks.cs).

The positive profiles use POF, simple and full readers, named and anonymous subscriptions and explicit commits. The fixture uses plaintext loopback. Cache TLS coverage is separate.

## Seek qualification

Separate wire probes on Extend and gRPC found a server-dependent difference with simple readers. Publish several values on one channel, consume at least two, commit the first and seek back to its position. CE 26.10 acknowledged the seek, but subsequent reads stalled with messages outstanding. A 27.01 development snapshot delivered the second value again without another publication. Both negotiated version 1.

Full readers poll each channel directly. The shared suite verifies replay after partial reads and after draining a channel, with no intervening publication. It also verifies that a tail seek waits for new data, a stale receipt cannot commit, a different channel retains its receipt, and Java sees the final durable progress. Simple readers report no seek support on every line.

On CE 15.1.1, 26.1.0 and 26.10, direct timestamp requests failed when the server found no later element. A 27.01 development snapshot handled that boundary. The shared suite uses a separate Java group to capture publication times, checks the exact instant and one tick earlier, verifies the page-zero boundary, and confirms that seeking into the future leaves the next append readable. Java verifies the final group progress after the client closes.
