using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    /// <summary>Tracks background tasks from the CLI's <c>system/task_*</c> and <c>background_tasks_changed</c> messages.</summary>
    internal sealed class ClaudeBackgroundTasks
    {
        private readonly Dictionary<string, BackgroundTask> _known = new Dictionary<string, BackgroundTask>(StringComparer.Ordinal);
        private readonly List<string> _live = new List<string>();

        // A task resumed with SendMessage runs again under a new run id and a new tool call; the tool call is
        // only reported by task_started, so it is looked up by run to avoid reusing the previous run's call.
        private readonly Dictionary<string, string> _runTools = new Dictionary<string, string>(StringComparer.Ordinal);

        internal IReadOnlyList<BackgroundTask> Live
        {
            get
            {
                var tasks = new List<BackgroundTask>(_live.Count);
                for (var i = 0; i < _live.Count; i++)
                {
                    if (_known.TryGetValue(_live[i], out var task))
                    {
                        tasks.Add(task);
                    }
                }

                return tasks;
            }
        }

        internal static bool IsTaskMessage(JObject message) =>
            (string?)message["type"] == "system" && (string?)message["subtype"] is
                "task_started" or "task_progress" or "task_updated" or "task_notification" or "background_tasks_changed";

        /// <summary>Applies one message. Returns whether the live set changed and the task that ended, if any.</summary>
        internal (bool Changed, BackgroundTask? Finished) Apply(JObject message)
        {
            var id = (string?)message["task_id"];
            switch ((string?)message["subtype"])
            {
                case "task_started" when id is not null:
                    _known.TryGetValue(id, out var before);
                    if ((string?)message["run_id"] is { } run && (string?)message["tool_use_id"] is { } tool)
                    {
                        _runTools[run] = tool;
                    }

                    var started = Read(id, message);
                    _known[id] = started;
                    var added = Add(id);
                    return (added || before?.ToolUseId != started.ToolUseId, null);
                case "task_progress" when id is not null && _known.TryGetValue(id, out var running):
                    _known[id] = running with
                    {
                        Activity = (string?)message["description"] ?? running.Activity,
                        ToolUses = (int?)message["usage"]?["tool_uses"] ?? running.ToolUses
                    };
                    return (_live.Contains(id), null);
                case "task_notification" when id is not null:
                    var known = _known.TryGetValue(id, out var task) ? task : Read(id, message);
                    var finished = known with
                    {
                        ToolUseId = (string?)message["tool_use_id"] ?? known.ToolUseId,
                        Status = (string?)message["status"] ?? "completed",
                        Summary = (string?)message["summary"],
                        ToolUses = (int?)message["usage"]?["tool_uses"] ?? known.ToolUses
                    };
                    _known[id] = finished with { Status = null, Summary = null };
                    return (_live.Remove(id), finished);
                case "background_tasks_changed":
                    return (Replace(message), null);
                default:
                    return (false, null);
            }
        }

        internal bool Clear()
        {
            var changed = _live.Count > 0;
            _live.Clear();
            return changed;
        }

        private bool Replace(JObject message)
        {
            var next = new List<string>();
            var retargeted = false;
            if (message["tasks"] is JArray tasks)
            {
                foreach (var item in tasks)
                {
                    if (item is JObject entry && (string?)entry["task_id"] is { } id)
                    {
                        var refreshed = Read(id, entry);
                        if (_known.TryGetValue(id, out var old))
                        {
                            var same = old.ToolUseId == refreshed.ToolUseId;
                            retargeted |= !same;
                            refreshed = refreshed with
                            {
                                Activity = same ? old.Activity : null,
                                ToolUses = same ? old.ToolUses : null,
                                StartedAt = same ? old.StartedAt : refreshed.StartedAt
                            };
                        }

                        _known[id] = refreshed;
                        next.Add(id);
                    }
                }
            }

            if (message["waiting_task_ids"] is JArray waiting)
            {
                foreach (var item in waiting)
                {
                    if (item.Type == JTokenType.String && (string?)item is { } id && !next.Contains(id) && _known.ContainsKey(id))
                    {
                        next.Add(id);
                    }
                }
            }

            var changed = retargeted || next.Count != _live.Count;
            for (var i = 0; !changed && i < next.Count; i++)
            {
                changed = next[i] != _live[i];
            }

            _live.Clear();
            _live.AddRange(next);
            return changed;
        }

        private bool Add(string id)
        {
            if (_live.Contains(id))
            {
                return false;
            }

            _live.Add(id);
            return true;
        }

        private BackgroundTask Read(string id, JObject message)
        {
            var kind = (string?)message["task_type"] ?? "task";
            var description = (string?)message["description"] ?? string.Empty;
            _known.TryGetValue(id, out var previous);
            DateTimeOffset? started = null;
            if (message["start_time"]?.Type == JTokenType.Integer)
            {
                started = DateTimeOffset.FromUnixTimeMilliseconds((long)message["start_time"]!);
            }

            var run = (string?)message["run_id"];
            var tool = (string?)message["tool_use_id"] ??
                (run is null ? previous?.ToolUseId : _runTools.TryGetValue(run, out var known) ? known : null);
            return new BackgroundTask(id, kind, description)
            {
                ToolUseId = tool,
                ParentTaskId = (string?)message["parent_task_id"] ?? previous?.ParentTaskId,
                StartedAt = started ?? previous?.StartedAt ?? DateTimeOffset.UtcNow
            };
        }
    }
}
