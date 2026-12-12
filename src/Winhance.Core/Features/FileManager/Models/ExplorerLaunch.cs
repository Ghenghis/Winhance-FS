using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Winhance.Core.Features.FileManager.Models
{
    /// <summary>What Explorer's right-click menu asked Winhance-FS to do with a folder (plan D7).</summary>
    public enum ExplorerAction
    {
        /// <summary>"Open in Winhance-FS": the folder or drive in the File Browser.</summary>
        Open,

        /// <summary>"Search inside with Winhance-FS": Search inside files, for this folder.</summary>
        SearchInside,

        /// <summary>"What changed here": the Activity page for this folder.</summary>
        WhatChanged,
    }

    /// <summary>
    /// One request from Explorer's right-click menu (plan D7): an action and an existing folder. It arrives as command
    /// line arguments (<c>--open "C:\Folder"</c>) or, when Winhance-FS is already running, as a two-line message on
    /// the app's pipe (<see cref="ToMessage"/>), written by the second start or by the Windows 11 menu handler.
    /// Only these three actions exist and the path must be a folder that exists: nothing here runs a program.
    /// </summary>
    public sealed record ExplorerLaunchRequest(ExplorerAction Action, string Path)
    {
        /// <summary>The longest message read from the pipe (a path is at most 32,767 characters).</summary>
        public const int MaxMessageLength = 70_000;

        private static readonly (ExplorerAction Action, string Switch)[] Switches =
        {
            (ExplorerAction.Open, "--open"),
            (ExplorerAction.SearchInside, "--search-inside"),
            (ExplorerAction.WhatChanged, "--what-changed"),
        };

        /// <summary>Gets the command-line switch of an action (<c>--open</c>, <c>--search-inside</c>, <c>--what-changed</c>).</summary>
        public static string SwitchOf(ExplorerAction action) => Switches.First(s => s.Action == action).Switch;

        /// <summary>Gets this request as command-line text, for starting Winhance-FS again (elevated) with it.</summary>
        public string ToCommandLine() => $"{SwitchOf(Action)} {Quote(Path)}";

        /// <summary>Gets the message sent on the pipe: the switch, a newline, the path, a newline.</summary>
        public string ToMessage() => $"{SwitchOf(Action)}\n{Path}\n";

        /// <summary>
        /// Reads a request from command-line arguments: the first of <c>--open</c>, <c>--search-inside</c> or
        /// <c>--what-changed</c> followed by a folder (<c>--open C:\x</c> or <c>--open=C:\x</c>). Returns null when
        /// there is none or the folder does not exist. A file stands for the folder it is in.
        /// </summary>
        public static ExplorerLaunchRequest? Parse(
            IReadOnlyList<string>? args,
            Func<string, bool>? directoryExists = null,
            Func<string, bool>? fileExists = null)
        {
            if (args == null)
            {
                return null;
            }

            for (var i = 0; i < args.Count; i++)
            {
                var arg = args[i]?.Trim() ?? string.Empty;
                foreach (var (action, name) in Switches)
                {
                    string? value = null;
                    if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = i + 1 < args.Count ? args[i + 1] : null;
                    }
                    else if (arg.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                    {
                        value = arg[(name.Length + 1)..];
                    }
                    else
                    {
                        continue;
                    }

                    var folder = Folder(value, directoryExists ?? Directory.Exists, fileExists ?? File.Exists);
                    return folder == null ? null : new ExplorerLaunchRequest(action, folder);
                }
            }

            return null;
        }

        /// <summary>Reads a request from a pipe message (<see cref="ToMessage"/>); null for anything else.</summary>
        public static ExplorerLaunchRequest? FromMessage(
            string? message,
            Func<string, bool>? directoryExists = null,
            Func<string, bool>? fileExists = null)
        {
            if (string.IsNullOrEmpty(message) || message.Length > MaxMessageLength)
            {
                return null;
            }

            var lines = message.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n');
            if (lines.Length < 2 || !Switches.Any(s => string.Equals(s.Switch, lines[0].Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            return Parse(new[] { lines[0].Trim(), lines[1] }, directoryExists, fileExists);
        }

        /// <summary>
        /// Cleans a folder given by Explorer. <c>"%V"</c> for a drive gives <c>"C:\"</c>, whose backslash escapes the
        /// closing quote, so the program receives <c>C:"</c>: that is read as <c>C:\</c>.
        /// </summary>
        internal static string? Folder(string? value, Func<string, bool> directoryExists, Func<string, bool> fileExists)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var text = value.Trim();
            if (text.EndsWith('"'))
            {
                text = text.Length >= 2 && text[0] == '"' ? text[1..^1] : text[..^1] + "\\";
            }

            text = text.Trim().Trim('"');
            if (text.Length == 2 && char.IsLetter(text[0]) && text[1] == ':')
            {
                text += "\\";
            }

            if (text.Length == 0 || text.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0 || !System.IO.Path.IsPathFullyQualified(text))
            {
                return null;
            }

            string full;
            try
            {
                full = System.IO.Path.GetFullPath(text);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            if (directoryExists(full))
            {
                return full;
            }

            if (fileExists(full))
            {
                var parent = System.IO.Path.GetDirectoryName(full);
                return parent != null && directoryExists(parent) ? parent : null;
            }

            return null;
        }

        private static string Quote(string path) => "\"" + (path.EndsWith('\\') ? path + "\\" : path) + "\"";
    }

    /// <summary>One entry of Explorer's classic right-click menu (plan D7), as the setup and Settings write it.</summary>
    /// <param name="ShellKey">Where it shows: <c>Directory\shell</c> (a folder), <c>Directory\Background\shell</c>
    /// (inside a folder) or <c>Drive\shell</c> (a drive).</param>
    /// <param name="Verb">The key name under it (<c>WinhanceFS.Open</c>).</param>
    /// <param name="Title">The menu text.</param>
    /// <param name="Action">What it asks Winhance-FS to do.</param>
    public sealed record ExplorerMenuEntry(string ShellKey, string Verb, string Title, ExplorerAction Action)
    {
        /// <summary>The menu text of each action, the same in the classic and the Windows 11 menu.</summary>
        public static string TitleOf(ExplorerAction action) => action switch
        {
            ExplorerAction.Open => "Open in Winhance-FS",
            ExplorerAction.SearchInside => "Search inside with Winhance-FS",
            ExplorerAction.WhatChanged => "What changed here",
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        /// <summary>Gets the entries: all three on a folder and inside one, "Open" on a drive.</summary>
        public static IReadOnlyList<ExplorerMenuEntry> All { get; } = Build();

        /// <summary>Gets the command Explorer runs: the program, the switch, the folder (<c>%V</c>).</summary>
        public string Command(string exePath) => $"\"{exePath}\" {ExplorerLaunchRequest.SwitchOf(Action)} \"%V\"";

        private static List<ExplorerMenuEntry> Build()
        {
            var list = new List<ExplorerMenuEntry>();
            foreach (var shell in new[] { @"Directory\shell", @"Directory\Background\shell" })
            {
                list.Add(new(shell, "WinhanceFS.Open", TitleOf(ExplorerAction.Open), ExplorerAction.Open));
                list.Add(new(shell, "WinhanceFS.SearchInside", TitleOf(ExplorerAction.SearchInside), ExplorerAction.SearchInside));
                list.Add(new(shell, "WinhanceFS.WhatChanged", TitleOf(ExplorerAction.WhatChanged), ExplorerAction.WhatChanged));
            }

            list.Add(new(@"Drive\shell", "WinhanceFS.Open", TitleOf(ExplorerAction.Open), ExplorerAction.Open));
            return list;
        }
    }
}
