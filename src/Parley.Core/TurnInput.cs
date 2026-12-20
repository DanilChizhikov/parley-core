using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public sealed class TurnInput
    {
        public const string Notice = "turn_input";
        public const string PendingNotice = "turn_input_pending";
        public const string AcceptedNotice = "turn_input_accepted";

        private readonly object _gate = new();

        public bool Accepted => _accepted;

        public bool Available
        {
            get
            {
                lock (_gate)
                {
                    return _write != null && _pending == null && !_confirming;
                }
            }
        }

        internal string? PendingId
        {
            get
            {
                lock (_gate)
                {
                    return _pending?.Id;
                }
            }
        }

        private Func<string, TurnRequest, Task>? _write;
        private TurnRequest? _request;
        private Pending? _pending;
        private bool _confirming;
        private volatile bool _accepted;

        public async Task<InputDelivery> SendAsync(string prompt, IReadOnlyList<TurnImage> images)
        {
            Pending pending;
            Task write;
            try
            {
                lock (_gate)
                {
                    if (_confirming || _pending != null || _write == null || _request == null)
                    {
                        return InputDelivery.Rejected;
                    }

                    var request = _request with { Prompt = prompt, Images = images };
                    var id = Guid.NewGuid().ToString("D");
                    pending = new Pending(id, prompt);
                    _pending = pending;
                    write = _write(id, request);
                }

                await write.ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or System.IO.IOException or ObjectDisposedException or AgentBackendException)
            {
                Close();
                return InputDelivery.Unconfirmed;
            }
            catch
            {
                Close();
                throw;
            }

            return await pending.Reply.Task.ConfigureAwait(false);
        }

        internal void Open(TurnRequest request, Func<string, TurnRequest, Task> write)
        {
            lock (_gate)
            {
                _request = request;
                _write = write;
            }
        }

        internal BackendNotice Accept()
        {
            _accepted = true;
            return new BackendNotice(AcceptedNotice, string.Empty);
        }

        internal async Task ConfirmAsync((string? Id, bool Success) reply, Task previous, (IAgentSink Sink, CancellationToken Token) target)
        {
            Pending? pending = null;
            lock (_gate)
            {
                if (_pending != null && _pending.Id == reply.Id)
                {
                    pending = _pending;
                    _pending = null;
                    _confirming = true;
                }
            }
            try
            {
                await previous.ConfigureAwait(false);
                if (pending == null)
                {
                    return;
                }
                if (reply.Success)
                {
                    var notice = new BackendNotice(Notice, pending.Prompt);
                    await target.Sink.PublishAsync(notice, target.Token).ConfigureAwait(false);
                }
                lock (_gate)
                {
                    _confirming = false;
                    pending.Reply.TrySetResult(reply.Success ? InputDelivery.Delivered : InputDelivery.Rejected);
                }
            }
            catch
            {
                pending?.Reply.TrySetResult(InputDelivery.Unconfirmed);
                throw;
            }
        }

        internal void Close()
        {
            lock (_gate)
            {
                _pending?.Reply.TrySetResult(InputDelivery.Unconfirmed);
                _pending = null;
                _confirming = false;
                _write = null;
                _request = null;
            }
        }

        private sealed record Pending(string Id, string Prompt)
        {
            internal TaskCompletionSource<InputDelivery> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
