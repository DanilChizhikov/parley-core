using System;
using System.Collections.Generic;

namespace Parley.Core.PersonalDot
{
    public sealed record DotScope(Guid ConversationId, Guid ConnectionRevision, Guid Generation);

    public sealed record DotIdentity(DotScope Scope, Guid RequestId, Guid AttemptId);

    public sealed record DotConnection(Guid Revision, Uri RelayEndpoint, string CredentialReference)
    {
        public string BearerHeaderName { get; init; } = "Authorization";
    }

    public sealed record DotRequest(DotIdentity Identity, string Prompt);

    public sealed record DotSubmission(DotConnection Connection, DotRequest Request);

    public sealed record DotCursor(DotScope Scope, long Sequence);

    public sealed record DotPoll(DotConnection Connection, DotCursor Cursor);

    public sealed record DotArchiveRequest(DotPoll Current, long ThroughSequence);

    public sealed record DotDeliveryReceipt(DotIdentity Identity, Guid ReceiptId);

    public enum DotEventKind { Progress, Reply, Report }

    public enum DotTaskStatus { Pending, Running, Completed, Failed }

    public sealed record DotTaskNode(Guid Id, Guid? ParentId, string Label, DotTaskStatus Status);

    public sealed class DotTaskReport
    {
        public DotTaskReport(IReadOnlyList<DotTaskNode> nodes)
        {
            Nodes = DotBounds.Copy(nodes, DotBounds.MaxNodes);
        }

        public IReadOnlyList<DotTaskNode> Nodes { get; }
    }

    public sealed record DotEvent(DotIdentity Identity, Guid EventId, long Sequence)
    {
        public DotEventKind Kind { get; init; }
        public string? Text { get; init; }
        public DotTaskReport? Report { get; init; }
    }

    public sealed class DotEventPage
    {
        public DotEventPage(DotCursor after, IReadOnlyList<DotEvent> events)
        {
            After = after;
            Events = DotBounds.Copy(events, DotBounds.MaxPage);
        }

        public DotCursor After { get; }
        public IReadOnlyList<DotEvent> Events { get; }
    }
}
