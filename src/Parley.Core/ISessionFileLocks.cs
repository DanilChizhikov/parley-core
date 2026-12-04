using System;

namespace Parley.Core
{
    public interface ISessionFileLocks
    {
        IDisposable? TryAcquire(string path);
    }
}
