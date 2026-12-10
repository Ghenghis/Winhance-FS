using System;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Models;

namespace Winhance.Core.Features.Common.Interfaces
{
    /// <summary>
    /// Runs hidden PowerShell with a wall-clock limit set by each method's <c>timeout</c>: <c>null</c> selects the
    /// default limit of two hours, and a zero or negative value disables the limit. A run that exceeds its limit is
    /// stopped together with the programs it started and throws <see cref="TimeoutException"/>. Cancellation stops it
    /// the same way and throws <see cref="OperationCanceledException"/>.
    /// (<see cref="ExecuteScriptVisibleAsync"/> opens a visible window and is not limited or waited for.)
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
