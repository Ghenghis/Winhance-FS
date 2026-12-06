# Paths that real drives have (plan B12)

Every feature that walks or changes folders is tested against one sandbox that holds all of these at once
(`tests/Winhance.Tests/FileManager/PathEdgeCaseTests.cs`, run with the normal test suite). Checked 2026-12-06.

| Case | Defined behaviour | Proved by |
|------|-------------------|-----------|
| **Path over 260 characters** | Found by Search and Search inside files, listed by the File Browser, renamed by Batch Rename, counted by Space Recovery, compared by Duplicates and copied or moved, whether or not long paths are turned on in Windows. Every path the copy engine hands to Windows directly is passed in its `\\?\` form. | All nine tests (the sandbox's deepest file is over 300 characters) |
| **Emoji and non-Latin names** (`📷 Ферма 😀.txt`) | Shown, found, read, renamed and copied as they are. | `The_File_Browser_Lists_Odd_Names_As_They_Are`, `Batch_Rename_Works_On_Emoji_And_Long_Paths`, the search tests |
| **Names ending in a dot or a space** (`notes.txt.`, made by Linux, WSL, cameras or archives) | Windows strips these characters from a normal path, so such a file is opened by its `\\?\` form (`ExactPath` in C#, `extract::exact` in the engine). It is listed, found by name, read by Search inside files (by the extension before the dot), compared by Duplicates and copied under its own name, not a stripped twin. | `Copying_The_Folder_Keeps_Every_Odd_Name_And_Skips_The_Junction`, `Duplicates_Are_Found_Across_Odd_Names_...`, `The_Content_Index_Reads_Every_File_Once_...`, engine test `names_ending_in_dots_or_spaces_keep_their_kind_and_open` |
| **Case-sensitive folders** (`Readme.txt` and `README.txt` side by side) | Both are found and read. A copy of a case-sensitive folder is made case-sensitive too, so both arrive; where Windows does not allow that (FAT, exFAT), the second fails with "already exists" and nothing is overwritten. | `The_Name_Index_...`, `The_Content_Index_...`, `Copying_The_Folder_...` (when `fsutil file setCaseSensitiveInfo` works on the test machine) |
| **Junction loops** (a junction pointing at its own parent) | Never followed by any walk: Search, Search inside files, Space Recovery (counted each file once; it counted 384 for 8 before), Duplicates and copy. A copy reports the junction as a skipped link. | `Space_Recovery_Counts_Every_File_Once` and the other walk tests |
| **Cloud (online-only) files** (OneDrive "available when online") | Never downloaded to be read: Search inside files skips and counts them, Duplicates leaves them out with a note saying how many and why. Space Recovery sizes them from the listing (no download). | `The_Content_Index_..._Leaves_Cloud_Files_Undownloaded`, `Duplicates_..._Cloud_Files_Are_Not_Downloaded` |
| **Network folders** (`\\server\share`) | Listed like any folder; Search indexes them by walking (there is no drive table to read), and says so. | `A_Network_Path_Lists_And_Indexes_By_Walking` (runs where `\\localhost\C$` is reachable; Windows blocks it for a local administrator by default) |
| **A drive removed mid-operation** | The operation ends normally: every item has an outcome, the ones after the drive went away fail with the reason, nothing is left half-reported. Walks skip a folder that disappears. | `A_Drive_That_Goes_Away_Mid_Copy_Fails_Those_Items_And_Ends_Normally` (removes a `subst` drive during a 200-file copy) |

## Not covered

- Folder names ending in a dot or a space: listed and found, but the copy engine creates the copy's folders by
  their normal name. Rare enough to leave for later.
- OCR reads images through Windows' own image API, which does not take the `\\?\` form: an image whose name ends
  in a dot or a space is listed but not read.
