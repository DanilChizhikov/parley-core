using System;

namespace Parley.Core
{
    public sealed class AgentBackendException : Exception
    {
        public string Code { get; }

        public AgentBackendException(string code, string message) : base(message)
        {
            Code = code;
        }
    }
}
