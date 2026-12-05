using Parley.Core;

namespace Parley.ConsoleHost;

internal static class ConsoleSessionResume
{
    internal static async ValueTask<SessionContext> CreateContextAsync(SessionAccess access, CancellationToken token)
    {
        var context = access.Metadata.CreateContext();
        if (access.Metadata.Backend != "claude")
        {
            return context;
        }

        Guid? candidateTurn = null;
        string? candidate = null;
        string? committed = null;
        await foreach (var entry in access.ReadHistoryAsync(cancellationToken: token))
        {
            var record = entry.Record;
            if (record.Kind == "backend_session_started")
            {
                candidateTurn = record.TurnId;
                candidate = record.BackendSessionId;
            }
            else if (record.Kind == "turn_finished" && record.TurnId == candidateTurn &&
                record.Status == nameof(TurnStatus.Completed))
            {
                committed = candidate ?? committed;
            }
        }

        return context with { BackendSessionId = committed };
    }
}
