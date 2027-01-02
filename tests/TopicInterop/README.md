# Java and .NET Topics interoperability

The fixture runs the same asynchronous application against Extend and gRPC. Each test starts a fresh Java member, three paged topics and three durable groups. Only the selected provider handles the .NET application traffic. The cache control uses the same session and name as the input topic.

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
await using var reader = await topic.CreateSubscriberAsync("analytics");
await using var writer = await topic.CreatePublisherAsync();

var result = await writer.PublishAsync(9007199254740993L, channel: 1);
Console.WriteLine(result.Status);
foreach (var element in await reader.ReceiveAsync(limit: 8))
{
    Console.WriteLine((element.Channel, element.Value));
    var progress = await element.CommitAsync();
    Console.WriteLine(progress.Status);
}
```

Create the durable group before publishing the messages it needs to see. A receive can return an empty list. Process elements in channel order and commit only after successful processing. A commit covers preceding messages in that channel. Use the delivery's own `CommitAsync` and inspect its status. A position belongs to one channel on one topic. A subscriber cannot transfer its deliveries to another subscriber.

Acquiring a topic by name again in the same session returns the same typed handle. A conflicting type fails. Disposing a handle closes its publishers and subscribers without destroying the topic or deleting group progress. Use a new subscriber after a failed receive. Reconcile a lost publish or commit confirmation before deciding whether another attempt is safe.

## Evidence and limits

* Java publishes two ordered 64-bit values on channel 1. The .NET subscriber closes without committing. A replacement must receive the original value at the same position. The old delivery cannot be committed. The replacement commits both messages and checks for an empty receive.
* .NET publishes two different values on channel 1. Java checks the values and order, commits them and verifies both durable groups have no remaining messages before and after .NET closes.
* On a third topic, two .NET subscribers share a group. Deliveries prove transfer and return of one channel. An old receipt for that channel must stay invalid, while a retained channel and the new delivery must commit. Java checks the group after close.
* Local checks cover shared handle lifetime, cancellation before and after dispatch, and Extend wire and ownership events. The gRPC stream checks run in [GrpcInterop](../GrpcInterop/GrpcTopicChecks.cs).

This first profile uses POF and manual commits on simple named subscribers. It does not qualify automatic recovery, full-topic backpressure, arbitrary subscriber controls, seek or destructive administration. The fixture uses plaintext loopback. Cache TLS coverage is separate.
