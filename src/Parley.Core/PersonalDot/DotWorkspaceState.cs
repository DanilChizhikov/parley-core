using System;
using System.Collections.Generic;

namespace Parley.Core.PersonalDot
{
    public enum DotDeliveryState { Uncertain, RelayAccepted, ReplyReceived }

    public sealed record DotWorkspaceDescriptor(DotScope Scope, DotConnection Connection, Guid Revision)
    {
        public long ArchivedThrough { get; init; }
    }

    public sealed record DotAttempt(DotRequest Request, DotDeliveryReceipt? Receipt, DotDeliveryState State)
    {
        public DotEvent? Reply { get; init; }
    }

    public sealed class DotWorkspaceState
    {
        public DotWorkspaceState(DotWorkspaceDescriptor descriptor, IReadOnlyList<DotAttempt> attempts, IReadOnlyList<DotEvent> events)
        {
            Descriptor = descriptor ?? throw new DotRelayException(DotRelayFailure.InvalidInput);
            Attempts = DotBounds.Copy(attempts, DotBounds.MaxAttempts);
            Events = DotBounds.Copy(events, DotBounds.MaxEvents);
            DotBounds.Workspace(this);
        }

        public DotWorkspaceDescriptor Descriptor { get; }
        public DotScope Scope => Descriptor.Scope;
        public DotConnection Connection => Descriptor.Connection;
        public Guid Revision => Descriptor.Revision;
        public IReadOnlyList<DotAttempt> Attempts { get; }
        public IReadOnlyList<DotEvent> Events { get; }
        public DotAttempt? Current => Attempts.Count == 0 ? null : Attempts[Attempts.Count - 1];
        public long ArchivedThrough => Descriptor.ArchivedThrough;
        public DotCursor Cursor => new(Scope, ArchivedThrough + Events.Count);

        public static DotWorkspaceState Create(DotScope scope, DotConnection connection) =>
            new(new DotWorkspaceDescriptor(scope, connection, Guid.NewGuid()), Array.Empty<DotAttempt>(), Array.Empty<DotEvent>());
    }
}
