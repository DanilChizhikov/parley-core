using System;

namespace Parley.Core
{
    public sealed class SessionPersistenceException : Exception
    {
        public SessionPersistenceException(Exception innerException)
            : base("Could not persist the session transcript.", innerException)
        {
        }
    }
}
