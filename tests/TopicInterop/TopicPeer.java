/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
import com.tangosol.net.CacheFactory;
import com.tangosol.net.DefaultCacheServer;
import com.tangosol.net.topic.NamedTopic;
import com.tangosol.net.topic.Publisher;
import com.tangosol.net.topic.Subscriber;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.concurrent.TimeUnit;

/** Independent Java producer and durable consumer on one stock CE member. */
public final class TopicPeer {
    public static void main(String[] args) throws Exception {
        Path work = Path.of(args[0]);
        var factory = CacheFactory.getConfigurableCacheFactory();
        var server = new DefaultCacheServer(factory);
        try {
            server.startDaemon(DefaultCacheServer.DEFAULT_WAIT_MILLIS);
            NamedTopic<Long> input = factory.ensureTopic("from-java");
            NamedTopic<Long> output = factory.ensureTopic("from-dotnet");
            NamedTopic<Long> handoff = factory.ensureTopic("handoff");
            NamedTopic<Long> full = factory.ensureTopic("full");
            input.ensureSubscriberGroup("dotnet");
            output.ensureSubscriberGroup("java");
            try (Publisher<Long> publisher = input.createPublisher(Publisher.OrderBy.id(1))) {
                for (long n = 0; n < 2; ++n) {
                    var status = publisher.publish(9007199254740993L + n).get(20, TimeUnit.SECONDS);
                    if (status.getChannel() != 1) {
                        throw new AssertionError("Unexpected publication channel " + status.getChannel());
                    }
                }
            }
            // With the default 257 partitions, this name starts at page zero.
            NamedTopic<Long> timed = factory.ensureTopic("seek483");
            seedTimed(timed, work);
            Files.createFile(work.resolve("ready"));

            // Read and commit while the .NET clients are still connected. A forced
            // disconnect must not race Java group creation in this control.
            await(work.resolve("published"));
            if (input.getRemainingMessages("dotnet") != 0) {
                throw new AssertionError("The .NET commit did not advance the durable group");
            }
            try (Subscriber<Long> sub = output.createSubscriber(Subscriber.inGroup("java"))) {
                for (long n = 0; n < 2; ++n) {
                    var row = sub.receive().get(20, TimeUnit.SECONDS);
                    if (row.getChannel() != 1 || !Long.valueOf(9007199254740995L + n).equals(row.getValue())
                            || !row.commit().isSuccess()) {
                        throw new AssertionError("Unexpected .NET value, order, channel or commit");
                    }
                }
            }
            if (output.getRemainingMessages("java") != 0) {
                throw new AssertionError("The Java commit did not advance the durable group");
            }
            Files.createFile(work.resolve("verified"));
            await(work.resolve("closed"));
            if (input.getRemainingMessages("dotnet") != 0 || output.getRemainingMessages("java") != 0) {
                throw new AssertionError("Group progress changed on client close");
            }
            if (!handoff.getSubscriberGroups().contains("owners") || handoff.getRemainingMessages("owners") != 0) {
                throw new AssertionError("Missing group or outstanding delivery after ownership transfer");
            }
            if (!full.getSubscriberGroups().contains("control") || full.getRemainingMessages("control") != 0) {
                throw new AssertionError("Full subscriber failed to commit its final deliveries");
            }
            if (!timed.getSubscriberGroups().contains("clock") || timed.getRemainingMessages("clock") != 0) {
                throw new AssertionError("Timestamp reader failed to advance the durable group");
            }
            System.out.println("Java verified ordered values and group commits after client close.");
        } finally {
            server.shutdownServer();
        }
    }

    // Capture actual server timestamps with a separate Java group.
    private static void seedTimed(NamedTopic<Long> topic, Path work) throws Exception {
        topic.ensureSubscriberGroup("clock");
        var times = new StringBuilder();
        try (Subscriber<Long> witness = topic.createSubscriber(Subscriber.inGroup("witness"));
                Publisher<Long> publisher = topic.createPublisher(Publisher.OrderBy.id(1))) {
            long previous = -1;
            for (long n = 1; n <= 3; n++) {
                publisher.publish(n).get(20, TimeUnit.SECONDS);
                var row = witness.receive().get(20, TimeUnit.SECONDS);
                long time = row.getTimestamp().toEpochMilli();
                if (row.getChannel() != 1 || !Long.valueOf(n).equals(row.getValue())
                        || time <= previous || !row.commit().isSuccess()) {
                    throw new AssertionError("Unexpected Java timestamp witness");
                }
                previous = time;
                times.append(time).append('\n');
                while (n < 3 && CacheFactory.getCluster().getTimeMillis() <= time) {
                    Thread.sleep(1);
                }
            }
        }
        Files.writeString(work.resolve("timestamps"), times);
    }

    private static void await(Path marker) throws Exception {
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(110);
        while (!Files.exists(marker)) {
            if (System.nanoTime() >= deadline) {
                throw new AssertionError("Timed out waiting for " + marker.getFileName());
            }
            Thread.sleep(50);
        }
    }
}
