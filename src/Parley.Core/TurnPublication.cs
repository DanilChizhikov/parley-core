using System.Threading.Tasks;

namespace Parley.Core
{
    internal sealed record TurnPublication(ISessionHost Host, SessionJournal? Journal)
    {
        public ValueTask PublishAsync(SessionEvent message, ApprovalDecision? decision = null) =>
            Journal is null ? Host.PublishAsync(message) : Journal.PublishAsync(message, decision);
    }
}
