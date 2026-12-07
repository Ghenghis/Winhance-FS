using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// 2.0: the kind of a single file (documents, pictures, video, ...) from its extension, with the engine's own
    /// table, so a file in the File Browser or Search has the colour Drive Atlas and the space map give its kind.
    /// </summary>
    public static class FileKinds
    {
        private static IReadOnlyDictionary<string, string> _table = new Dictionary<string, string>();

        /// <summary>Gets a value indicating whether the table is loaded (without it, files are not coloured).</summary>
        public static bool IsLoaded => _table.Count > 0;

        /// <summary>Reads the engine's extension table once (a few hundred entries, no index needed).</summary>
        public static void Use(INexusIndexerService? engine)
        {
            if (!IsLoaded && engine is { IsAvailable: true })
            {
                Use(engine.GetKindTable());
            }
        }

        /// <summary>Uses <paramref name="table"/> (extension without the dot → kind).</summary>
        internal static void Use(IReadOnlyDictionary<string, string> table) =>
            _table = new Dictionary<string, string>(table, StringComparer.OrdinalIgnoreCase);

        /// <summary>The kind of a file name: its extension's kind, or "other".</summary>
        public static string KindOf(string name)
        {
            var ext = Path.GetExtension(name);
            return ext.Length > 1 && _table.TryGetValue(ext[1..], out var kind) ? kind : "other";
        }

        /// <summary>The colour of a file's kind, or null for folders and while the table is not loaded.</summary>
        public static Brush? BrushOf(string name, bool isDirectory) =>
            isDirectory || !IsLoaded ? null : DriveAtlasViewModel.BrushOf(KindOf(name));

        /// <summary>The title of a file's kind ("Video"), or empty for folders and while the table is not loaded.</summary>
        public static string TitleOf(string name, bool isDirectory) =>
            isDirectory || !IsLoaded ? string.Empty : DriveAtlasViewModel.TitleOf(KindOf(name));
    }
}
