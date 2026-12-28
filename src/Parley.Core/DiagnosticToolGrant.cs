using System;
using System.Collections.Generic;

namespace Parley.Core
{
    public sealed class DiagnosticToolGrant
    {
        private readonly SessionAccess _session;
        private readonly ToolRegistry _registry;
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private volatile bool _revoked;

        public DiagnosticToolGrant(SessionAccess session, ToolRegistry registry, params string[] toolNames)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            if (toolNames is null)
            {
                throw new ArgumentNullException(nameof(toolNames));
            }

            foreach (var name in toolNames)
            {
                if (name is null || !registry.TryFind(name, out var tool) || tool?.Effect != ToolEffect.Diagnostic)
                {
                    throw new ArgumentException("Only registered diagnostic tools may be granted.", nameof(toolNames));
                }

                _names.Add(name);
            }
        }

        public void Revoke() => _revoked = true;

        public bool Allows(string name) => !_revoked && _session.IsWritable && _names.Contains(name);

        internal bool Allows(SessionAccess session, ToolRegistry registry, string name) =>
            ReferenceEquals(_session, session) && ReferenceEquals(_registry, registry) && Allows(name);
    }
}
