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

## Lifetime and recovery

* The shared handle belongs to a session and name. Its type cannot change while it is active. Disposing it closes its local children and preserves the remote topic and durable groups.
* `IsActive` reflects the last observed local binding state. After a disconnect or a peer destroy retires the binding, call `GetTopicAsync` again on the same session for a fresh handle. Open a new subscriber to resume the group's last committed position. After an interrupted receive on an otherwise live topic, dispose and replace just the subscriber.
* A full topic returns `TopicPublishStatus.Full` without a position. A lost confirmation after dispatch raises `UncertainTopicOperationException`. The application must reconcile the outcome before deciding whether to retry. The client does not resend.
* `GetSubscriberGroupsAsync` returns a snapshot. `GetRemainingMessagesAsync` reports the uncommitted backlog of one group across channels. `DestroySubscriberGroupAsync` closes local subscribers in that group and deletes the group's progress for all users.
* `DestroyAsync` destroys the topic for all clients. A confirmed or uncertain destroy retires the local handle. Both protocols destroy by name, so coordinate destruction and recreation with other applications. A check on the client cannot prevent a concurrent server-side replacement.

## Evidence and limits

* Java publishes two ordered 64-bit values on channel 1. The .NET subscriber closes without committing. A replacement must receive the original value at the same position. The old delivery cannot be committed. The replacement commits both messages and checks for an empty receive.
* .NET publishes two different values on channel 1. Java checks the values and order, commits them and verifies both durable groups have no remaining messages before and after .NET closes.
* On a third topic, two .NET subscribers share a group. Deliveries prove transfer and return of one channel. An old receipt for that channel must stay invalid, while a retained channel and the new delivery must commit. Java checks the group after close.
* A dedicated service with two channels and a one-unit capacity retains a message on one channel. An offer on the second channel must report full without delivering the rejected value.
* The lifecycle test checks channel count, group enumeration, create-before-publish, remaining messages, deletion of one group, topic destruction and immediate reuse of the name.
* The [loopback fault fixture](TopicFaultLink.cs) withholds replies to a publication until an independent session observes the new backlog. It drops the connections and verifies the uncertain outcome, explicit reacquisition and resume without replay. A peer then destroys the topic. The test checks that stale deliveries and handles cannot affect the replacement.
* Local checks cover shared handle lifetime, cancellation before and after dispatch, and Extend wire and ownership events. The gRPC stream checks run in [GrpcInterop](../GrpcInterop/GrpcTopicChecks.cs).

The qualified profile on each positive line uses POF and simple named subscribers with explicit commits. Anonymous subscribers, the full subscriber protocol, seek and automatic resubscription are outside this API. The fixture uses plaintext loopback. Cache TLS coverage is separate.
