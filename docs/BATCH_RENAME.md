# Batch Rename

**File Manager → Batch Rename** renames many files at once. The preview updates as you type, and nothing is
renamed until you apply.

## Rules

| Rule | Options |
|------|---------|
| Find & Replace | Plain text or regular expression, match case |
| Add Text | Prefix, suffix or at a character index |
| Remove Text | Remove every match of a regular expression |
| Counter | Start, step, digits, separator, prefix or suffix |
| Change Case | lower, UPPER, Title, Sentence, tOGGLE |
| Change Extension | New extension for every file |
| Date | File modified, file created or current date, any .NET date format |
| Regex | Pattern and replacement |

Rules apply in order and can be reordered.

## Safety

- Conflicts are flagged in the preview before anything is renamed.
- **Undo Last Batch** restores the original names.
- Undo records are kept in `%LOCALAPPDATA%\Winhance\FileManager\rename-transactions`.

This page lists only what the app does today. The same text, kept current with each release, is in the
[FEATURES.md](FEATURES.md#batch-rename--available). The January 2026 version of this page described a larger design
that was not built. It is in the git history.
