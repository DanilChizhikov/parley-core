using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    /// <summary>
    /// One live <c>claude</c> process. Reads stdout for the whole life of the process, hands messages to the open
    /// turn, keeps output the CLI produces on its own until a continuation turn takes it, and tracks background tasks.
    /// </summary>
    internal sealed class ClaudeConversation : IAsyncDisposable
    {
        private readonly ClaudeTransport _transport;
        private readonly object _gate = new object();
        private readonly Queue<JObject> _backlog = new Queue<JObject>();
        private readonly Dictionary<string, TaskCompletionSource<JObject>> _requests =
            new Dictionary<string, TaskCompletionSource<JObject>>(StringComparer.Ordinal);
        private readonly ClaudeBackgroundTasks _tasks = new ClaudeBackgroundTasks();
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private Task _pump = Task.CompletedTask;
        private ClaudeRoute? _route;
        private Exception? _fault;
        private IBackgroundActivityHost? _host;

        internal ClaudeConversation(ClaudeTransport transport)
        {
            _transport = transport;
        }

        internal ClaudeTransport Transport => _transport;

        /// <summary>The tool binding used to answer MCP setup requests that arrive outside a turn.</summary>
        internal SdkMcpBridge.Binding? IdleBinding { get; set; }

        internal bool IsAlive
        {
            get
            {
                lock (_gate)
                {
                    return _fault is null && !_stop.IsCancellationRequested;
                }
            }
        }

        internal bool HasPendingTurn
        {
            get
            {
                lock (_gate)
                {
                    return _route is null && _backlog.Count > 0;
                }
            }
        }

        internal IReadOnlyList<BackgroundTask> BackgroundTasks
        {
            get
            {
                lock (_gate)
                {
                    return _tasks.Live;
                }
            }
        }

        internal IBackgroundActivityHost? Host
        {
            set
            {
                bool pending;
                lock (_gate)
                {
                    _host = value;
                    pending = _route is null && _backlog.Count > 0;
                }

                if (pending)
                {
                    value?.OnBackgroundTurnPending();
                }
            }
        }

        internal void Start() => _pump = Task.Run(PumpAsync);

        /// <summary>Sends a control request and waits for the CLI's matching response.</summary>
        internal async Task<JObject> RequestAsync(JObject body, CancellationToken token)
        {
            var id = Guid.NewGuid().ToString("N");
            var reply = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_fault is { } fault)
                {
                    throw fault;
                }

                _requests[id] = reply;
            }

            try
            {
                using var registration = token.Register(() => reply.TrySetCanceled(token));
                await _transport.WriteAsync(ClaudeWire.Request(id, body), token).ConfigureAwait(false);
                return await reply.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _requests.Remove(id);
                }
            }
        }

        /// <summary>Starts delivering messages to a new turn. A continuation turn first receives the backlog.</summary>
        internal ClaudeRoute OpenRoute(bool continuation)
        {
            var route = new ClaudeRoute(continuation);
            lock (_gate)
            {
                if (_fault is { } fault)
                {
                    throw fault;
                }

                if (_route is not null)
                {
                    throw new InvalidOperationException("A Claude turn is already open.");
                }

                // A user turn also takes the backlog: the CLI is already answering and will fold the prompt in.
                while (_backlog.Count > 0)
                {
                    route.Post(_backlog.Dequeue());
                }

                _route = route;
            }

            return route;
        }

        internal void CloseRoute(ClaudeRoute route)
        {
            IBackgroundActivityHost? host = null;
            var unanswered = new List<JObject>();
            lock (_gate)
            {
                if (_route != route)
                {
                    return;
                }

                _route = null;

                // Messages that arrived after the turn's last one belong to what the CLI does next.
                foreach (var message in route.TakeRemaining())
                {
                    if (_backlog.Count > 0 || StartsTurn(message))
                    {
                        _backlog.Enqueue(message);
                    }
                    else if ((string?)message["type"] == "control_request")
                    {
                        unanswered.Add(message);
                    }
                }

                if (_backlog.Count > 0)
                {
                    host = _host;
                }
            }

            for (var index = 0; index < unanswered.Count; index++)
            {
                _ = AnswerIdleAsync(unanswered[index]);
            }

            host?.OnBackgroundTurnPending();
        }

        private async Task PumpAsync()
        {
            try
            {
                while (true)
                {
                    var message = await _transport.ReadAsync(_stop.Token).ConfigureAwait(false);
                    Dispatch(message);
                }
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        private void Dispatch(JObject message)
        {
            var type = (string?)message["type"];
            if (type == "control_response")
            {
                Complete(message);
                return;
            }

            if (ClaudeBackgroundTasks.IsTaskMessage(message))
            {
                Track(message);
                return;
            }

            var pending = false;
            IBackgroundActivityHost? host;
            lock (_gate)
            {
                host = _host;
                if (_route is { } route)
                {
                    route.Post(message);
                    return;
                }

                if (_backlog.Count > 0)
                {
                    _backlog.Enqueue(message);
                    return;
                }

                if (StartsTurn(message))
                {
                    _backlog.Enqueue(message);
                    pending = true;
                }
            }

            if (pending)
            {
                host?.OnBackgroundTurnPending();
            }
            else if (type == "control_request")
            {
                _ = AnswerIdleAsync(message);
            }
        }

        /// <summary>Whether a message that arrives with no open turn means the CLI started a turn on its own.</summary>
        private static bool StartsTurn(JObject message)
        {
            switch ((string?)message["type"])
            {
                case "control_request":
                    var request = message["request"] as JObject;
                    return (string?)request?["subtype"] switch
                    {
                        "can_use_tool" => true,
                        "mcp_message" => (string?)request?["message"]?["method"] == "tools/call",
                        _ => false
                    };
                // system/init and a bare result alone are not a turn: after a subagent hands back, the CLI runs an
                // empty notification turn (init + empty result) that would otherwise show as an empty reply.
                case "assistant" or "stream_event":
                    return message["parent_tool_use_id"]?.Type is null or JTokenType.Null;
                case "user":
                    return message["parent_tool_use_id"]?.Type is null or JTokenType.Null && message["isReplay"]?.Type != JTokenType.Boolean;
                default:
                    return false;
            }
        }

        private async Task AnswerIdleAsync(JObject message)
        {
            if ((string?)message["request_id"] is not { } id)
            {
                return;
            }

            try
            {
                var reply = IdleBinding is { } binding
                    ? await SdkMcpBridge.InitializeAsync(message, binding, _stop.Token).ConfigureAwait(false)
                    : null;
                await _transport.WriteAsync(reply ?? ClaudeWire.Error(id), _stop.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        private void Complete(JObject message)
        {
            if (message["response"] is not JObject response || (string?)response["request_id"] is not { } id)
            {
                return;
            }

            TaskCompletionSource<JObject>? reply;
            lock (_gate)
            {
                _requests.TryGetValue(id, out reply);
            }

            reply?.TrySetResult(response);
        }

        private void Track(JObject message)
        {
            IBackgroundActivityHost? host;
            IReadOnlyList<BackgroundTask>? live = null;
            BackgroundTask? finished;
            lock (_gate)
            {
                host = _host;
                var (changed, ended) = _tasks.Apply(message);
                finished = ended;
                if (changed)
                {
                    live = _tasks.Live;
                }
            }

            if (finished is not null)
            {
                host?.OnBackgroundTaskFinished(finished);
            }

            if (live is not null)
            {
                host?.OnBackgroundTasksChanged(live);
            }
        }

        private void Fail(Exception error)
        {
            List<TaskCompletionSource<JObject>> requests;
            ClaudeRoute? route;
            IBackgroundActivityHost? host;
            bool hadTasks;
            lock (_gate)
            {
                _fault ??= error is OperationCanceledException && _stop.IsCancellationRequested
                    ? new ObjectDisposedException(nameof(ClaudeConversation)) : error;
                requests = new List<TaskCompletionSource<JObject>>(_requests.Values);
                route = _route;
                host = _host;
                hadTasks = _tasks.Clear();
                _backlog.Clear();
            }

            for (var i = 0; i < requests.Count; i++)
            {
                requests[i].TrySetException(_fault);
            }

            route?.Fail(_fault);
            if (hadTasks)
            {
                host?.OnBackgroundTasksChanged(Array.Empty<BackgroundTask>());
            }
        }

        public async ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                _host = null;
            }

            _stop.Cancel();
            await _transport.DisposeAsync().ConfigureAwait(false);
            try
            {
                await _pump.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            _stop.Dispose();
        }
    }
}
