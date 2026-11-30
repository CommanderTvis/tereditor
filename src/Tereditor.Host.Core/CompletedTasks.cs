namespace Tereditor.Host.Core;

internal static class CompletedTasks
{
    /// <summary>The result of a task that has already ended. It throws instead of blocking, so a caller whose guard is wrong fails at once.</summary>
    internal static T CompletedResult<T>(this Task<T> task) => task.IsCompleted
#pragma warning disable RS0030 // The one read of a completed task's result: the condition above rules out a wait.
        ? task.Result
#pragma warning restore RS0030
        : throw new InvalidOperationException("The task has not completed.");
}