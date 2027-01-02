using System;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    public sealed class AgentSession : IAsyncDisposable
    {
        private const string DeadlineExceeded = "turn_deadline_exceeded";
        private readonly IAgentBackend _backend;
        private readonly ISessionHost _host;
        private readonly SessionBinding? _binding;
        private readonly SemaphoreSlim _turnGate = new(1);
        private readonly CancellationTokenSource _shutdown = new();
        private readonly object _disposalLock = new();
        private Task? _disposal;
        private TurnCancellation? _activeTurn;

        public AgentSession(IAgentBackend backend, ISessionHost host) : this(backend, host, null)
        {
        }

        public AgentSession(IAgentBackend backend, ISessionHost host, SessionBinding? binding)
        {
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _binding = binding;
            if (backend is IBackgroundActivitySource source && host is IBackgroundActivityHost activity)
            {
                source.AttachActivityHost(activity);
            }
        }

        /// <summary>True when the backend has output for a turn it started on its own and no turn is running.</summary>
        public bool HasPendingTurn => _backend is IBackgroundActivitySource { HasPendingTurn: true };

        /// <summary>The backend's live background tasks.</summary>
        public System.Collections.Generic.IReadOnlyList<BackgroundTask> BackgroundTasks =>
            (_backend as IBackgroundActivitySource)?.BackgroundTasks ?? Array.Empty<BackgroundTask>();

        public async Task<TurnFinished> RunTurnAsync(TurnRequest request, CancellationToken cancellationToken)
        {
            request.Execution.Validate();
            ThrowIfDisposing();
            using var deadline = new CancellationTokenSource();
            if (!_turnGate.Wait(0))
            {
                throw new InvalidOperationException("A turn is already running.");
            }

            var turnId = Guid.NewGuid();
            var admitted = false;
            try
            {
                ThrowIfDisposing();
                using var control = new TurnCancellation();
                Volatile.Write(ref _activeTurn, control);
                var tokens = new[] { cancellationToken, _shutdown.Token, deadline.Token, control.Stop };
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(tokens);
                var access = (_binding?.Store as BoundSessionStore)?.Access;
                if (request.ToolPolicy is { } policy && !policy.Owns(access))
                {
                    throw new SessionOwnershipException();
                }

                deadline.CancelAfter(request.Execution.Deadline);
                if (access is not null)
                {
                    await access.EnsureWritableAsync(lifetime.Token).ConfigureAwait(false);
                }

                await using var ownership = access is null ? null : new SessionOwnershipWatch(access, lifetime);
                using var execution = access is null ? null : await access.LockTurnAsync(lifetime.Token).ConfigureAwait(false);
                if (access is not null)
                {
                    await access.EnsureWritableAsync(lifetime.Token).ConfigureAwait(false);
                }

                deadline.Token.ThrowIfCancellationRequested();

                admitted = true;
                var journal = _binding is null ? null : new SessionJournal(_binding, _host, lifetime);
                var publication = new TurnPublication(_host, journal);
                var signals = (Lifetime: lifetime.Token, Force: control.Force, request.Execution.ToolDeadline);
                var sink = new TurnSink(turnId, publication, signals) { ReportFinalAnswer = request.ReportFinalAnswer };
                var started = new TurnStarted(turnId, request.Session) { IsContinuation = request.Continuation };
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

                if (request.Continuation)
                {
                    var notice = new BackendNotice(TurnStarted.ContinuationNotice, "Claude continued after background work.");
                    await sink.PublishAsync(notice, lifetime.Token).ConfigureAwait(false);
                }

                var metadata = access?.Metadata ?? _binding?.Metadata;
                var heartbeat = new TurnHeartbeat(sink, request.Execution);
                TurnFinished result;
                await using (heartbeat.ConfigureAwait(false))
                {
                    var error = request.Continuation && _backend is not IBackgroundActivitySource
                    ? "continuation_unsupported" : MissingPolicyCode(metadata, request.ToolPolicy);
                    result = error is null
                        ? await RunBackendAsync(request, sink, (lifetime.Token, deadline.Token)).ConfigureAwait(false)
                        : new TurnFinished(turnId, TurnStatus.Failed, error);
                }

                await sink.FinishAsync(result).ConfigureAwait(false);
                return result;
            }
            catch (OperationCanceledException) when (!admitted && deadline.IsCancellationRequested)
            {
                var result = new TurnFinished(turnId, TurnStatus.TimedOut, DeadlineExceeded);
                await _host.PublishAsync(result).ConfigureAwait(false);
                return result;
            }
            finally
            {
                Volatile.Write(ref _activeTurn, null);
                _turnGate.Release();
            }
        }

        public bool CancelTurn() => Volatile.Read(ref _activeTurn)?.Request(false) == true;

        public bool ForceStopTurn() => Volatile.Read(ref _activeTurn)?.Request(true) == true;

        private static string? MissingPolicyCode(SessionMetadata? metadata, SessionToolPolicy? policy)
        {
            if (metadata is null || policy is not null)
            {
                return null;
            }

            if (Codex.CodexGovernance.IsMarked(metadata))
            {
                return "codex_governed_policy_required";
            }

            return Codex.CodexBackend.HasNativeToolPolicy(metadata) ? "codex_native_policy_required" : null;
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
            (CancellationToken Lifetime, CancellationToken Deadline) cancellation)
        {
            var cancellationToken = cancellation.Lifetime;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _backend.RunTurnAsync(request, sink, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return new TurnFinished(sink.TurnId, TurnStatus.Completed);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return cancellation.Deadline.IsCancellationRequested
                    ? new TurnFinished(sink.TurnId, TurnStatus.TimedOut, DeadlineExceeded)
                    : new TurnFinished(sink.TurnId, TurnStatus.Cancelled);
            }
            catch (AgentBackendException exception)
            {
                var status = exception.Code is "openai_rate_limited" or "codex_rate_limited" or "claude_rate_limited"
                    ? TurnStatus.RateLimited : TurnStatus.Failed;
                return new TurnFinished(sink.TurnId, status, exception.Code);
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
                (_backend as IBackgroundActivitySource)?.AttachActivityHost(null);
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
