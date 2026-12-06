using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>One action the command palette can run.</summary>
    public sealed class PaletteCommand
    {
        public PaletteCommand(string group, string title, Action run, string? shortcut = null, string? keywords = null, string? detail = null)
        {
            Group = group;
            Title = title;
            Run = run;
            Shortcut = shortcut ?? string.Empty;
            Keywords = keywords ?? string.Empty;
            Detail = detail ?? string.Empty;
        }

        /// <summary>Where the action belongs, shown beside it ("File Browser", "Go to", "Folder").</summary>
        public string Group { get; }

        public string Title { get; }

        public Action Run { get; }

        /// <summary>The keyboard shortcut that does the same, shown so people learn it.</summary>
        public string Shortcut { get; }

        /// <summary>Other words people may type for it ("trash" for Delete).</summary>
        public string Keywords { get; }

        /// <summary>A second line, such as a folder's path.</summary>
        public string Detail { get; }

        /// <summary>Remembers the action across restarts (titles of folders include their path in the detail).</summary>
        public string Id => string.IsNullOrEmpty(Detail) ? $"{Group}/{Title}" : $"{Group}/{Title}/{Detail}";

        /// <summary>Shown above the matches (an action for a typed path) instead of below them.</summary>
        public bool Pinned { get; init; }

        public bool HasShortcut => Shortcut.Length > 0;

        public bool HasDetail => Detail.Length > 0;

        public override string ToString() => Title;
    }

    /// <summary>
    /// Ctrl+K: type a few letters of any action, folder or path and press Enter. Matches the start of words
    /// ("new f"), initials ("nf" for New Folder), other words for it ("trash") and letters in order ("rnm"). Actions
    /// used recently come first.
    /// </summary>
    public partial class CommandPaletteViewModel : ObservableObject
    {
        public const int MaxResults = 60;
        private const int MaxRecent = 30;

        private readonly Func<IReadOnlyList<PaletteCommand>> _source;
        private readonly Func<string, PaletteCommand?>? _forText;
        private readonly string? _recentFile;
        private readonly List<string> _recent = new();
        private IReadOnlyList<PaletteCommand> _commands = Array.Empty<PaletteCommand>();

        [ObservableProperty]
        private bool _isOpen;

        [ObservableProperty]
        private string _query = string.Empty;

        [ObservableProperty]
        private PaletteCommand? _selected;

        [ObservableProperty]
        private string _hint = string.Empty;

        /// <param name="source">All actions, asked for each time the palette opens (folders and tabs change).</param>
        /// <param name="forText">An action for the typed text itself (open a typed path, search for a word), or null.</param>
        /// <param name="recentFile">Where recently used actions are kept; null keeps them only in memory.</param>
        public CommandPaletteViewModel(Func<IReadOnlyList<PaletteCommand>> source, Func<string, PaletteCommand?>? forText = null, string? recentFile = null)
        {
            _source = source;
            _forText = forText;
            _recentFile = recentFile;
            LoadRecent();
        }

        public ObservableCollection<PaletteCommand> Results { get; } = new();

        /// <summary>More commands for the typed text, listed after the matches (2.0: inside-files search, folder answers).</summary>
        public Func<string, IEnumerable<PaletteCommand>>? MoreForText { get; init; }

        /// <summary>Where an action's failure is reported (the palette is closed by then).</summary>
        public Action<string>? Report { get; init; }

        /// <summary>Most recently used first.</summary>
        public IReadOnlyList<string> Recent => _recent;

        /// <summary>The palette's folder in %LOCALAPPDATA%, next to the app's other files.</summary>
        public static string DefaultRecentFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance-FS", "command-palette.json");

        [RelayCommand]
        public void Open()
        {
            _commands = _source();
            Query = string.Empty;
            Update();
            IsOpen = true;
        }

        [RelayCommand]
        public void Close()
        {
            IsOpen = false;
            Query = string.Empty;
        }

        [RelayCommand]
        public void Toggle()
        {
            if (IsOpen)
            {
                Close();
            }
            else
            {
                Open();
            }
        }

        /// <summary>Runs the highlighted action (closing the palette first, so the action gets the keyboard).</summary>
        [RelayCommand]
        public void RunSelected() => Execute(Selected ?? Results.FirstOrDefault());

        /// <summary>How many actions the palette has run; an action that finishes later can tell whether a newer one started.</summary>
        public int ActionsRun { get; private set; }

        [RelayCommand]
        public void Execute(PaletteCommand? command)
        {
            if (command == null)
            {
                return;
            }

            ActionsRun++;
            Close();
            Remember(command);
            try
            {
                command.Run();
            }
            catch (Exception ex)
            {
                Report?.Invoke($"{command.Title} failed: {ex.Message}");
            }
        }

        /// <summary>Up/Down (and Page Up/Down) in the box move the highlight, wrapping at the ends.</summary>
        public void Move(int delta)
        {
            if (Results.Count == 0)
            {
                return;
            }

            var index = Selected == null ? -1 : Results.IndexOf(Selected);
            if (Math.Abs(delta) == 1)
            {
                index = (index + delta + Results.Count) % Results.Count;
            }
            else
            {
                index = Math.Clamp(index + delta, 0, Results.Count - 1);
            }

            Selected = Results[index];
        }

        partial void OnQueryChanged(string value)
        {
            if (IsOpen)
            {
                Update();
            }
        }

        private void Update()
        {
            var found = Find(Query, _commands, _recent);
            var matches = found.Count;
            var typed = Query.Trim();
            var shown = found.Take(MaxResults).ToList();
            if (typed.Length > 0 && _forText?.Invoke(typed) is { } extra)
            {
                if (extra.Pinned)
                {
                    shown.Insert(0, extra);
                }
                else
                {
                    shown.Add(extra);
                }
            }

            if (typed.Length > 0 && MoreForText != null)
            {
                shown.AddRange(MoreForText(typed));
            }

            Results.Clear();
            foreach (var command in shown)
            {
                Results.Add(command);
            }

            Selected = Results.FirstOrDefault();
            Hint = Results.Count == 0
                ? $"Nothing matches \"{typed}\"."
                : typed.Length == 0
                    ? $"{_commands.Count} actions. Type to filter; Enter runs, Esc closes."
                    : matches == 0
                        ? $"No action matches \"{typed}\"."
                        : $"{matches} match{(matches == 1 ? string.Empty : "es")}";
        }

        /// <summary>
        /// The actions matching <paramref name="query"/>, best first; with no query, recently used ones first and the
        /// rest in their usual order.
        /// </summary>
        public static List<PaletteCommand> Find(string query, IReadOnlyList<PaletteCommand> commands, IReadOnlyList<string> recent)
        {
            int RecentRank(PaletteCommand c)
            {
                var i = -1;
                for (var n = 0; n < recent.Count; n++)
                {
                    if (recent[n] == c.Id)
                    {
                        i = n;
                        break;
                    }
                }

                return i < 0 ? int.MaxValue : i;
            }

            if (string.IsNullOrWhiteSpace(query))
            {
                return commands
                    .Select((c, order) => (c, order, rank: RecentRank(c)))
                    .OrderBy(x => x.rank)
                    .ThenBy(x => x.order)
                    .Select(x => x.c)
                    .ToList();
            }

            return commands
                .Select((c, order) => (c, order, score: Score(query, c.Title, c.Keywords + " " + c.Group + " " + c.Detail)))
                .Where(x => x.score != null)
                .Select(x => (x.c, x.order, score: x.score!.Value + RecentBonus(RecentRank(x.c))))
                .OrderByDescending(x => x.score)
                .ThenBy(x => x.c.Title.Length)
                .ThenBy(x => x.order)
                .Select(x => x.c)
                .ToList();
        }

        private static int RecentBonus(int rank) => rank == int.MaxValue ? 0 : Math.Max(5, 40 - rank * 2);

        /// <summary>
        /// How well <paramref name="query"/> fits an action, or null when it does not. Every word typed must fit:
        /// the start of the title, the start of a word in it, its initials, a part of it, the start of one of
        /// <paramref name="keywords"/>, or its letters in order. A single letter must start a word of the title.
        /// </summary>
        public static int? Score(string query, string title, string? keywords = null)
        {
            var tokens = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0)
            {
                return 0;
            }

            var text = title.ToLowerInvariant();
            var words = Words(text);
            var initials = string.Concat(words.Select(w => w[0]));
            var extra = Words((keywords ?? string.Empty).ToLowerInvariant());
            var total = 0;
            foreach (var token in tokens)
            {
                int score;
                if (text.StartsWith(token, StringComparison.Ordinal))
                {
                    score = 120;
                }
                else if (words.Any(w => w.StartsWith(token, StringComparison.Ordinal)))
                {
                    score = 100;
                }
                else if (token.Length == 1)
                {
                    // One letter only counts at the start of a word; anywhere else it fits almost everything.
                    return null;
                }
                else if (initials.StartsWith(token, StringComparison.Ordinal))
                {
                    score = 90;
                }
                else if (text.Contains(token, StringComparison.Ordinal))
                {
                    score = 70;
                }
                else if (extra.Any(w => w.StartsWith(token, StringComparison.Ordinal)))
                {
                    score = 60;
                }
                else if (InOrder(text, token))
                {
                    score = 30;
                }
                else
                {
                    return null;
                }

                total += score;
            }

            return total;
        }

        private static List<string> Words(string text)
        {
            var words = new List<string>();
            var start = -1;
            for (var i = 0; i <= text.Length; i++)
            {
                var letter = i < text.Length && char.IsLetterOrDigit(text[i]);
                if (letter && start < 0)
                {
                    start = i;
                }
                else if (!letter && start >= 0)
                {
                    words.Add(text[start..i]);
                    start = -1;
                }
            }

            return words;
        }

        private static bool InOrder(string text, string token)
        {
            var at = 0;
            foreach (var ch in token)
            {
                at = text.IndexOf(ch, at);
                if (at < 0)
                {
                    return false;
                }

                at++;
            }

            return true;
        }

        private void Remember(PaletteCommand command)
        {
            _recent.Remove(command.Id);
            _recent.Insert(0, command.Id);
            if (_recent.Count > MaxRecent)
            {
                _recent.RemoveRange(MaxRecent, _recent.Count - MaxRecent);
            }

            if (_recentFile == null)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_recentFile)!);
                File.WriteAllText(_recentFile, JsonSerializer.Serialize(new { recent = _recent }));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Remembering is a convenience; the action itself already ran.
            }
        }

        private void LoadRecent()
        {
            if (_recentFile == null || !File.Exists(_recentFile))
            {
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_recentFile));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("recent", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    _recent.AddRange(list.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .Distinct()
                        .Take(MaxRecent));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // A damaged file only loses the order of recent actions.
            }
        }
    }
}
