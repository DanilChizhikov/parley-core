using System;

namespace Parley.Core
{
    public sealed class AgentBackendException : Exception
    {
        public AgentBackendException(string code, string message) : base(message)
        {
            Code = code;
        }

        public string Code { get; }
    }
}
