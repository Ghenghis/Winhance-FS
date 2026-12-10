using Winhance.Core.Features.Common.Models;

namespace Winhance.Core.Features.Common.Interfaces
{
    public interface ICommandService
    {
        /// <summary>
        /// Runs <paramref name="command"/> through cmd.exe. The run is stopped (together with the programs it started)
        /// and reported as a failure when it exceeds <paramref name="timeout"/>: <c>null</c> selects the default limit of
        /// ten minutes, and a zero or negative value disables the limit. Cancellation stops it the same way and throws
        /// <see cref="OperationCanceledException"/>.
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
