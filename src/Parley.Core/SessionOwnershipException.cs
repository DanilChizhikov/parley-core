using System;

namespace Parley.Core
{
    public sealed class SessionOwnershipException : InvalidOperationException
    {
        internal SessionOwnershipException()
            : base("The session no longer has write ownership.")
        {
        }
    }
}
