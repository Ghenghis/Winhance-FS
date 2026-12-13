# Colour organisation plan (2.3.x polish)

Owner, 2026-12-13: stay on 2.3.1 and polish. Colour organises the features, the File Manager pages and the buttons,
professionally, and the user can choose it: **Stock**, **Dark** or **Color**, on the light or dark theme. Every
change is checked end to end. The changes ship as a 2.3.x fix release (2.3.1's files are never changed).

## What there is today

| Part | Today | Problem |
|------|-------|---------|
| Theme | Light or dark, follows Windows unless chosen (Settings) | None |
| Colour scheme | 8 accent schemes (Classic, Pink, Teal, ...) for buttons, focus, switches, scroll bars | None |
| File kinds | 12 colours (Documents blue, Pictures amber, ...) for file icons in File Browser, Search, Drive Atlas, space map | One set for both themes. On the light theme 7 of 12 read below 3:1 (Fonts 1.8:1, Pictures 2.0:1): the icons wash out |
| Features | Every navigation and tab icon in the text colour; selected tab filled with the accent | Nothing tells the pages apart; 9 File Manager tabs look the same |
| Status | Red, amber and green text brushes exist (`DangerBrush`, `WarningTextBrush`, `SuccessTextBrush`) | About 20 hard-coded colours bypass them (`#F44336`, `#4CAF50`, `#FFA500`, `#E5484D`, `#2EA043`, ...): wrong on one theme or the other |
| Buttons | Primary, Secondary, Accent, Danger styles | Danger is used 5 times. "End process", "End process tree", "End all not responding", "Force stop", "Stop" (Memory Cleaner) look like "Refresh" |
| Separators | `#404040` / `#505050` hard-coded | Too dark on the light theme |

## The design

### 1. One colour catalog
`ColorCatalog` (WPF, next to `AccentSchemes`) holds every colour that means something. It has a dark-base and a
light-base value for each, and theme-wide brushes that change in place when the theme, scheme or mode changes. No
view keeps its own hex colours.

### 2. Feature colours: one hue per area, grouped into families
Navigation (left bar) and the File Manager tabs. Tabs that do related work share a hue, so the colours organise
rather than decorate.

| Area | Hue | Color: dark / light | Dark: dark / light |
|------|-----|--------------------|-------------------|
| Software & Apps | indigo | `#818CF8` / `#4338CA` | `#6366F1` / `#3730A3` |
| Optimize | orange | `#FB923C` / `#C2410C` | `#F97316` / `#9A3412` |
| Customize | pink | `#F472B6` / `#BE185D` | `#EC4899` / `#9D174D` |
| File Manager; tabs File Browser, Search, Activity (**find**) | sky | `#38BDF8` / `#0369A1` | `#0EA5E9` / `#075985` |
| Tabs Batch Rename, Smart Organizer (**organise**) | violet | `#A78BFA` / `#6D28D9` | `#8B5CF6` / `#5B21B6` |
| Tabs Space Recovery, Duplicates (**reclaim space**) | amber | `#FBBF24` / `#B45309` | `#F59E0B` / `#92400E` |
| Tab Environment; Advanced Tools (**system tools**) | teal | `#2DD4BF` / `#0F766E` | `#14B8A6` / `#115E59` |
| Tab Forensics (**security**) | rose | `#FB7185` / `#BE123C` | `#F43F5E` / `#9F1239` |
| Automatic | green | `#4ADE80` / `#15803D` | `#22C55E` / `#166534` |
| Settings, More | slate | `#94A3B8` / `#475569` | `#94A3B8` / `#334155` |

Where a feature colour shows:
- navigation icons and the selected item's side bar;
- File Manager tab icons;
- the selected tab: a light tint of its colour with a 2 px underline (today it is a solid accent fill);
- the File Manager header icon, which takes the open tab's colour;
- page header icons (Software & Apps, Optimize, Customize, Automatic, Settings).

The accent scheme keeps buttons, focus rings, switches and links. Feature colour marks *where you are*; accent
marks *what you can press*.

### 3. The three modes (Settings → Colour coding)
- **Stock:** the 2.3.1 look. Icons in the text colour, accent side bar and underline, no feature tints. The one
  change from 2.3.1: a selected tab is tinted, not solid-filled.
- **Dark:** deep, muted feature colours (table above).
- **Color (default):** bright feature colours (table above).

The mode is independent of the theme (light/dark) and of the scheme. It changes at once with no restart, and is
saved like the scheme. File-kind and status colours are on in every mode, because they carry meaning.

### 4. File-kind colours, readable on both themes
The dark values stay as they are. New light values, each at least 3:1 on the light theme's greyest background
(`#EAECF2`):

| Kind | Dark | Light |
|------|------|-------|
| Documents | `#4C8DF6` | `#1D4ED8` |
| Pictures | `#F2A93B` | `#B45309` |
| Video | `#E5534B` | `#B91C1C` |
| Music | `#C77DFF` | `#7E22CE` |
| Archives | `#B08968` | `#8A5A2B` |
| Code | `#3FB950` | `#15803D` |
| Apps | `#2BB3C0` | `#0E7490` |
| Disk images | `#8E7CF8` | `#4338CA` |
| Data | `#F778BA` | `#BE185D` |
| Fonts | `#D4C24A` | `#A16207` |
| System | `#6E7C8C` | `#475569` |
| Other | `#9AA4AF` | `#52525B` |

### 5. Status colours, one set
Success, Warning, Danger and Info each get a text brush (at least 4.5:1) and a soft fill. Every hard-coded status
colour moves to them:
- the notice bars;
- the WIM utility's warning box and its result marks;
- the configuration dialog's error text;
- Forensics stream kinds (hidden program = danger, hidden data = warning, download marker = info, metadata = neutral);
- the favourite star in Search;
- the tab close hover.

Separators use the theme's border brush.

### 6. Buttons by role

| Role | Style | Used for |
|------|-------|----------|
| Main action of a page | Accent (filled) | One per area: Search, Scan, Find what to clean, Apply |
| Ordinary action | Secondary (outline) | Refresh, Open, Export, Copy |
| Destructive | Danger (red outline, red fill on hover) | Delete, Empty, End process, End process tree, End all not responding, Stop, Force stop, Remove rule, Clean selected |
| Undo / revert | Secondary with an undo icon | Revert, Restore |

All buttons get the same height (32), corner radius and padding, so rows of buttons line up.

## Checks (end to end)
1. **Unit tests:** every catalog colour, in every mode and on both themes, against every background it sits on: icons
   and underlines at least 3:1, status text at least 4.5:1. Changing the mode changes the brushes in place. Stock
   gives the text colour and the accent.
2. **On-screen check (`e2e.py colours`, new):** for each theme (light, dark) and each mode:
   - open every page and every File Manager tab;
   - read the colour of the navigation icon, tab icon, underline and header icon from the real window;
   - compare them with the catalog;
   - measure contrast in a screenshot;
   - save a contact sheet of screenshots for review.
3. **Regression:** the existing checks of the screens touched: Settings (scheme picker), File Manager tabs (cs, v15),
   Drive Atlas (atlas), Memory Cleaner (memory), Forensics (cf), plus the full sweep once at the end.
4. **Build:** 0 warnings; all .NET tests.

## Order of work
1. `ColorCatalog` with the feature, kind and status colours, the three modes and unit tests.
2. Theme manager applies it; the Colour coding picker on the Settings page, with a live preview strip.
3. Navigation and File Manager tabs, header icons.
4. Kind colours through the catalog (File Browser, Search, Drive Atlas, space map, legend).
5. Status colours: the ~20 hard-coded colours.
6. Buttons by role; destructive buttons to Danger; equal heights.
7. `e2e.py colours`, contact sheets, regression checks.
8. CHANGELOG, this catalog moved to `docs/COLOURS.md`, PR.

## Ideas for later (not in this batch)
- Drive Atlas and the space map tint folder rows by their main kind of file.
- Activity rows coloured by what happened (created green, changed sky, deleted rose).
- A colour-blind-safe option (kind colours from a palette that stays distinct in deuteranopia).
- Section cards on long pages (Memory Cleaner, Settings) with a thin feature-coloured top edge.
