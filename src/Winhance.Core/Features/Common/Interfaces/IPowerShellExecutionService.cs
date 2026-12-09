using System;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Models;

namespace Winhance.Core.Features.Common.Interfaces
{
    /// <summary>
    /// Runs hidden PowerShell. Every run has a wall-clock limit (<c>timeout</c>, default two hours): a run that
    /// exceeds it has its process tree killed and throws <see cref="TimeoutException"/>. Cancellation kills the
    /// process tree and throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public interface IPowerShellExecutionService
    {
        Task<string> ExecuteScriptAsync(
            string script,
            IProgress<TaskProgressDetail>? progress = null,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null);

        Task<bool> ExecuteScriptVisibleAsync(
            string script,
            string windowTitle = "Winhance PowerShell Task");

        Task<string> ExecuteScriptFileAsync(
            string scriptPath,
            string arguments = "",
            IProgress<TaskProgressDetail>? progress = null,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null);

        Task<string> ExecuteScriptFileWithProgressAsync(
            string scriptPath,
            string arguments = "",
            IProgress<TaskProgressDetail>? progress = null,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null);

        Task<string> ExecuteScriptFromContentAsync(
            string scriptContent,
            IProgress<TaskProgressDetail>? progress = null,
            CancellationToken cancellationToken = default,
            TimeSpan? timeout = null);
    }
}
