using System;

namespace Parley.Core
{
    public sealed class TransientToolException : Exception
    {
        public TransientToolException(string message) : base(message)
        {
        }
    }
}
