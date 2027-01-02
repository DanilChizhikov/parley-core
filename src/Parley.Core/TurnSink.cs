using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    internal sealed class TurnSink : IAgentSink, ITurnControlSignals
    {
        private readonly TurnPublication _publication;
        private readonly CancellationToken _turnCancellation;
        private readonly SemaphoreSlim _eventGate = new(1);
        private FinalAnswerCompleted? _finalAnswer;
        private bool _finished;
        private bool _stalled;
        private readonly Stopwatch _silence = Stopwatch.StartNew();

        public Guid TurnId { get; }

        public CancellationToken ForceStop { get; }

        internal TimeSpan ToolDeadline { get; }

        public CancellationToken PauseRequested => CancellationToken.None;

        internal bool ReportFinalAnswer { get; init; }

        internal bool IsPersistent => _publication.Journal is not null;

        public TurnSink(Guid turnId, TurnPublication publication, (CancellationToken Lifetime, CancellationToken Force, TimeSpan ToolDeadline) signals)
        {
            TurnId = turnId;
            _publication = publication;
            _turnCancellation = signals.Lifetime;
            ForceStop = signals.Force;
            ToolDeadline = signals.ToolDeadline;
        }

        public async ValueTask PublishAsync(BackendEvent message, CancellationToken cancellationToken)
        {
            await _eventGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureActive();
                if (message is FinalAnswerCompleted answer)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ReportFinalAnswer)
                    {
                        _finalAnswer = answer;
                    }
                    return;
                }

                await RecordActivityAsync().ConfigureAwait(false);
                var received = new BackendEventReceived(TurnId, message);
                await _publication.PublishAsync(received).ConfigureAwait(false);
            }
            finally
            {
                _eventGate.Release();
            }
        }

        public async ValueTask<ApprovalDecision> RequestApprovalAsync(
            ToolCall call,
            CancellationToken cancellationToken)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_turnCancellation, cancellationToken);
            var token = lifetime.Token;
            await _eventGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                EnsureActive();
                await RecordActivityAsync().ConfigureAwait(false);
                var requested = new ApprovalRequested(TurnId, call);
                await _publication.PublishAsync(requested).ConfigureAwait(false);

                var outcome = ApprovalOutcome.Failed;
                ApprovalDecision? accepted = null;
                try
                {
                    token.ThrowIfCancellationRequested();
                    var request = new ApprovalRequest(TurnId, call);
                    var response = _publication.Host.RequestApprovalAsync(request, token);
                    var decision = await AwaitDecisionAsync(response, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    outcome = decision.Allowed ? ApprovalOutcome.Allowed : ApprovalOutcome.Denied;
                    accepted = decision;
                    return decision;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    outcome = ApprovalOutcome.Cancelled;
                    throw;
                }
                finally
                {
                    var settled = new ApprovalSettled(TurnId, call.Id, outcome);
                    await _publication.PublishAsync(settled, accepted).ConfigureAwait(false);
                    _silence.Restart();
                }
            }
            finally
            {
                _eventGate.Release();
            }
        }

        public async ValueTask FinishAsync(TurnFinished result)
        {
            await _eventGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _finished = true;
                var answer = _finalAnswer;
                _finalAnswer = null;
                if (result.Status == TurnStatus.Completed && answer is not null)
                {
                    var completed = new BackendEventReceived(TurnId, answer);
                    await _publication.PublishAsync(completed).ConfigureAwait(false);
                }

                await _publication.PublishAsync(result).ConfigureAwait(false);
            }
            finally
            {
                _eventGate.Release();
            }
        }

        internal async ValueTask CommitBackendSessionAsync(BackendSessionStarted started, CancellationToken cancellationToken)
        {
            await _eventGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureActive();
                await RecordActivityAsync().ConfigureAwait(false);
                await _publication.Journal!.CommitBackendSessionAsync(started, TurnId).ConfigureAwait(false);
            }
            finally
            {
                _eventGate.Release();
            }
        }

        internal IAsyncEnumerable<SessionHistoryEntry> ReadHistoryAsync(CancellationToken cancellationToken) =>
            _publication.Journal!.ReadHistoryAsync(cancellationToken);

        internal async ValueTask CommitOpenAiRoundAsync(string messages, string? planResponse, CancellationToken cancellationToken)
        {
            await _eventGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureActive();
                await _publication.Journal!.CommitOpenAiRoundAsync(TurnId, messages, planResponse).ConfigureAwait(false);
            }
            finally
            {
                _eventGate.Release();
            }
        }

        public async ValueTask ReportHeartbeatAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_eventGate.Wait(0))
            {
                return;
            }

            try
            {
                EnsureActive();
                await RecordActivityAsync().ConfigureAwait(false);
            }
            finally
            {
                _eventGate.Release();
            }
        }

        internal async ValueTask CheckLivenessAsync(TimeSpan stallAfter)
        {
            if (!_eventGate.Wait(0))
            {
                return;
            }

            try
            {
                if (!_finished && !_turnCancellation.IsCancellationRequested && !_stalled && _silence.Elapsed >= stallAfter)
                {
                    _stalled = true;
                    var changed = new TurnLivenessChanged(TurnId, TurnLiveness.Stalled);
                    await _publication.PublishAsync(changed).ConfigureAwait(false);
                }
            }
            finally
            {
                _eventGate.Release();
            }
        }

        private async ValueTask RecordActivityAsync()
        {
            _silence.Restart();
            if (_stalled)
            {
                _stalled = false;
                var changed = new TurnLivenessChanged(TurnId, TurnLiveness.Running);
                await _publication.PublishAsync(changed).ConfigureAwait(false);
            }
        }

        private void EnsureActive()
        {
            if (_finished)
            {
                throw new InvalidOperationException("The turn has already finished.");
            }

            _turnCancellation.ThrowIfCancellationRequested();
        }

        private static async Task<ApprovalDecision> AwaitDecisionAsync(
            ValueTask<ApprovalDecision> response,
            CancellationToken cancellationToken)
        {
            if (response.IsCompleted)
            {
                return await response.ConfigureAwait(false);
            }

            var decision = response.AsTask();
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => cancelled.TrySetResult(true));
            var completed = await Task.WhenAny(decision, cancelled.Task).ConfigureAwait(false);
            if (completed == decision)
            {
                return await decision.ConfigureAwait(false);
            }

            _ = decision.ContinueWith(
                task => { _ = task.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw new OperationCanceledException(cancellationToken);
        }
    }
}
