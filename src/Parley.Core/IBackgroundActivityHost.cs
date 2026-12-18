using System.Collections.Generic;

namespace Parley.Core
{
    /// <summary>
    /// Optional interface for an <see cref="ISessionHost"/> that follows work a backend does between turns.
    /// Callbacks arrive on a background thread and must not block.
    /// </summary>
    public interface IBackgroundActivityHost
    {
        /// <summary>
        /// The backend started producing a turn on its own, for example after a background task finished.
        /// Run a turn with <see cref="TurnRequest.Continuation"/> set to receive it.
        /// </summary>
        void OnBackgroundTurnPending();

        /// <summary>The set of live background tasks changed.</summary>
        void OnBackgroundTasksChanged(IReadOnlyList<BackgroundTask> tasks);

        /// <summary>A background task ended. <see cref="BackgroundTask.Status"/> and <see cref="BackgroundTask.Summary"/> are set.</summary>
        void OnBackgroundTaskFinished(BackgroundTask task);
    }
}
