using Microsoft.Win32;
using Winhance.Core.Features.Common.Models;

namespace Winhance.Core.Features.Common.Interfaces
{
    public interface IWindowsRegistryService
    {
        bool CreateKey(string keyPath);

        bool SetValue(string keyPath, string valueName, object value, RegistryValueKind kind);

        object? GetValue(string keyPath, string valueName);

        bool DeleteKey(string keyPath);

        bool DeleteValue(string keyPath, string valueName);

        bool KeyExists(string keyPath);

        bool ValueExists(string keyPath, string valueName);

        bool RegistryValueExists(RegistrySetting setting);

        bool IsSettingApplied(RegistrySetting setting);

        /// <summary>
        /// Whether a toggle made of these registry settings reads as on: on when any of them reads as applied, except
        /// that a value that is on only because it is absent does not count while the same value is explicitly set to
        /// its disabled value in another of the settings (for example a machine policy that disables while the user
        /// policy is absent). When everything is absent the toggle reads as on if any setting treats absence as on.
        /// </summary>
        bool IsToggleEnabled(IReadOnlyList<RegistrySetting> settings);

        bool ApplySetting(RegistrySetting setting, bool enable, object? specificValue = null);

        Dictionary<string, object?> GetBatchValues(IEnumerable<(string keyPath, string valueName)> queries);
    }
}
