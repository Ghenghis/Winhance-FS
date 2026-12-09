using Winhance.Core.Features.Common.Models;

namespace Winhance.Core.Features.Common.Interfaces
{
    public interface ICommandService
    {
        /// <summary>
        /// Runs <paramref name="command"/> through cmd.exe. The run is stopped (whole process tree killed) and reported as a
        /// failure when it exceeds <paramref name="timeout"/> (default: the implementation's limit, ten minutes).
        /// Cancellation kills the process tree and throws <see cref="OperationCanceledException"/>.
        /// </summary>
        Task<(bool Success, string Output, string Error)> ExecuteCommandAsync(
            string command,
            bool requiresElevation = true,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default);

        Task<(bool Success, string Message)> ApplyCommandSettingsAsync(IEnumerable<CommandSetting> settings, bool isEnabled);

        Task<bool> IsCommandSettingEnabledAsync(CommandSetting setting);
    }
}
