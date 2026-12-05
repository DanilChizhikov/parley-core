using System;

namespace Parley.Core
{
    public sealed class AgentBackendException : Exception
    {
        public string Code { get; }

        internal bool IsTransient { get; init; }

        public AgentBackendException(string code, string message) : base(message)
        {
            Code = code;
        }
    }
}
