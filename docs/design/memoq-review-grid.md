# A review grid and "Send to memoQ"

Design note, 20 December 2026. **Michael answered all four open questions the same
evening (see the end); not yet approved for building.** It comes from a design
conversation with Michael the same evening, and every fact below was checked that
day: in this repository, with REA in memoQ 12.7.22's own files, and live in memoQ 12
on a scratch project. Nothing is built.

## The idea, and what it became

Michael's idea: give Supervertaler for memoQ its own CAT grid, tied to whatever
document is open in memoQ. Claude Desktop (or ChatGPT) reads and writes that grid,
the way Supervertaler for Trados lets it read and write Studio's grid. One click
then sends everything into memoQ.

What it became: a **review grid**, not a second editor. The grid shows memoQ's live
rows with Claude's staged translations beside them. The translator reads and
corrects Claude's work there, sends it to memoQ with one click, and
confirms rows **in memoQ**, which stays the only place a row is finished.

Why not a full second editor: two editable grids drift apart, work typed in ours
is lost if it never reaches memoQ, and a full editor is large. Workbench's grid
alone is about 11,000 lines of Python, and none of it can be reused in this C#
program.

**Direction after the live tests (decided by Michael, 20 December, late evening):
the grid is where the translator works; memoQ is only for the last stage.** The
tests below showed that changes to filled rows can reach memoQ too, so the grid is
no longer limited to reviewing drafts. The translator translates and revises in
Supervertaler's grid with Claude beside it; memoQ is used at the end to confirm
(Confirm and Update, Ctrl+Shift+U, which also writes the TM), run QA and export.
Consequences:

- **Send to memoQ resets the whole document**, not ranges: Change segment status
  with Active document, All rows, Not started, then Pre-translate with Active
  document, Supervertaler pressing OK in both after its checks. Statuses in memoQ
  do not matter until the last stage, and rows with nothing staged keep their text
  (tested). No jumping, no selecting, no runs. Every send warns that it resets the
  status of every row in the document (Supervertaler cannot see statuses, so it
  cannot tell a reviewed document from a fresh one).
- **No status changes before Pre-translate is known to be acceptable** (Michael,
  21 December 2026, after a real job: 704 of 1,865 rows confirmed and 12 TMs
  selected in Pre-translate, where the send would have reset every row and only then
  stopped). The order is now: (1) open Pre-translate, set Active document, check MT
  on and fragment assembly off, and when any TM or LiveDocs corpus is selected open
  "Select TMs and LiveDocs corpora...", press both "Deselect all" links and OK, and
  read the count back as 0/0; then Cancel; (2-3) reset the statuses; (4) open
  Pre-translate again and do all of (1) again, since memoQ reopens it with the
  project's saved choices; (5) OK. Anything that cannot be put right in (1) stops the
  send with no row changed (the TM choice may be, see below).
- **The TM choice outlives Pre-translate's Cancel.** In memoQ's code (MemoQ.Project
  12.7.22, read with REA) the project's choice is written in one place only:
  `PreTranslateAndStatisticsController.ExecutePreTranslationAndStatistics` sets
  `ProjectPreferences.PreTransResourceFilter` and saves `Preferences-project.xml`
  after Pre-translate's OK; the selector's OK changes a fresh copy held by the open
  dialogue. Yet a live check on 21 December 2026 (deselect, selector OK, Pre-translate
  Cancel, reopen) showed the deselection kept, and the live result wins. So once the
  selector's OK has gone in, every message the send ends with says Pre-translate now
  has no TMs or corpora for the project, including a stop before any row changed.
  "TMs: All" is its own mode: no filter stored, meaning every TM of the project,
  later ones included. The selector always stores an explicit list (ticking every TM
  stores those TMs), so the selector cannot bring "All" back. Supervertaler does not
  restore them: memoQ holds the preferences in memory and would overwrite a file
  edit, and pressing Select all would choose more than the translator had.
- **Only the exact text "TMs: 0, LiveDocs corpora: 0" means none.** memoQ shows
  "TMs: All, ..." for a project with TMs and no stored choice, its default. The first
  check read only the digits, so "TMs: All, LiveDocs corpora: 0" passed as none (live
  run of 21 December 2026, stopped by luck before the reset; on main since 3807516 it
  would have pre-translated with every TM). `SendChecks.NoTmsOrCorpora` is now a
  whitelist; "All", any number, other text or another language means deselect, and
  after deselecting anything but the exact text stops the send.
- **Wait for memoQ between dialogues.** In the same run the next ribbon press came
  14 ms after Pre-translate's posted Cancel; memoQ's main window stayed disabled and no
  dialogue owned by it appeared for 15 s. Likely cause: WinForms' `ShowDialog()` takes
  the thread's active window as owner, and with memoQ not in front there is none, so the
  dialogue has no owner. Before every ribbon press the send now waits until the main
  window answers `WM_NULL`; a dialogue is also found when it is an unowned WinForms form
  on the main window's thread; and when none is found, editor.log lists memoQ's visible
  windows.
- **Which window is the dialogue.** While memoQ's main window is disabled, the
  candidates are its visible, enabled windows owned by the main window, then those on
  its thread with no owner. A named WinForms form wins (memoQ's dialogues all have a
  name), then a Windows message box (always foreign: the send stops), then a WinForms
  form with a title bar. Anything else is passed over and logged with its class,
  owner, place and styles: in the live run of 21 December 2026 (e15e647) a nameless
  WinForms window owned by the main window sat above the Progress window and was taken
  for the dialogue, so Progress was never seen and each step ended only after 15 s of
  quiet. A window the send cannot name counts as memoQ being busy until it closes,
  within the step's limit (25 minutes for Pre-translate); "finished" after 15 s
  applies only when no window at all is up. It used to be stopped for after a minute,
  which would have ended a long Pre-translate whose Progress was not recognised.
- **Never open a dialogue with UI Automation's Invoke.** Measured live on 21 December
  2026: an Invoke that opens a modal dialogue does not return while the dialogue is
  open, and meanwhile memoQ answers no UI Automation request from any process (the
  selector's tree took 3 s to give one element; opened by hand, 41 elements in
  470 ms). Win32 reads and posted `BM_CLICK`s were unaffected. So the ribbon buttons
  (Pre-translate, Change segment status) and Pre-translate's TM link
  (`llSelectTMsAndCorpora`, a WinForms LinkLabel, right-aligned in a 240 x 17 label)
  are clicked by posted mouse messages: a helper process reads the button's or link's
  rectangle while no dialogue is open, converts its middle into the owning window's
  own pixels (the window's rectangle read through UI Automation and in its own pixels
  gives origin and ratio, so memoQ's system awareness on a 125% screen is covered),
  and posts move, down and up from a thread in the window's own DPI awareness:
  Windows rescales a posted mouse message's coordinates otherwise (measured offline:
  50,20 arrived as 62,24). Nothing waits on memoQ. Pre-translate's Cancel is `bCancel`.
- **The TM selector is WPF** (`PreTranslateTMAndCorporaSelectorForm`, one
  ElementHost), none of it with an automation ID. "Deselect all" is a TextBlock inside
  a Hyperlink named " " (memoQ's `LinkLabelEx`), so the Hyperlink above it is invoked;
  OK is a WPF Button "_OK", whose Invoke WPF queues and which closes the dialogue.
  Invoke is safe here because neither opens a dialogue. A helper walks the raw view
  from the WPF window (at most 600 elements, 25 levels), presses both "Deselect all"
  in one go (the same two presses for 1 TM or 12), then reads every check box back
  and presses OK only when none is ticked; the count is then read back as exactly
  "TMs: 0, LiveDocs corpora: 0".
- **Ranges are kept for later**, for translators who also confirm in memoQ as they
  go or who work on documents others have reviewed. The mechanics are proven below.
- **Edits made in memoQ must not be lost.** Before sending, any row whose memoQ
  text changed since it was staged ("changed in memoQ") is taken into the grid, or
  the send stops and asks; otherwise the whole-document send would put the older
  text back.
- Editor features in the grid (find and replace, filters, termbase hits, the
  translator's own typing) weigh more than in a review grid, and so does scale: a
  5,000-row document must stay smooth.

## What memoQ lets us do (checked 20 December 2026)

**Reading: already built.** The live link (`src/Supervertaler.MemoQ.Preview`,
memoQ's Preview SDK) sends every paragraph's source and target, every edit, and
the cursor position. `LiveRows` splits paragraphs into grid rows. A row's inline
tags are known only once memoQ has asked the plugin about that row
(`CaptureStore`), for example after one Pre-translate.

**Writing: only through memoQ asking us.** Staged translations (`stage_translations`,
`Core/StagedTranslations.cs`) reach a row when memoQ asks the plugin for it:
during Pre-translate, or when the cursor lands on the row.

**No other local route exists** (REA, 20 December, memoQ 12.7.22):

- memoQ's "Desktop API" (`MemoQ.Desktop.Client.MQServer.dll`) is memoQ desktop
  calling a memoQ **server** under `/memoqdesktopapi`, with a server login. Nothing
  on the desktop listens on it, and it cannot reach local projects or the editor.
- memoQ desktop's only local listener is the Preview service we already use. Its
  operations read content and go to a segment; none writes.
- The command line (`/project`, `/document`, `/segment`) only opens a segment. No
  COM automation. The add-in interfaces give no editor access.
- The ribbon (DevExpress XtraBars 14.1) is not visible to Windows accessibility
  (checked live: the window's whole UI Automation tree is 24 panes and the status
  bar), so its buttons cannot be pressed by name.

**Pre-translate can be started by a keyboard shortcut** (proven live). Its command,
`PreTranslateAll`, can be bound in Options > Keyboard shortcuts; it ships with no
key. Michael bound **Ctrl+Alt+Shift+P**, which no default shortcut uses. A test
script brought memoQ to the front and sent the key, and memoQ opened its
"Pre-translate and statistics" dialogue. Michael pressed OK, and the row that had a
staged translation was filled, which the live link then confirmed. Bridge mode was
on, so nothing went to the API and the other rows were left alone.

**Jumping to a row does not write it** (proven live). `go_to_segment` moved memoQ's
cursor to the staged row, memoQ asked the plugin for it, and the staged text became
the top hit in Translation results, but the row stayed empty, even though
"insert MT automatically" (`AutoInsertMT` in `Preferences-lookup.xml`) is on.

**Pre-translate never replaces a row that already has text** (proven live, same
evening). Row 2 held a translation; a different one was staged for it and
Pre-translate run on the active document with the default options. memoQ did not
even ask the plugin for row 2 (`timesServed` 0), and the row kept its old text.
The dialogue has no overwrite option: its tabs are Scope and lookup (Project,
Active document, Open documents, From cursor, Selection), Confirm/lock (confirms
or locks only by TM match rate, never MT), Versioning and Statistics. On its own,
then, Pre-translate fills empty rows only.

**But a row reset to Not started IS replaced** (proven live, same evening, Michael's
idea). memoQ's **Change segment status** (Preparation ribbon; scope Project / Active
document / Open documents / From cursor / Selection; "All rows in scope" or only rows
with chosen statuses; new status Not started / Pre-translated / Edited) set row 2 from
MT to Not started **and kept its text** (status bar: Not started 12, MT 0). memoQ
fetched the newly staged text at once (it became hit 1 in Translation results). The
next Pre-translate replaced the row's old text with the staged one, status MT again.
So **changes to filled rows can reach memoQ in bulk**: reset their status, then
Pre-translate. This moves the grid much closer to a full editor.

Still to settle before relying on it:

- **Which rows get reset.** "All rows in scope" would also strip confirmed rows of
  their confirmation. The status filter lists Translator/Reviewer 1/Reviewer 2
  confirmed, Pre-translated and Edited, but **not MT**, so MT rows can only be reached
  with "All rows" or Selection. Resetting only the rows the grid changed needs either
  Selection (selecting those rows by keystrokes) or a per-row reset after
  `go_to_segment`.
- ~~What happens to reset rows with nothing staged~~ **They keep their text** (tested
  20 December, bridge mode on): row 3 held the translator's own text with nothing
  staged, the whole document was reset to Not started, and after Pre-translate row 3
  still held it. Row 2, reset with its staged text already in it, also stayed the same.
  They are left as Not started, so the reset should still be limited to the rows that
  change, or every untouched row loses its status.
- **Selection respects a filtered view** (tested 20 December). Advanced filters, Status
  tab, Machine-translated only, showed just row 2; Edit > Select All Segments; Change
  segment status then offered **Selection**, and setting it to Edited changed only
  row 2 (status bar afterwards: Ed 1, MT 0, Not started 11; row 3, hidden by the
  filter, kept Not started). So a filter plus Select All plus Selection scope resets
  exactly the rows the filter shows. The Advanced filters Status tab has the statuses
  Change segment status's own filter lacks (Machine-translated, Pre-translated below
  100%, Rejected and more). Recommended first version: filter to unconfirmed rows
  (Not started, Edited, Pre-translated, Machine-translated), Select All, reset with
  scope Selection; confirmed rows are never touched.
- **Advanced filters cannot be opened by shortcut** (checked 20 December against
  memoQ 12's full shortcut cheat sheet, exported by Michael). Translation document
  has Select All Segments (Ctrl+Shift+A), Change Segment Status, Clear Translations,
  Create View and Views, and "Filter for Selected Text / Clear Text Filter"
  (Ctrl+Shift+F, a text filter only), but no command for the Advanced filters
  window. So the filter step is the translator's (the funnel button in the grid
  toolbar), unless memoQ keeps the last filter so that one click and Enter repeat
  it; not yet checked. Rows that actually need resetting are only those with
  status **MT or Edited** that the grid changed: Not started rows are filled anyway
  and Pre-translated rows are replaced without a reset when TMs are deselected.
  Change segment status's own filter covers Edited but not MT. memoQ does not keep
  an Advanced filter once the view is switched back to All rows (checked).
- **No filter needed: Shift+Down selects rows** (checked by Michael, 20 December).
  With the cursor in a row's target, Shift+Down extends the selection to the next
  row, and Change segment status then offers **Selection**. So Supervertaler can
  select exactly the changed rows itself: `go_to_segment` to the first row of a run,
  Shift+Down once per further row, Ctrl+Alt+Shift+C (Selection, Not started; the
  translator presses OK). Scattered rows mean one run, and one OK, each, so this
  suits a moderate number of changed MT/Edited rows; for a whole document, the
  filter route (translator sets the filter, Supervertaler does the rest) remains.
  The dialogue's options are saved in
  `C:\Users\<you>\AppData\Roaming\MemoQ\Preferences-segmentstatus.xml`
  (`ChangeSegmentStatusOptions`: `AllRowsInScope`, the five status filters, and
  `NewTranslationState`, 0 = Not started), so the new status is remembered and the
  preflight check can read it. The scope is not in that file, but **memoQ
  preselects Selection when rows are selected** (checked by Michael: two rows
  selected with Shift+Down, Ctrl+Alt+Shift+C opened on Selection and Not started).
  So the translator only presses OK.
- **The grid does not know a row's status.** The live link carries text only, and
  memoQ reports a row's status to the plugin only when it asks about that row. So
  the grid cannot pick "MT or Edited" rows. It does not need to: it resets every
  row whose text it is changing (filled rows only), and runs are made only of
  consecutive changed rows, so an unchanged row, confirmed or not, is never
  selected. A confirmed row the translator chose to change is reset on purpose and
  comes back as MT, to be confirmed again in memoQ.

**Full rehearsal from outside memoQ, 20 December** (scripts, not product code):
staged a new text for row 2 only; `go_to_segment` to row 2; a script brought memoQ to
the front and sent Shift+Down once and Ctrl+Alt+Shift+C; Change segment status opened
with rows 2 and 3 selected, scope Selection, Not started; Michael pressed OK (status
bar: Not started 12). The script then sent Ctrl+Alt+Shift+P; **Pre-translate opened
with scope Selection too**; Michael pressed OK. Row 2 received the new text; row 3,
selected but with nothing staged, kept its text. Everything but the two OK presses
was done from outside memoQ.

Consequence for several runs: Pre-translate picks Selection while rows are selected,
so a single Pre-translate after resetting several runs would cover only the last run.
Either Pre-translate each run straight after its reset (two OKs per run), or clear the
selection first and confirm Pre-translate then offers Active document (not yet
checked).

**Decided by Michael, 20 December: Supervertaler presses OK in Change segment
status itself.** Making the translator confirm each reset is pointless, since the
dialogue only resets rows Supervertaler selected and their text stays. Before
pressing Enter it checks `Preferences-segmentstatus.xml` (New status Not started,
All rows in scope) and that the dialogue that opened is Change segment status; if
either is not so, it stops and leaves the dialogue to the translator. Scattered rows
then cost the translator nothing.

**Later the same evening Michael extended this to Pre-translate: Supervertaler
presses OK in both dialogues**, superseding the earlier "leave OK to the
translator". Before pressing OK in Pre-translate it checks memoQ's saved options:
`Preferences.xml` (MT on, no locking or confirming after pre-translation),
`Preferences-project.xml` (Supervertaler selected as the project's MT plugin, and no
TM selected for Pre-translate), and that the window that opened is "Pre-translate
and statistics". Any doubt and it stops, leaving the dialogue open for the
translator with a message saying why. Send to memoQ is then one click in
Supervertaler.

**Send to memoQ, as it now stands** (TMs deselected for Pre-translate once per
project; both shortcuts bound once):

1. For each run of rows the grid changed whose memoQ status is MT or Edited: jump to
   the first row, Shift+Down to the last, Ctrl+Alt+Shift+C, Supervertaler presses OK
   after its checks.
2. Ctrl+Alt+Shift+P once (with the selection cleared first, or once per run; see
   above), Supervertaler presses OK after its checks. Empty, Not started and
   Pre-translated rows need no step 1.
3. The grid checks every row through the live link and marks anything that did not
   land.
- **TM matches win** (tested 20 December). A new TM, TEST-TM, held "TM-tekst voor
  rij 2" for row 2's source; Claude's text was staged for the same row; the document
  was reset to Not started and Pre-translated with the default "Exact TM or corpus
  match". Row 2 got the TM text (101%, status Pre-translated), not Claude's. As the
  dialogue says, MT is used only "if there is no TM or corpus match". So:
  - After sending, the grid must mark such rows *memoQ used a TM match instead*
    (found by comparing the live target with what was staged), and leave the choice
    to the translator.
  - **With TMs deselected, Claude's text lands, even over a Pre-translated row**
    (tested 20 December; Michael's usual practice). In the Pre-translate dialogue,
    Select TMs and LiveDocs corpora..., Deselect all, OK. Row 2, still Pre-translated
    from the 101% TM match and NOT reset, received the staged text (status bar
    afterwards: MT 1, Pre 0). So a Pre-translated row needs no reset; MT and Edited
    rows still do.
  - memoQ keeps the TM choice per project in
    `C:\Users\<you>\AppData\Roaming\MemoQ\Preferences-project.xml`
    (`PreTransResourceFilter` / `TMFilter`, keyed by project guid; an explicit choice
    lists `TMLanguageFilter` entries). After the deselection the scratch project's
    entry has an empty `TMFilter`, but the dialogue showed "TMs: All" with an empty
    filter earlier too, so whether empty means "none" or "all" is not settled.
    **memoQ does remember the deselection:** reopening Pre-translate showed TEST-TM
    still unticked, while TEST-TM stayed the project's working TM (so confirmed rows
    still go into it and grid lookups still show its matches). Most likely an
    entry's `TMFilter` lists the TMs Pre-translate uses, empty meaning none, and a
    project with no entry uses all; another project with a TM chosen for
    Pre-translate lists it explicitly. Confirm by ticking it again and reading the
    file before the preflight check relies on it.
- ~~Whether Change segment status takes a keyboard shortcut~~ **It does** (checked
  20 December): "Change Segment Status..." under Translation document in Customize
  memoQ shortcuts. Michael bound **Ctrl+Alt+Shift+C**; it is saved in the active set as
  `<Id>ChangeSegmentStatus</Id>`, KeyCode 67, `Ctrl+Shift+Alt`, so the app can read it
  just as it reads `PreTranslateAll`. Send to memoQ can therefore open both dialogues.
- **Per row, Ctrl+A then Delete** (Michael) empties a row; whether Pre-translate then
  counts it as empty or as Edited is untested.

**memoQ remembers the last Pre-translate options** in
`C:\Users\<you>\AppData\Roaming\MemoQ\Preferences.xml` (`PreTransMT`,
`PreTransLockPretranslated`, `PreTransSegmentsToConfirm`,
`PreTransExpectedStateAfterPretranslation` and others) and, per project, which MT
plugin it uses (`PreTransSelectedMTPlugins` in `Preferences-project.xml`).

**The visible rows can be read from outside.** Each row on screen is a Windows
RichEdit box that answers `WM_GETTEXT` (tags show as U+FFFC). Only the dozen or so
rows on screen, so the live link stays the source; this is not used in the design.

## The design

### 1. The grid

A new view in the Supervertaler for memoQ window (`src/Supervertaler.PromptEditor`):
the middle column switches between **Prompt** and **Grid**, the chat stays on the
right, and **Pop out** detaches the grid into its own window, as the chat's does:

| # | Source | In memoQ now | Staged (editable) | State |
|---|---|---|---|---|

- **Rows** come from the live link, laid out by `LiveRows`, for the document the
  cursor is in. Without the live link the view says so and shows nothing: no
  guessing from captured requests.
- **In memoQ now** is the live target, read-only, updated as the translator types
  in memoQ.
- **Staged** is what Claude (or the translator) has staged for the row. Editing a
  cell restages that row by its part id, with the row's own tags.
- **State**, one of: *nothing staged*; *waiting* (staged, not yet in memoQ);
  *landed* (memoQ's target equals what was staged); *changed in memoQ* (it landed,
  then the translator edited it in memoQ); *tags not placed*; *not delivered*
  (memoQ refused it, with the reason).
- **Filter**: all rows, or only rows that need attention (waiting, tags, not
  delivered).
- **Clicking a row** moves memoQ's cursor there (`go_to_segment`), so the two grids
  stay in step. That is all a click does in memoQ.
- Inline tags are shown as short markers, as the chat shows them. The grid never
  lets the translator delete or reorder a tag by accident; a staged text whose tags
  differ from the source's gets *tags not placed* before it is sent.

The view is **virtual**: it draws only the rows on screen, so a 5,000-row document
(the `CaptureStore` limit per document) scrolls as smoothly as a 20-row one.

### 2. Staging survives a restart

Today staging lives in memoQ's memory and a memoQ restart empties it. A grid people
work in cannot lose work that way. Staged pairs are written to disk per document
(`<Supervertaler data folder>\memoq\staged\<document guid>.json`), keyed as now
(part id, sentence, tagged source), and read back when memoQ starts. A pair whose
source no longer matches the live row (the document was edited or re-imported) is
shown as *source changed* and never delivered. Written atomically (temporary file,
then rename), so a crash mid-write leaves the previous file whole.

### 3. Send to memoQ

One button, **Send to memoQ**, enabled when at least one row is *waiting*:

1. **Check memoQ's saved Pre-translate options** and refuse, with a plain reason,
   when they would do harm: rows locked or confirmed after pre-translation, MT off,
   or Supervertaler not selected as the project's MT plugin. Refuse too when bridge
   mode is off and unstaged rows would go to the API, unless the translator says
   that is what they want.
2. **Check memoQ is ready**: running, its main window enabled (no dialogue open).
3. **Bring memoQ to the front and send the shortcut** (Ctrl+Alt+Shift+P by default;
   the translator can record another). If memoQ did not come to the front, send
   nothing.
4. **Check that the "Pre-translate and statistics" dialogue opened.** If not, say
   so: the most likely cause is a shortcut not bound, or bound to another key.
5. **Press OK after the checks.** *First decided as "leave OK to the translator";
   changed by Michael later on 20 December 2026: Supervertaler presses OK in both
   dialogues* (see "Decided by Michael" above for the checks it makes first).
6. **Watch the live link** and update each row's state as memoQ fills it. When
   Pre-translate is done, show a one-line summary: *12 landed, 1 not delivered (tags),
   0 waiting*.

Keys go to whichever window is in front, so the button sends them only straight
after the translator clicked it, and only after step 3 confirmed memoQ is in front.

The first time, the view explains how to bind the shortcut (Options > Keyboard
shortcuts > Pre-Translate...) and offers a **Test** that opens the dialogue and
nothing more.

### 4. What Claude gains

Nothing new is needed on the MCP side: `get_segments`, `stage_translations` and
`compare_staged_to_grid` already do the work. The gain is for the translator, who
now sees Claude's work in a grid as it arrives, can correct it before it reaches
memoQ, and sends it with one click. One small addition is worth having: a tool, or a
`get_staged` field, that tells Claude which staged rows the translator has edited in
the grid, so it can learn from the corrections.

## Limits and risks

- **Rows are filled, not confirmed.** Pre-translate leaves them as pre-translated or
  machine-translated; the translator confirms in memoQ. By design.
- **memoQ decides which rows Pre-translate touches.** Rows already translated,
  confirmed or locked are normally left alone, and a good TM match beats an MT hit,
  depending on the options in the dialogue. memoQ's own documentation pages on this
  could not be reached; to be checked in memoQ before writing the user help.
- **Two grids.** The translator can edit a row in memoQ after staging. The grid shows
  *changed in memoQ* and never sends over it: Pre-translate does not overwrite a row
  the translator has worked on, and staging for that row is withdrawn.
- **The keystroke route depends on memoQ's behaviour**, not a documented interface.
  A memoQ update could rename the dialogue or change focus rules. Each step checks
  its result and stops with a message rather than carrying on blind.
- **Paragraphs versus rows.** The live link works in paragraphs; a paragraph memoQ
  splits into several rows has known row boundaries only after memoQ has asked about
  them. The grid shows such a paragraph as one row with a note until then.
- **memoQ server projects** were not tested. Pre-translate permissions there may
  differ.

## Size

A rough guide, not a promise:

- Grid view with live rows, staged column, states and filter: the largest part.
- Staging saved to disk, with the *source changed* check: small.
- Send to memoQ (option check, shortcut, dialogue check, live summary): small to
  medium.
- Help page and the shortcut walkthrough: small.

Together, perhaps a few weeks of work, against months for a full second editor.
Scale assumption to test against: designed for 5,000 rows per document; to be tested
at 20 (scratch project) and at a real job of 1,000+ rows.

## Open questions for Michael

1. ~~Should Send to memoQ ever press OK itself?~~ Answered 20 December: first no;
   later that evening, yes, in both dialogues, after its checks (see step 5).
2. ~~Can the translator edit staged cells?~~ Decided by Michael, 20 December: yes,
   **editable**. Each edit restages the row and is recorded, so Claude can see what
   the translator changed (see "What Claude gains").
3. ~~Where does the grid live?~~ Decided by Michael, 20 December: in the **middle
   column** of the Supervertaler for memoQ window (where the prompt editor is now),
   with a switch at the top between **Prompt** and **Grid**, and a **Pop out**
   button like the chat's, so it can be detached to another screen. The chat stays
   in the right-hand column beside it.
4. Should the shortcut be fixed at Ctrl+Alt+Shift+P (simpler help), or recordable?
   *Found 20 December:* neither is needed. memoQ names the active shortcut set in
   `C:\ProgramData\MemoQ\Resources\Opt-KeyboardShortcuts2.xml` (a `ResourceRef`
   with Guid and Name, here "Default - copy"), and the set itself is a plain XML
   `.mqres` in the local resource folder (here
   `C:\Users\mbeijer\SynologyDrive\Software\memoQ\Resources\Local\KeyboardShortcuts2\`),
   where Michael's binding reads `<Id>PreTranslateAll</Id>`, KeyCode 80,
   `Ctrl+Shift+Alt`. So the app reads whatever key the translator bound, and
   when none is bound it shows how to bind one (suggesting Ctrl+Alt+Shift+P).
   The installer should NOT write a shortcut set: the default set is read-only in
   memoQ, so it would have to create or edit the translator's own copy and make it
   active, which overrides their customisations and needs memoQ closed.
   Recommendation; not yet decided by Michael.

## Reading memoQ's dialogues (checked 20 December, late)

UI Automation finds Change segment status and lists every option by name (Active
document, Selection, Not started, OK, ...), but memoQ draws the controls itself, so
whether an option is ticked cannot be read. The settings file stores the "What to
change" and "New status" options but not the scope, and the scope is not reliably
Active document: with the cursor moved by `go_to_segment` after an earlier Shift+Down
selection, memoQ still preselected **Selection** (rows 2 and 3 stayed highlighted).

So the whole-document send must **set** the scope rather than trust it: UI Automation
gives the "Active document" option's position, and Supervertaler clicks it before
pressing OK (the same for Pre-translate's scope). **Tested the same evening:** with
Selection preselected, a script found "Active document" by name, clicked its position
(UI Automation's rectangle, DPI-aware process), and a picture of the dialogue showed
Active document ticked, All rows in scope and Not started. Pressing nothing else.
Because ticks cannot be read through UI Automation, the check before OK can be a
picture of the dialogue: the radio button's centre is blue when ticked. Pre-translate's
scope still to be tried the same way; until then Send to memoQ presses OK in Change
segment status only.

**Whole-document send, tested end to end the same evening.** Change segment status
with Active document set by click, Michael pressed OK: all rows Not started, text kept.
A new text was staged for one row only; Pre-translate opened, Supervertaler clicked
Active document, and the dialogue showed "TMs: 0, LiveDocs corpora: 0" and "MT
requests: 1" (exactly the one staged row: a figure Supervertaler can read as a check
before OK). Michael pressed OK. The staged row received its text; every other row,
including Claude's earlier and Michael's own texts, kept its text.

**Why the Progress window stays open.** After Pre-translate memoQ shows a window
titled "Progress" with a "Close on finish" box (ticked) and a Close button. It stayed
open because the run ended "with some warnings": memoQ's log
(`C:\Users\mbeijer\AppData\Roaming\MemoQ\Log\MemoQLite.log`) shows the plugin
throwing "No staged translation for this segment..." (an MTException) for every row
with nothing staged. In bridge mode that is deliberate, to make a forgotten row
visible; in a whole-document send most rows have nothing staged on purpose, so it
turns every send into warnings. To change when building: during a Send to memoQ the
plugin returns no result quietly for rows the grid did not stage (the grid's own
check afterwards reports rows that did not land), and keeps the error for ordinary
Pre-translate use. Supervertaler can also close the "Progress" window by name.

**One-click send, nobody pressing anything, tested the same evening.** A new text
staged for row 6; then, all by script: Ctrl+Alt+Shift+C, click Active document, click
OK; Ctrl+Alt+Shift+P, click Active document, click OK; close the "Progress" window.
Row 6 received the text, and rows 2, 3, 4 and 5 kept theirs. Lessons for the build:

- **Click a dialogue only once it is in front.** A first attempt clicked where the
  Progress window was, but that window was behind another program, so the click
  landed in the other program. Shortcuts are sent only after memoQ is confirmed in
  front, and the dialogues they open are in front; a window left over from earlier
  is closed with a close message (WM_CLOSE), not a click.
- **A leftover Progress window blocks the next send** (memoQ's main window is
  disabled while it is open). Send to memoQ closes it first, by name.
- Coordinates come from UI Automation in physical pixels; the clicking process must
  be DPI-aware (the ThinkPad runs at 250%).

## Build plan (approved by Michael, 20 December 2026)

Each step ships on its own and is useful alone; later steps build on earlier ones.

1. **Plugin: quiet unstaged rows during a send.** The MT plugin returns no result,
   without an MTException, for rows the grid did not stage while a Send to memoQ is
   running (a flag the companion window sets over the existing bridge); ordinary
   Pre-translate keeps the error. Small; lets the Progress window close by itself.
2. **Send to memoQ, as a button in the companion window**, before any grid exists:
   reads the active shortcut set (both bindings present?), checks the settings files
   (MT on, no confirm/lock, Supervertaler the MT plugin, no TM selected for
   Pre-translate), closes a leftover Progress window, then reset and Pre-translate
   with Active document clicked, a picture check of the ticks, "MT requests" read,
   OK pressed, Progress closed. Any check failing stops with a plain message and
   leaves the dialogue to the translator. A first-run setup page explains the two
   shortcuts and the TM deselection. Useful at once with today's staging.
3. **Verification after a send:** every staged row compared with the live link;
   rows that did not land listed with the reason (TM match, tags, locked).
   *Built 21 December (branch claude/memoq-send-verify).* The plugin remembers, at
   `/v1/send/begin`, the last translation request before the send and the document
   the cursor is in; `CaptureStore.Row.LastAskedBatch` says whether memoQ asked
   about a row after that. `StagingVerdict.ForSend` reuses `LiveRows.For` and
   `Lands` (the compare_staged_to_grid comparison) and gives each staged row that
   did not land one reason: `tags` (withheld), `not_asked` (locked, filtered,
   or otherwise never requested: memoQ tells a plugin nothing about such rows, so
   "locked" and "left out" cannot be told apart), `not_delivered`, `empty`,
   `differs` (changed since, or memoQ kept its own match). Companion-only route
   `GET /v1/send/verify?token=`; `Send\SendVerification` looks every 0.5 s until
   all have landed, or the live link has been quiet 3 s and two looks agree, at
   most 30 s, logging each look (the lag measurement).
   Rows are named by their opening words, never numbered: the live view's
   paragraphs are not memoQ's rows (a line-break tag makes one row two
   paragraphs; the first live run said "Row 13" in a 12-row document), and memoQ
   gives a plugin no document-wide position (SegmentIndex is within a batch).
   A staged row no paragraph holds is looked for across up to three paragraph
   breaks, compared without spaces. After the message, the companion brings
   memoQ to the front itself (`UiaMemoQWindows.BringMemoQForward`).
   Linear in the document,
   tested at 10,000 rows (`tools/send-verify-test.ps1`). `LiveRows.Build` used to
   scan every row sharing a paragraph position's first six characters (5,000 rows
   that all begin alike: 0.14 s, 10,000: 0.63 s); since step 4 it tries each
   length such rows come in instead (0.02 s and 0.05 s).
4. **The grid, read-only:** middle column, Prompt/Grid switch, Pop out; memoQ's live
   rows with staged text beside them; virtualised for 5,000 rows; clicking a row
   moves memoQ there.
   *Built 21 December (branch claude/memoq-grid-readonly), after Michael saw the
   pictures (`tools/grid-picture.ps1`, `dist\grid-pictures\`).* Decisions, his:
   - No row numbers (as in step 3). Rows are keyed by live part id and sentence.
   - A single click selects; double-click or Enter moves memoQ there
     (`POST /v1/goto` with the row's range), since a move can cost an AI lookup.
     Arrow keys never move memoQ. The grid follows memoQ's cursor (from the live
     link, free) and scrolls to it only if the previous active row was in view.
   - A row memoQ splits at a line break shows as its halves until memoQ has asked
     about it, then as one row with a return arrow at the break
     (`StagingVerdict.Items`, the walk step 3's check now shares). Likewise a
     paragraph memoQ has not asked about is one row: nothing says where its rows
     divide, and its state is that of the paragraph as a whole.
   - States: In memoQ, Waiting, Changed in memoQ (delivered, now other text),
     Tags not placed (the tag outcome recorded for the staged text now shown),
     Not delivered (staged before the last send of this document, not asked
     during it: cleared when restaged, landed, or another document is sent),
     Nothing staged. Every staged row is in exactly one count of the top line.
   - A paragraph of several rows has one target in the live view: a row that
     landed shows its own text, the paragraph's first other row shows the whole
     target, and the rows after it share that cell (no line between them).
   - Full wrap, equal columns, no scroll bar when everything fits; narrow, the
     window's Prompt tab is called Grid while the middle column shows it.

   Plumbing: `GET /v1/grid?since=<version>` (`GridRows.Build`) answers for the
   cursor's document, else the one updated last; the version joins change
   counters of the live view, the captured rows and the staging plus the last
   send, so an idle grid's answer is "unchanged" (about 1 ms). A document switch
   while rows are built is built again (three tries, then "busy"). The companion's
   `GridFeed` asks once a second on its own thread only while the grid can be
   seen, turns an answer into rows there, and the UI thread drops a snapshot
   older than the one on screen. Disconnected or erring: the last rows greyed
   under a banner; memoQ closed or no document: no rows.

   Measured (`tools/grid-test.ps1`, rows that all begin alike, the worst case):
   5,000 rows 17 ms in the plugin, 1.2 MB answer, 17 ms to build the rows,
   3 MB held, 1 ms on the UI thread plus about 30 ms to paint; 10,000 rows
   50 ms, 2.4 MB, 31 ms, 6 MB, 3 ms plus 33 ms. An idle grid: 1 ms a second.
5. **Editable cells:** edits restage the row and are recorded for Claude; "changed
   in memoQ" taken into the grid before a send.
6. **Editor features**, in order of use: find and replace, filters, termbase hits,
   QA marks. Ranges (sending only changed runs) last, if ever.

Scale: designed for 5,000-row documents; the send itself is two memoQ operations
regardless of size, but steps 3 to 5 must be tested at that size, not at 12 rows.
Risks: memoQ updates renaming dialogue titles or options (the send stops safely and
says so); a user's own shortcut set lacking the bindings (setup page).

## Later: an Assistant like Trados's (asked by Michael, 20 December)

Michael asked how far a later build could add Supervertaler for Trados's Assistant,
with its TermLens and EverTM panes, to the memoQ companion window. Checked that
evening: the **data side is already shared** in Plugin Core (`core/src/TermEntry.cs`,
the EverTM store and lookup in `core/supervault/`, e.g. `VaultLookup.cs`), and memoQ
already uses it through its own termbase plugin
(`src/Supervertaler.MemoQ.Terms/SupervertalerTBPlugin.cs`). The **panes themselves
are Trados-only** (`src/Supervertaler.Trados/AiAssistantViewPart*.cs` and related),
tied to Studio's editor events. So the work is the panes, not the lookups: show
TermLens and EverTM under the grid, driven by the grid's current row (or memoQ's
cursor through the live link when the grid is not shown). Fits best after step 5,
as step 7; whether the Trados panes can move into core to be shared is a question
for that step.

## From the REA session (memoQ Desktop API research), 20 December, late

The sibling REA session finished its memoQ 12 research (evidence:
`C:\Users\mbeijer\AppData\Local\Claude-Data\claude_pzs8sxrjxfjjc\side-session-notes\local_d0c425a8-4a0d-4278-8dc9-1f2bdc8852b8\memoq-desktop-api-rea-2026-12-20.md`).
What changes here:

- **The ribbon is reachable after all**, through Windows' COM UI Automation (the
  .NET wrapper used in this note's tests sees it as an empty box). A Pre-translate
  press without any shortcut is therefore possible: tab `rpPreparation`, first button
  of group `rpgPreparationTranslations`, pressed on its own thread (the call does not
  return while the dialogue is open). That would remove the setup step of binding
  the Pre-translate shortcut; Change segment status still needs checking the same way.
- **Language-independent control IDs**: `btnOk` in "Pre-translate and statistics";
  `progressBarAll`, `rtbMain` and `bClose` in "Progress". Use these instead of
  captions and screen clicks wherever COM UI Automation offers them; it would also
  replace the click-and-picture checks if the radio buttons have IDs and states
  there (to check).
- **Scale measured**: 834 rows captured in about 1 second; 128 staged pairs served
  181 rows in about 13 seconds; the dialogue can take 6 to 8 seconds to appear on a
  big document (wait up to 15 s, retry once). Stage in batches of 100 to 200 pairs.
- Confirms: no local API, nothing else can start Pre-translate or write segments.

For step 2 of the build plan: prefer COM UI Automation with control IDs, falling back
to shortcuts and position clicks only where IDs are missing.

## memoQ's real rows (REA, 22 December 2026, memoQ 12.7.22)

Michael's live test showed that the live view is the wrong source for a grid: it
gives paragraphs, so a longer document has rows memoQ does not have, no numbers, no
locks and no statuses. memoQ holds the real rows in two places.

**On disk:** `DocumentData.sdf` in the project folder (SQL Server Compact 3.5), table
`DocumentData` (DocumentId, Seq, RowData; blocks of 60 rows). memoQ holds it exclusively
while the project is open, so another process cannot read it then. Useful for tests:
a closed scratch project read with memoQ's own `TranslationRowImpl(ByteBuffer)` gave
12 and 834 rows, memoQ's own counts, with row 12 locked and the first rows' text and
statuses as memoQ showed them.

**In memory, the route to use:** the plugin runs in memoQ's process, where the open
document is a public type. `TranslationControl` (MemoQ.Translation.GUI.dll, a WinForms
control) has `Document` and `ActiveRowIndex`; `TranslationDocument` has `DocumentGuid`,
`AllRowCount`, `GetRowNoFilterSort(int)` and `GetRowBySegmentId(Guid, out int)`; a
`TranslationRow` has `RowID`, `Source`, `Target` and `Decoration` (`Locked`,
`TranslationState`, `MatchRate`, comments). All public (`ActiveRow` is internal: use
`ActiveRowIndex` with the document's indexer, both in the filtered order). States: NotStarted 0,
PreTranslated 1000, PartiallyEdited 2000, ManuallyConfirmed 3000, Reviewer1Confirmed
3200, AssembledFromFragments 4000, Proofread 5000, MachineTranslated 6000, Rejected 7000.

**Built on 22 December 2026:** `Core/MemoQRows.cs` reads them, `GridRows.BuildExact` adds
what is staged, `tools/grid-exact-test.ps1` tests it against a stand-in editor on a UI
thread of its own, and checks the installed memoQ for every member used. Run that
check after every memoQ upgrade. A text object is replaced when its text changes, so an
idle look compares references. There: 10,000 rows in about 120 ms, unchanged 3 ms, the
UI thread held 18 ms at most. memoQ stores a tag as U+FFFD (inline) or U+FFFC
(structural), without saying which; the row memoQ asked about supplies the numbers.

Not yet proven in the running memoQ: finding the control from inside the running memoQ; that `RowID` is the
segment id memoQ sends with a translation request (expected, to be checked); the cost
of a refresh at 5,000 rows. Rules for the build:

- Read only. Never call anything that changes a row: that is memoQ's undo, TM and
  sync machinery, and none of it is meant for plugins.
- Read on memoQ's UI thread, in short slices, never while a send is running.
- This is not a documented interface. Look the members up once by reflection; if any
  is missing, fall back to the live view and say so in the grid and the log.
- A view (`IsView`) can hold rows of several documents; test one.
