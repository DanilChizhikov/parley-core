using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core
{
    internal sealed class SessionJournal
    {
        private readonly SessionBinding _binding;
        private readonly ISessionHost _host;
        private readonly CancellationTokenSource _turnLifetime;
        private ExceptionDispatchInfo? _failure;
        private bool _promptPending;

        public SessionJournal(SessionBinding binding, ISessionHost host, CancellationTokenSource turnLifetime)
        {
            _binding = binding;
            _host = host;
            _turnLifetime = turnLifetime;
        }

        public ValueTask StartAsync(TurnStarted started, TurnRequest request)
        {
            if (request.Session.Id != _binding.Metadata.Id ||
                request.Session.WorkingDirectory != _binding.Metadata.WorkingDirectory)
            {
                throw new ArgumentException("The turn context does not match the stored session.", nameof(request));
            }

            _promptPending = !request.Continuation && request.Input != null;
            var record = new SessionRecord("turn_started", started.TurnId)
            {
                Prompt = request.Continuation ? string.Empty : request.Prompt,
                Code = _promptPending ? TurnInput.PendingNotice : null,
                ImageCount = !request.Continuation && request.Images.Count > 0 ? request.Images.Count : null,
                Mode = request.Mode.ToString()
            };
            return PublishAsync(started, record);
        }

        public async ValueTask PublishAsync(SessionEvent message, ApprovalDecision? decision = null)
        {
            ThrowIfFailed();
            if (_promptPending)
            {
                if (message is BackendEventReceived { Event: ReasoningDelta })
                {
                    var acceptance = new SessionRecord("notice", message.TurnId) { Code = TurnInput.AcceptedNotice, Text = string.Empty };
                    await AppendAsync(acceptance).ConfigureAwait(false);
                    _promptPending = false;
                }
                else if (message is ApprovalRequested or TurnFinished ||
                    message is BackendEventReceived { Event: TextDelta or ToolStarted or
                        BackendNotice { Code: TurnInput.AcceptedNotice or TurnInput.Notice } })
                {
                    _promptPending = false;
                }
            }

            if (message is TurnFinished { Status: TurnStatus.Failed or TurnStatus.RateLimited or TurnStatus.TimedOut } failed)
            {
                var error = new SessionRecord("error", failed.TurnId) { Code = failed.ErrorCode ?? "backend_failure" };
                await AppendAsync(error).ConfigureAwait(false);
            }

            var record = Map(message, decision);
            await PublishAsync(message, record).ConfigureAwait(false);
        }

        public ValueTask CommitBackendSessionAsync(BackendSessionStarted started, Guid turnId)
        {
            ThrowIfFailed();
            var committed = started with { IsPending = false };
            var record = BackendSession(committed, turnId);
            return AppendAsync(record);
        }

        internal IAsyncEnumerable<SessionHistoryEntry> ReadHistoryAsync(CancellationToken cancellationToken) =>
            _binding.Store.ReadHistoryAsync(_binding.Metadata.Id, cancellationToken: cancellationToken);

        internal ValueTask CommitOpenAiRoundAsync(Guid turnId, string messages, string? planResponse)
        {
            ThrowIfFailed();
            var record = new SessionRecord("openai_round", turnId)
            {
                Result = messages,
                Code = planResponse is null ? null : PlanModeResponseReported.JournalCode,
                Text = planResponse
            };
            return AppendAsync(record);
        }

        private async ValueTask PublishAsync(SessionEvent message, SessionRecord? record)
        {
            if (record is not null)
            {
                await AppendAsync(record).ConfigureAwait(false);
            }

            await _host.PublishAsync(message).ConfigureAwait(false);
        }

        private async ValueTask AppendAsync(SessionRecord record)
        {
            try
            {
                await _binding.Store.AppendAsync(_binding.Metadata.Id, record, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                var failure = error as SessionPersistenceException ?? new SessionPersistenceException(error);
                _failure = ExceptionDispatchInfo.Capture(failure);
                AbortTurn();
                throw failure;
            }
        }

        private void AbortTurn()
        {
            try
            {
                _turnLifetime.Cancel();
            }
            catch (AggregateException)
            {
            }
        }

        private void ThrowIfFailed() => _failure?.Throw();

        private static SessionRecord? Map(SessionEvent message, ApprovalDecision? decision)
        {
            var turn = message.TurnId;
            return message switch
            {
                BackendEventReceived { Event: TextDelta value } =>
                    new SessionRecord("text", turn) { Text = value.Text },
                BackendEventReceived { Event: ToolStarted value } => Tool("tool_started", turn, value.Call),
                BackendEventReceived { Event: ToolInputDelta value } =>
                    new SessionRecord("tool_input", turn) { CallId = value.CallId, ArgumentsJson = value.PartialJson },
                BackendEventReceived { Event: ToolInputSnapshot value } =>
                    new SessionRecord("tool_input", turn) { CallId = value.CallId, ArgumentsJson = string.Empty, UpdatedArgumentsJson = value.ArgumentsJson },
                BackendEventReceived { Event: ToolCompleted value } =>
                    new SessionRecord("tool_completed", turn) { CallId = value.CallId, Result = value.Result, IsError = value.IsError, Text = value.StructuredResultJson },
                BackendEventReceived { Event: BackendSessionStarted value } =>
                    BackendSession(value, turn),
                BackendEventReceived { Event: BackendNotice value } =>
                    new SessionRecord("notice", turn) { Code = value.Code, Text = value.Message },
                BackendEventReceived { Event: UsageReported value } =>
                    new SessionRecord("usage", turn) { InputTokens = value.InputTokens, OutputTokens = value.OutputTokens },
                ApprovalRequested value => Tool("approval_requested", turn, value.Call),
                ApprovalSettled value => new SessionRecord("approval_settled", turn)
                {
                    CallId = value.CallId,
                    Status = value.Outcome.ToString(),
                    UpdatedArgumentsJson = decision?.UpdatedArgumentsJson,
                    Text = decision?.Message
                },
                TurnFinished value => new SessionRecord("turn_finished", turn) { Status = value.Status.ToString() },
                _ => null
            };
        }

        private static SessionRecord BackendSession(BackendSessionStarted started, Guid turnId)
        {
            var kind = started.IsPending ? "backend_session_pending" : "backend_session_started";
            return new SessionRecord(kind, turnId)
            {
                BackendSessionId = started.BackendSessionId,
                GovernedSnapshot = started.GovernedSnapshot
            };
        }

        private static SessionRecord Tool(string kind, Guid turn, ToolCall call) =>
            new(kind, turn) { CallId = call.Id, Tool = call.Name, ArgumentsJson = call.ArgumentsJson };
    }
}
