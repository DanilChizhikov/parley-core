using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace Parley.Core
{
    public sealed class ToolRegistry
    {
        private readonly Dictionary<string, ToolDefinition> _tools = new(StringComparer.Ordinal);

        public IReadOnlyList<ToolDefinition> Tools { get; }

        public ToolRegistry(params IToolProvider[] providers)
        {
            for (var i = 0; i < providers.Length; i++)
            {
                var tools = providers[i].Tools;
                for (var j = 0; j < tools.Count; j++)
                {
                    var tool = Snapshot(tools[j]);
                    if (!_tools.TryAdd(tool.Name, tool))
                    {
                        throw new ArgumentException("Tool names must be unique.", nameof(providers));
                    }
                }
            }

            var registered = _tools.Values.ToArray();
            Tools = Array.AsReadOnly(registered);
        }

        internal bool TryFind(string name, out ToolDefinition? tool) => _tools.TryGetValue(name, out tool);

        private static ToolDefinition Snapshot(ToolDefinition tool)
        {
            var paths = tool.PathArguments.ToArray();
            var names = new HashSet<string>(paths, StringComparer.Ordinal);
            if (!IsToolName(tool.Name) || !Enum.IsDefined(typeof(ToolEffect), tool.Effect) ||
                paths.Length != names.Count || Array.Exists(paths, string.IsNullOrWhiteSpace))
            {
                throw new ArgumentException("Tool metadata is invalid.", nameof(tool));
            }

            try
            {
                ToolJson.ParseObject(tool.ParametersJson);
            }
            catch (JsonException exception)
            {
                throw new ArgumentException("A tool schema must be a valid JSON object.", nameof(tool), exception);
            }

            return tool with { PathArguments = Array.AsReadOnly(paths) };
        }

        internal static bool IsToolName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64)
            {
                return false;
            }

            for (var i = 0; i < name.Length; i++)
            {
                var character = name[i];
                if (character is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-'))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
