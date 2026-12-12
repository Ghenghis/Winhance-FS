using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>A piece of text, marked when it is a searched word.</summary>
    public sealed record TextPart(string Text, bool IsMatch);

    /// <summary>
    /// 2.0 (plan C6): inside-files results say why each file matched (the searched words are marked, the PDF page
    /// is given, and a preview lists every place the words appear), and can be sorted and grouped by folder.
    /// </summary>
    public partial class ContentSearchViewModel
    {
        public static readonly string[] SortOptions = { "Best match", "Newest", "Name", "Largest" };

        private IReadOnlyList<ContentHit> _hits = Array.Empty<ContentHit>();
        private IReadOnlyList<string> _words = Array.Empty<string>();
        private int _previewGeneration;

        public IReadOnlyList<string> SortChoices => SortOptions;

        [ObservableProperty]
        private string _sortBy = SortOptions[0];

        [ObservableProperty]
        private bool _groupByFolder;

        /// <summary>Gets the places the selected file matched (the preview pane).</summary>
        public ObservableCollection<PreviewPlace> PreviewPlaces { get; } = new();

        [ObservableProperty]
        private string _previewTitle = string.Empty;

        partial void OnSortByChanged(string value) => ShowResults();

        partial void OnGroupByFolderChanged(bool value) => ShowResults();

        partial void OnSelectedChanged(ContentRow? value) => _ = LoadPreviewAsync(value);

        /// <summary>Shows the last results in the chosen order, grouped by folder when asked; keeps the selection.</summary>
        internal void ShowResults()
        {
            var keep = Selected?.Hit;
            IEnumerable<ContentHit> ordered = SortBy switch
            {
                "Newest" => _hits.OrderByDescending(h => h.Modified),
                "Name" => _hits.OrderBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase),
                "Largest" => _hits.OrderByDescending(h => h.Size),
                _ => _hits, // the engine's order: best match first
            };
            if (GroupByFolder)
            {
                // Folders in the order of their best file, files within a folder in the chosen order.
                var list = ordered.ToList();
                var rank = list.Select((h, i) => (h.Folder, i)).GroupBy(x => x.Folder, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Min(x => x.i), StringComparer.OrdinalIgnoreCase);
                ordered = list.Select((h, i) => (h, i)).OrderBy(x => rank[x.h.Folder]).ThenBy(x => x.i).Select(x => x.h);
            }

            var rows = new List<ContentRow>();
            string? folder = null;
            foreach (var hit in ordered)
            {
                var first = GroupByFolder && !string.Equals(folder, hit.Folder, StringComparison.OrdinalIgnoreCase);
                folder = hit.Folder;
                rows.Add(new ContentRow(hit, _words) { FolderHeader = first ? hit.Folder : null });
            }

            // Plan D11: files found by meaning only, after the others, under one heading (best match first unless
            // another order is chosen).
            IEnumerable<ContentHit> meaning = SortBy switch
            {
                "Newest" => _meaningHits.OrderByDescending(h => h.Modified),
                "Name" => _meaningHits.OrderBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase),
                "Largest" => _meaningHits.OrderByDescending(h => h.Size),
                _ => _meaningHits,
            };
            var firstMeaning = true;
            foreach (var hit in meaning)
            {
                rows.Add(new ContentRow(hit) { GroupHeader = firstMeaning ? ByMeaningHeader : null, IsByMeaning = true });
                firstMeaning = false;
            }

            Results.ReplaceAll(rows); // one update for the list, not one per file (plan C14)

            Selected = (keep == null ? null : Results.FirstOrDefault(r => r.Hit == keep)) ?? Results.FirstOrDefault();
        }

        /// <summary>Reads why the selected file matched: every place its words appear (the newest request wins).</summary>
        private async Task LoadPreviewAsync(ContentRow? row)
        {
            var generation = Interlocked.Increment(ref _previewGeneration);
            PreviewPlaces.Clear();
            PreviewTitle = string.Empty;
            if (row == null || _service == null || Query.Trim().Length == 0)
            {
                return;
            }

            PreviewTitle = $"Where {row.Name} matched";
            ContentPreview? preview;
            try
            {
                preview = await _service.PreviewAsync(row.Hit.Path, Query.Trim(), 8);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or OperationCanceledException)
            {
                preview = null;
            }

            Dispatch(() =>
            {
                if (generation != Volatile.Read(ref _previewGeneration))
                {
                    return;
                }

                PreviewPlaces.Clear();
                if (preview == null || preview.Places.Count == 0)
                {
                    // The file could not be read again (moved, online-only, or matched by its name): show the snippet.
                    PreviewTitle = $"Where {row.Name} matched";
                    PreviewPlaces.Add(new PreviewPlace(Highlight(row.Snippet, _words), row.Hit.Page));
                    return;
                }

                PreviewTitle = preview.Matches > preview.Places.Count
                    ? $"{preview.Matches:N0} matches in {row.Name}; the first {preview.Places.Count} places"
                    : $"{preview.Matches:N0} match{(preview.Matches == 1 ? string.Empty : "es")} in {row.Name}";
                foreach (var place in preview.Places)
                {
                    PreviewPlaces.Add(new PreviewPlace(Highlight(place.Text, _words), place.Page));
                }
            });
        }

        /// <summary>
        /// Splits <paramref name="text"/> into parts, marking each word that matches a searched word as the search
        /// does: a searched word of 3+ letters also matches longer words that start with it; any case.
        /// </summary>
        internal static IReadOnlyList<TextPart> Highlight(string text, IReadOnlyList<string> words)
        {
            var parts = new List<TextPart>();
            if (string.IsNullOrEmpty(text))
            {
                return parts;
            }

            var wanted = words.Where(w => w.Length > 0).Select(w => w.ToLowerInvariant()).ToList();
            var plain = new System.Text.StringBuilder();
            var i = 0;
            while (i < text.Length)
            {
                if (!char.IsLetterOrDigit(text[i]))
                {
                    plain.Append(text[i++]);
                    continue;
                }

                var start = i;
                while (i < text.Length && char.IsLetterOrDigit(text[i]))
                {
                    i++;
                }

                var word = text[start..i];
                var lower = word.ToLowerInvariant();
                var match = wanted.Any(w => w.Length >= 3 ? lower.StartsWith(w, StringComparison.Ordinal) : lower == w);
                if (!match)
                {
                    plain.Append(word);
                    continue;
                }

                if (plain.Length > 0)
                {
                    parts.Add(new TextPart(plain.ToString(), false));
                    plain.Clear();
                }

                parts.Add(new TextPart(word, true));
            }

            if (plain.Length > 0)
            {
                parts.Add(new TextPart(plain.ToString(), false));
            }

            return parts;
        }

        /// <summary>Keeps the results of a search so they can be sorted and grouped again without searching.</summary>
        private void KeepResults(IReadOnlyList<ContentHit> hits, IReadOnlyList<string> words)
        {
            _hits = hits;
            _words = words;
        }
    }

    /// <summary>One place in the preview: the text with the words marked, and its PDF page.</summary>
    public sealed record PreviewPlace(IReadOnlyList<TextPart> Parts, int? Page)
    {
        public string PageText => Page is { } p ? $"Page {p}" : string.Empty;
    }
}
