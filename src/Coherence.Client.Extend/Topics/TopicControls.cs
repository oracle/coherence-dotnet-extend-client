/*
 * Copyright (c) 2027, Oracle and/or its affiliates.
 *
 * Licensed under the Universal Permissive License v 1.0 as shown at
 * https://oss.oracle.com/licenses/upl.
 */
using System.Collections;

using Oracle.Coherence.Client.Topics;
using Tangosol.Net.Messaging;

namespace Oracle.Coherence.Client.Extend;

// Group mutations and backlog use the accepted NamedTopic channel. Metadata
// and topic destruction address the name on the original TopicService channel.
internal sealed class TopicControls(string name, IChannel service, IChannel topic, TopicReceiver receiver)
{
    internal bool IsActive => receiver.IsActive && topic.IsOpen && service.IsOpen;

    internal void CheckOpen()
    {
        if (!IsActive)
        {
            throw new InvalidOperationException("The Extend topic is no longer active. Reopen the handle.");
        }
    }

    internal Task<int> GetChannelCountAsync(CancellationToken token)
    {
        CheckOpen();
        return TopicRequest.SendAsync(service, TopicRequest.GetChannelCount, w => w.WriteString(1, name),
            r => r.Result is int count and > 0 ? count : throw new InvalidDataException("Invalid topic channel count."),
            token);
    }

    internal Task<IReadOnlyList<string>> GetSubscriberGroupsAsync(CancellationToken token)
    {
        CheckOpen();
        return TopicRequest.SendAsync<IReadOnlyList<string>>(service, TopicRequest.GetSubscriberGroups,
            w => w.WriteString(1, name), r =>
            {
                if (r.Result is not ICollection groups)
                {
                    throw new InvalidDataException("Invalid topic group list.");
                }
                var names = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var item in groups)
                {
                    if (item is not TopicWire.Group { Member: 0 } group || string.IsNullOrWhiteSpace(group.Name) ||
                        !names.Add(group.Name))
                    {
                        throw new InvalidDataException("Invalid subscriber group identity.");
                    }
                }
                return names.ToArray();
            }, token);
    }

    internal Task EnsureSubscriberGroupAsync(string group, CancellationToken token) =>
        ChangeGroupAsync(TopicRequest.EnsureSubscriberGroup, group, "ensure subscriber group", token);

    internal Task DestroySubscriberGroupAsync(string group, CancellationToken token) =>
        ChangeGroupAsync(TopicRequest.DestroySubscriberGroup, group, "destroy subscriber group", token);

    private Task ChangeGroupAsync(int request, string group, string operation, CancellationToken token)
    {
        CheckOpen();
        return TopicRequest.SendAsync(topic, request, w => w.WriteString(10, group),
            r => r.Result is null ? true : throw new InvalidDataException("Unexpected subscriber group response."),
            token, operation);
    }

    internal Task<long> GetRemainingMessagesAsync(string group, CancellationToken token)
    {
        CheckOpen();
        return TopicRequest.SendAsync<long>(topic, TopicRequest.GetRemainingMessages, w => w.WriteString(10, group),
            r => r.Result is int count and >= 0 ? count : throw new InvalidDataException("Invalid topic backlog."),
            token);
    }

    internal async Task DestroyAsync(CancellationToken token)
    {
        // DestroyTopicRequest is name-based. A stale handle must never send
        // this request after its original channel has closed or been destroyed.
        CheckOpen();
        try
        {
            await TopicRequest.SendAsync(service, TopicRequest.DestroyTopic, w => w.WriteString(1, name),
                r => r.Result is true ? true : throw new InvalidDataException("Unconfirmed topic destruction."),
                token, "destroy topic").ConfigureAwait(false);
        }
        catch (UncertainTopicOperationException)
        {
            receiver.Close();
            throw;
        }
        // A destroy event and topic channel close may precede the independent
        // service response. Only that response confirms the operation.
        receiver.Close();
    }
}
