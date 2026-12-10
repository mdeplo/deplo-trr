# Interface language (deplo-trr fork)

**Preferences → Language** chooses between English and Italiano. The choice is
saved with the session and applies from the next start.

## How it works

The interface is written in English, as upstream. When Italian is chosen,
`TeletextRecoveReese/Localization.cs` translates every text while it is shown:
window titles, menus (also the macOS application menu), labels, buttons, check
boxes, tooltips, placeholders and messages, whether they are set in XAML or in
code. Values the program works with (combo box items, file names, settings) are
not touched, so behaviour does not change with the language; only what is shown
does. Upstream files keep their English strings, which keeps merging upstream
changes easy.

Translations are in `TeletextRecoveReese/Assets/Localization/it.tsv`, one per
line: the English text, a tab, the translation.

- `\n` is a line break.
- `{0}`, `{1}`… stand for the variable parts of a message, e.g.
  `Page {0}, subpage {1}, already exists.`; the translation must contain the
  same placeholders, in any order. The most specific template wins.
- An underscore marks a menu access key (`_Edit` → `_Modifica`).
- Multi-line messages are also translated line by line.
- Lines starting with `#` are comments.

## Adding or fixing a translation

Find the English text exactly as the interface shows it (in `MainWindow.axaml`
or in the code), add or edit its line in `it.tsv`, rebuild. A text that is
built from pieces in code is translated only if a template matches the whole
piece that is shown; a few such composite messages may stay partly English.

For testing, the environment variable `DEPLO_TRR_LANGUAGE=it` (or `en`)
overrides the saved language for one run.
