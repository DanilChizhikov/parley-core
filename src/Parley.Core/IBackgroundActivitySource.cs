using System.Collections.Generic;

namespace Parley.Core
{
    /// <summary>Implemented by backends whose process keeps working between turns.</summary>
    public interface IBackgroundActivitySource
    {
        /// <summary>Receives background activity. Pass null to detach.</summary>
        void AttachActivityHost(IBackgroundActivityHost? host);

        /// <summary>True when the backend has output for a turn it started on its own and no turn is running.</summary>
        bool HasPendingTurn { get; }

        /// <summary>The live background tasks.</summary>
        IReadOnlyList<BackgroundTask> BackgroundTasks { get; }
    }
}
