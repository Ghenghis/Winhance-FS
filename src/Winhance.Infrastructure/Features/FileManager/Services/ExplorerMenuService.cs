using System;
using System.Linq;
using System.Security;
using Microsoft.Win32;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Core.Features.FileManager.Models;

namespace Winhance.Infrastructure.Features.FileManager.Services
{
    /// <summary>The <c>Software\Classes</c> keys of one registry hive (a fake in tests).</summary>
    public interface IClassesKeys
    {
        /// <summary>Whether <c>Software\Classes\{subkey}</c> exists.</summary>
        bool Exists(string subkey);

        /// <summary>Writes a string value (null name = the default value), creating the key.</summary>
        void SetString(string subkey, string? name, string value);

        /// <summary>Deletes the key and everything under it; nothing when it is not there.</summary>
        void DeleteTree(string subkey);
    }

    /// <summary><see cref="IClassesKeys"/> of a real hive (HKCU, or HKLM in its 64-bit view).</summary>
    public sealed class RegistryClassesKeys : IClassesKeys
    {
        private const string Classes = @"Software\Classes\";
        private readonly RegistryKey _root;

        /// <summary>Initializes a new instance of the <see cref="RegistryClassesKeys"/> class.</summary>
        public RegistryClassesKeys(RegistryKey root) => _root = root;

        /// <summary>Gets the current user's keys.</summary>
        public static RegistryClassesKeys CurrentUser() => new(Registry.CurrentUser);

        /// <summary>Gets the machine's keys (where the setup writes), in the 64-bit view on 64-bit Windows.</summary>
        public static RegistryClassesKeys LocalMachine() => new(RegistryKey.OpenBaseKey(
            RegistryHive.LocalMachine,
            Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default));

        /// <inheritdoc />
        public bool Exists(string subkey)
        {
            using var key = _root.OpenSubKey(Classes + subkey);
            return key != null;
        }

        /// <inheritdoc />
        public void SetString(string subkey, string? name, string value)
        {
            using var key = _root.CreateSubKey(Classes + subkey, writable: true);
            key.SetValue(name ?? string.Empty, value, RegistryValueKind.String);
        }

        /// <inheritdoc />
        public void DeleteTree(string subkey) => _root.DeleteSubKeyTree(Classes + subkey, throwOnMissingSubKey: false);
    }

    /// <summary>
    /// Explorer's classic right-click menu entries (plan D7): the same keys the setup writes for every user
    /// (HKLM, see <c>extras/explorer/ExplorerMenu.iss</c>), written for the current user by a portable copy from
    /// Settings. Each entry runs <c>Winhance.exe --open "%V"</c> (or <c>--search-inside</c>, <c>--what-changed</c>).
    /// </summary>
    public sealed class ExplorerMenuService : IExplorerMenuService
    {
        private readonly IClassesKeys _user;
        private readonly IClassesKeys _machine;

        /// <summary>Initializes a new instance of the <see cref="ExplorerMenuService"/> class on the real registry.</summary>
        public ExplorerMenuService()
            : this(RegistryClassesKeys.CurrentUser(), RegistryClassesKeys.LocalMachine())
        {
        }

        /// <summary>Initializes a new instance of the <see cref="ExplorerMenuService"/> class (tests: fakes).</summary>
        public ExplorerMenuService(IClassesKeys currentUser, IClassesKeys machine)
        {
            _user = currentUser;
            _machine = machine;
        }

        /// <inheritdoc />
        public ExplorerMenuState State
        {
            get
            {
                var probe = CommandKey(ExplorerMenuEntry.All[0]);
                if (Safe(() => _machine.Exists(probe)))
                {
                    return ExplorerMenuState.AddedBySetup;
                }

                return Safe(() => _user.Exists(probe)) ? ExplorerMenuState.AddedForThisUser : ExplorerMenuState.NotAdded;
            }
        }

        /// <inheritdoc />
        public bool AddForCurrentUser(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return false;
            }

            try
            {
                foreach (var entry in ExplorerMenuEntry.All)
                {
                    var verb = VerbKey(entry);
                    _user.SetString(verb, "MUIVerb", entry.Title);
                    _user.SetString(verb, "Icon", $"\"{exePath}\",0");
                    _user.SetString(CommandKey(entry), null, entry.Command(exePath));
                }

                return true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or System.IO.IOException)
            {
                RemoveForCurrentUser();
                return false;
            }
        }

        /// <inheritdoc />
        public bool RemoveForCurrentUser()
        {
            var ok = true;
            foreach (var key in ExplorerMenuEntry.All.Select(VerbKey).Distinct())
            {
                try
                {
                    _user.DeleteTree(key);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or System.IO.IOException)
                {
                    ok = false;
                }
            }

            return ok;
        }

        /// <summary>The verb's key under <c>Software\Classes</c> (<c>Directory\shell\WinhanceFS.Open</c>).</summary>
        public static string VerbKey(ExplorerMenuEntry entry) => $@"{entry.ShellKey}\{entry.Verb}";

        /// <summary>The verb's command key.</summary>
        public static string CommandKey(ExplorerMenuEntry entry) => VerbKey(entry) + @"\command";

        private static bool Safe(Func<bool> read)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or System.IO.IOException)
            {
                return false;
            }
        }
    }
}
