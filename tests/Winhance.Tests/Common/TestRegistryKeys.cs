using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Winhance.Tests.Common;

/// <summary>Test classes that work under <see cref="TestRegistryKeys.Parent"/>: run one at a time, so one never removes
/// the shared parent while another is creating its subkey in it.</summary>
[CollectionDefinition(TestRegistryKeys.Collection, DisableParallelization = true)]
public sealed class TestRegistryCollection
{
}

/// <summary>
/// The throwaway registry key the registry tests work under (<c>HKCU\Software\WinhanceTests</c>). Each test class
/// works in its own subkey and is in the <see cref="Collection"/> collection (one class at a time); the shared parent
/// is removed only when it is empty, and a delete that finds it in use leaves it to the class still using it.
/// </summary>
internal static class TestRegistryKeys
{
    public const string Parent = @"Software\WinhanceTests";

    public const string Collection = "TestRegistry";

    /// <summary>Deletes <paramref name="subKey"/> (under <see cref="Parent"/>) and then the parent when nothing else is in it.</summary>
    public static void Remove(string subKey)
    {
        Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
        try
        {
            using (var parent = Registry.CurrentUser.OpenSubKey(Parent))
            {
                if (parent is not { SubKeyCount: 0, ValueCount: 0 })
                {
                    return;
                }
            }

            // Fails (and leaves it) when another test class created its subkey since the check above.
            Registry.CurrentUser.DeleteSubKey(Parent, throwOnMissingSubKey: false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or SecurityException)
        {
            // In use by another test class, which removes it when it finishes.
        }
    }
}
