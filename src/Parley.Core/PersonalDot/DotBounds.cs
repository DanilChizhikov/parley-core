using System;
using System.Collections.Generic;
using System.Text;

namespace Parley.Core.PersonalDot
{
    internal static class DotBounds
    {
        internal const int MaxAttempts = 32;
        internal const int MaxEvents = 256;
        internal const int MaxPage = 32;
        internal const int MaxNodes = 64;
        internal const int MaxBody = 1024 * 1024;
        private static readonly UTF8Encoding Utf8 = new(false, true);

        internal static IReadOnlyList<T> Copy<T>(IReadOnlyList<T> items, int limit) where T : class
        {
            Require(items is not null && items.Count <= limit);
            var copy = new T[items!.Count];
            for (var i = 0; i < copy.Length; i++)
            {
                Require(items[i] is not null);
                copy[i] = items[i];
            }
            return Array.AsReadOnly(copy);
        }

        internal static void Scope(DotScope scope) => Require(scope is not null && scope.ConversationId != Guid.Empty &&
            scope.ConnectionRevision != Guid.Empty && scope.Generation != Guid.Empty);

        internal static void Identity(DotIdentity identity)
        {
            Require(identity is not null && identity.RequestId != Guid.Empty && identity.AttemptId != Guid.Empty);
            Scope(identity!.Scope);
        }

        internal static void Connection(DotConnection connection, DotScope scope)
        {
            Scope(scope);
            Require(connection is not null && connection.Revision == scope.ConnectionRevision &&
                connection.RelayEndpoint is { IsAbsoluteUri: true } uri && uri.Scheme == Uri.UriSchemeHttps &&
                uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
                uri.AbsoluteUri.Length <= 2048 && uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal) &&
                ValidText(connection.CredentialReference, 256) && ValidBearerHeader(connection.BearerHeaderName));
        }

        internal static bool ValidBearerHeader(string? name)
        {
            if (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase)) return true;
            if (name is null || name.Length > 64 || !name.EndsWith("-Authorization", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase) || !IsAsciiLetter(name[0])) return false;
            for (var i = 1; i < name.Length; i++)
            {
                var c = name[i];
                if (!IsAsciiLetter(c) && c is not (>= '0' and <= '9' or '-')) return false;
            }
            return true;
        }

        private static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

        internal static void Request(DotRequest request)
        {
            Require(request is not null);
            Identity(request!.Identity);
            Require(ValidText(request.Prompt, 32 * 1024));
        }

        internal static void Receipt(DotDeliveryReceipt receipt, DotIdentity identity) =>
            Require(receipt is not null && receipt.Identity == identity && receipt.ReceiptId != Guid.Empty);

        internal static void Cursor(DotCursor cursor)
        {
            Require(cursor is not null && cursor.Sequence >= 0);
            Scope(cursor!.Scope);
        }

        internal static void Event(DotEvent item)
        {
            Require(item is not null && item.EventId != Guid.Empty && item.Sequence > 0);
            Identity(item!.Identity);
            if (item.Kind == DotEventKind.Report)
            {
                Require(item.Text is null && item.Report is not null);
                Report(item.Report!);
            }
            else
            {
                Require(item.Kind is DotEventKind.Progress or DotEventKind.Reply && item.Report is null && ValidText(item.Text, 16 * 1024));
            }
        }

        private static void Report(DotTaskReport report)
        {
            var nodes = report.Nodes;
            Require(nodes.Count > 0 && nodes.Count <= MaxNodes);
            var byId = new Dictionary<Guid, DotTaskNode>();
            var roots = 0;
            for (var i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                Require(n.Id != Guid.Empty && n.ParentId != n.Id && ValidText(n.Label, 512) && Enum.IsDefined(typeof(DotTaskStatus), n.Status));
                Require(byId.TryAdd(n.Id, n));
                if (n.ParentId is null) roots++;
            }
            Require(roots == 1);
            for (var i = 0; i < nodes.Count; i++)
            {
                var parent = nodes[i].ParentId;
                var depth = 0;
                while (parent is Guid id)
                {
                    Require(++depth < nodes.Count && byId.TryGetValue(id, out var n));
                    parent = byId[id].ParentId;
                }
            }
        }

        internal static void Workspace(DotWorkspaceState state)
        {
            Connection(state.Connection, state.Scope);
            Require(state.Revision != Guid.Empty && state.ArchivedThrough >= 0 && state.ArchivedThrough <= long.MaxValue - state.Events.Count);
            Require(state.ArchivedThrough == 0 || state.Attempts.Count > 0);
            var requests = new HashSet<Guid>();
            var attempts = new HashSet<Guid>();
            var receipts = new HashSet<Guid>();
            var events = new HashSet<Guid>();
            var replies = new HashSet<Guid>();
            var offset = 0;
            long previousReply = 0;
            for (var i = 0; i < state.Attempts.Count; i++)
            {
                var attempt = state.Attempts[i];
                Request(attempt.Request);
                var id = attempt.Request.Identity;
                Require(id.Scope == state.Scope && requests.Add(id.RequestId) && attempts.Add(id.AttemptId));
                if (attempt.Receipt is { } receipt)
                {
                    Receipt(receipt, id);
                    Require(receipts.Add(receipt.ReceiptId));
                }
                var reply = attempt.Reply;
                if (reply is not null)
                {
                    Event(reply);
                    Require(reply.Identity == id && reply.Kind == DotEventKind.Reply && replies.Add(reply.EventId) &&
                        reply.Sequence > previousReply && reply.Sequence <= state.Cursor.Sequence);
                }
                var sawReply = false;
                while (offset < state.Events.Count && state.Events[offset].Identity == id)
                {
                    var item = state.Events[offset];
                    Event(item);
                    Require(!sawReply && item.Sequence == state.ArchivedThrough + offset + 1 && item.Sequence > previousReply &&
                        events.Add(item.EventId) && (reply is null || item.Sequence <= reply.Sequence));
                    if (item.Kind == DotEventKind.Reply)
                    {
                        Require(item == reply);
                        sawReply = true;
                    }
                    offset++;
                }
                Require(reply is null || reply.Sequence <= state.ArchivedThrough || sawReply);
                var actual = reply is not null ? DotDeliveryState.ReplyReceived : attempt.Receipt is null ? DotDeliveryState.Uncertain : DotDeliveryState.RelayAccepted;
                Require(attempt.State == actual && (i == state.Attempts.Count - 1 || reply is not null));
                if (reply is not null) previousReply = reply.Sequence;
            }
            Require(offset == state.Events.Count);
            for (var i = 0; i < state.Attempts.Count; i++)
            {
                if (state.Attempts[i].Reply is { } reply && reply.Sequence <= state.ArchivedThrough)
                    Require(!events.Contains(reply.EventId));
            }
        }

        internal static bool ValidText(string? value, int maxBytes)
        {
            if (string.IsNullOrWhiteSpace(value) || value!.Length > maxBytes || value.IndexOf('\0') >= 0)
                return false;
            try { return Utf8.GetByteCount(value) <= maxBytes; }
            catch (EncoderFallbackException) { return false; }
        }

        internal static void Require(bool valid)
        {
            if (!valid) throw new DotRelayException(DotRelayFailure.InvalidInput);
        }
    }
}
