using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.PersonalDot
{
    public interface IDotRelayTransport
    {
        ValueTask<DotDeliveryReceipt> EnqueueAsync(DotSubmission submission, CancellationToken cancellationToken);
        ValueTask<DotEventPage> ReadEventsAsync(DotPoll poll, CancellationToken cancellationToken);
    }
}
