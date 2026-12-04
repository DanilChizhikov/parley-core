using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public sealed class AgentSession : IAsyncDisposable
    {
        private readonly IAgentBackend _backend;
        private readonly ISessionHost _host;
        private readonly SessionBinding? _binding;
        private readonly SemaphoreSlim _turnGate = new(1);
        private readonly CancellationTokenSource _shutdown = new();
        private readonly object _disposalLock = new();
        private Task? _disposal;

        public AgentSession(IAgentBackend backend, ISessionHost host) : this(backend, host, null)
        {
        }

        public AgentSession(IAgentBackend backend, ISessionHost host, SessionBinding? binding)
        {
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _binding = binding;
        }

        public async Task<TurnFinished> RunTurnAsync(TurnRequest request, CancellationToken cancellationToken)
        {
            ThrowIfDisposing();
            if (!_turnGate.Wait(0))
            {
                throw new InvalidOperationException("A turn is already running.");
            }

            try
            {
                ThrowIfDisposing();
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
                var access = (_binding?.Store as BoundSessionStore)?.Access;
                if (request.ToolPolicy is { } policy && !policy.Owns(access))
                {
                    throw new SessionOwnershipException();
                }

                if (access is not null)
                {
                    await access.EnsureWritableAsync(lifetime.Token).ConfigureAwait(false);
                }

                await using var ownership = access is null ? null : new SessionOwnershipWatch(access, lifetime);
                var turnId = Guid.NewGuid();
                var journal = _binding is null ? null : new SessionJournal(_binding, _host, lifetime);
                var publication = new TurnPublication(_host, journal);
                var sink = new TurnSink(turnId, publication, lifetime.Token);
                var started = new TurnStarted(turnId, request.Session);
                if (journal is null)
                {
                    await _host.PublishAsync(started).ConfigureAwait(false);
                }
                else
                {
                    await journal.StartAsync(started, request).ConfigureAwait(false);
                }

                if (access is not null)
                {
                    await access.EnsureWritableAsync().ConfigureAwait(false);
                }

                var metadata = access?.Metadata ?? _binding?.Metadata;
                var result = metadata is not null && request.ToolPolicy is null && Codex.CodexGovernance.IsMarked(metadata)
                    ? new TurnFinished(turnId, TurnStatus.Failed, "codex_governed_policy_required")
                    : await RunBackendAsync(request, sink, lifetime.Token).ConfigureAwait(false);
                await sink.FinishAsync(result).ConfigureAwait(false);
                return result;
            }
            finally
            {
                _turnGate.Release();
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_disposalLock)
            {
                _disposal ??= Task.Run(DisposeBackendAsync);
                return new ValueTask(_disposal);
            }
        }

        private async Task<TurnFinished> RunBackendAsync(
            TurnRequest request,
            TurnSink sink,
            CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _backend.RunTurnAsync(request, sink, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return new TurnFinished(sink.TurnId, TurnStatus.Completed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new TurnFinished(sink.TurnId, TurnStatus.Cancelled);
            }
            catch (AgentBackendException exception)
            {
                return new TurnFinished(sink.TurnId, TurnStatus.Failed, exception.Code);
            }
            catch (Exception exception) when (exception is not SessionPersistenceException)
            {
                return new TurnFinished(sink.TurnId, TurnStatus.Failed, "backend_failure");
            }
        }

        private void ThrowIfDisposing()
        {
            lock (_disposalLock)
            {
                if (_disposal is not null)
                {
                    throw new ObjectDisposedException(nameof(AgentSession));
                }
            }
        }

        private async Task DisposeBackendAsync()
        {
            try
            {
                _shutdown.Cancel();
            }
            finally
            {
                await _turnGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await _backend.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    _shutdown.Dispose();
                    _turnGate.Release();
                }
            }
        }
    }
}
