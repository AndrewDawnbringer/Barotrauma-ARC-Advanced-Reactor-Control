# Terminal table measurements (archived in 0.0.13)

ARC 0.0.11 and 0.0.12 printed every multi-line reply as an ASCII table and had two extra
commands, `table` (the same as `status`) and `tabletest` (an alignment sample and a width
ruler). Both commands and the table renderer were removed in 0.0.13, when the replies went
back to the aligned `label : value` layout with full words. This file keeps the numbers that
were measured, so the tables can come back later.

## Where the code last existed

- Table renderer, `table`, `tabletest`, width ruler and alignment sample: commit `5c763a0`
  (0.0.11) / `f8ca392` (0.0.12). The table renderer itself was introduced in `6bff530`
  ("Print every multi-line terminal output as a coloured ASCII table within the line limit").
  - `src/Shared/ArcStatusFormat.cs`: `Table`, `Transpose`, `CompactRow`, `ShrinkWidths`,
    `TableWidth`, `RenderTable`, `BuildRule`, `BuildRow`, `WidthRuler`, `BuildTensLine`,
    `BuildOnesLine`, `BuildCountedLine`, `AlignmentTest`.
  - `src/Shared/ArcOutput.cs`: table versions of `BuildStatus`, `BuildReactorTable`,
    `BuildRods`, `BuildHelp`, `BuildLog`.
  - `src/Shared/ArcStatusReport.cs`: `WriteStatusTable`, `WriteTableTest`.
  - Locale keys: `arc.col.*` (abbreviated column headers), `arc.lbl.field`, `arc.lbl.value`,
    `arc.val.same`, `arc.val.other`, `arc.tabletest.title`, `arc.tabletest.note`,
    `arc.help.table.*`, `arc.help.tabletest.*`.
- The first table version (`table` beside a grouped `status`) is in `875b226` / `83902b6`
  (0.0.5 to 0.0.10).
- Not removed in 0.0.13, because the normal replies still need it: the width measurement
  (`ArcTerminal.MeasureLineWidth`, formerly `MeasureTableLineWidth`), the server default
  width, the `ARC> ` prefix handling, colour tags, the line budget and the history cap.

## How the width is measured

- Font: the ARC terminal sets the vanilla `Terminal.UseMonospaceFont`, which selects
  `GUIStyle.MonospacedFont`. Every glyph has the same advance, so a character count is a
  column count. Hungarian accented letters are single characters with the same width.
- Glyph width: `font.MeasureString("0123456789").X / 10`.
- Text area: the width of the first `GUITextBlock` in `Terminal.historyBox.Content` minus
  its left and right padding ("history line rect"); if there is no line yet, the width of
  `historyBox.Content`; last fallback `GuiFrame.Rect.Width * 0.9`.
- Columns = floor(text area px / glyph px). The usable width is columns minus the length of
  `Terminal.LineStartSymbol`, because vanilla draws that prefix in front of every history
  line. ARC's prefix is `ARC> ` (5 characters, `DefaultPrefixLength`).
- The result is capped at 200 (`MaxLineLength`, the game's chat-message limit,
  `ChatMessage.MaxLength`) and logged to F3 once per change
  (`Terminal line width: N characters. text area X px, glyph Y px, columns C (source), prefix 5 chars, hard cap 200.`).
- Without a GUI (fallback): 200 minus the prefix = 195.
- Dedicated server: there is no GUI to measure. 0.0.11 changed the server default from 195
  to 62 characters (`ServerTableWidth`, still used as the server line width), because a
  195-column table would wrap on every client. 62 is the common measured width of the ARC
  terminal window.
- `tabletest` verified the measurement on screen: a ruler numbered every 10 columns of
  exactly the computed width, then one marker line of exactly that width and one of width+1,
  so the wrap point was visible just above the input box.

## Layout rules that were used

- Borders `+---+` and `|`, plain ASCII. Cells wrapped on words, padding ignored the colour
  tags (`VisibleLength` = length without tags).
- Compact fallback: below 24 characters (`MinTableWidth`) every table became
  `label : value` lines. Radio replies (chat, proportional font) always used the compact form
  at 80 characters (`RadioWidth`) and, in 0.0.11/0.0.12, without colour.
- A one-row table that did not fit was transposed into a two-column Field / Value table.
- Column headers were short abbreviations (`Temp`, `Fis`, `Turb`, `Cond`, `HeatP`, `Term`,
  Hungarian `Hő`, `Hasad`, `Hővéd`, `Kond`) so that the Hungarian text fit at width 62. This
  is what 0.0.13 removed: the replies now use full words.

## Colours (unchanged in 0.0.13)

Vanilla `Terminal.ShowOnDisplay` runs `RichString.Rich` on every line, so the
`‖color:#RRGGBB‖...‖color:end‖` markup works. Headers `#66CCFF` (cyan), OK `#33CC33` (green),
warning `#FFD800` (yellow), error `#FF3333` (red). Plain text stays the fixed default lime
50,205,50. The serialized `Terminal.TextColor` is never written.

## Line budget and history cap

- Vanilla `Terminal` keeps the newest 60 history lines (`private const int MaxMessages = 60`,
  inlined). ARC 0.0.12 raised it to 150 for ARC terminals with a transpiler (60 if the patch
  is not applied; never above 200).
- Every output aims at 40 lines or fewer (`TargetMaxLines`); above 40 a warning goes to F3.
  The hard max is 50 (`HardMaxLines`): a longer output is cut at min(50, cap) with a notice.
- Wrapping counts: one history entry is one line, and a line wider than the text area wraps
  on screen, so everything is wrapped to the measured width before it is written.
- One history line is at most 200 characters (also the per-event string in multiplayer).

## Measured line counts (table layout, 0.0.11 / 0.0.12)

Offline harness (`D:\Barotrauma\agent-tools\arc-0012\Measure`) over widths 20, 24, 30, 40,
50, 62, 80, 120, 195 and radio, English and Hungarian. Scenarios: 1 reactor + 2 batteries,
2 + 4, 4 + 6 with a missing-wiring reactor, no power, protection lock, output limit and long
battery names, and an extreme 6 + 8.

At the common width 62:

| Output | EN | HU |
|---|---|---|
| `status` (1 to 2 reactors) | 23 to 27 | 23 to 27 |
| `status` (4 reactors, worst case) | 36 | 35 |
| `help` | 11 | 13 |
| `help <topic>` | 13 | 13 |
| `help <command>` | 14 | 14 |
| `log` (50 events, trimmed to fit) | 39 | 39 |
| `on` (rod table) | 7 | 7 |
| `tabletest` | 28 | 28 |

Realistic worst case (width 40 or more, or radio, up to 4 reactors / 6 batteries): `status`
50 (EN, width 40) / 47 (HU), `help` 15 / 16, `help <topic>` 21 / 22, `help <command>` 20 / 21,
`log` 40, `on` 7, `tabletest` 28 / 29.

Narrow widths: between 20 and 40 characters, the extreme `status` cases went over the
50-line hard max (4 reactors at width 20: 63 to 64 lines, at width 24: 54 to 55; 6 reactors
at width 24: 70 to 71, at width 30: 61 to 62, at width 40: 58 to 59) and were cut with the
notice. Worst over all widths: `status` 83 (EN) / 86 (HU) at width 20 with 6 reactors,
`help <topic>` 38, `help <command>` 34, `tabletest` 36 to 37.