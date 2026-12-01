# Supervertaler Chat for memoQ – design

Status: **agreed** (26 Nov 2026); layout revised the same day (see "Where the chat lives"). Steps 1–4 built (step 4 without the shortcut inside memoQ; the context prompt stays in the memoQ project for now, see the hand-over note).
Branch: `claude/memoq-chat-window`. Worktree: `D:\SynologyDrive\Dev\Sv\_worktrees\memoq-chat-window\`.

## What we want

A chat window for memoQ users that does what ChatGPT Desktop and Claude Desktop do for a translator: talk
through term choices, attach files, paste a screenshot, keep past conversations, and know which memoQ
project and segment you are on. It runs on the user's own API key and model, like the rest of Supervertaler.

## Where the chat lives: inside the Supervertaler for memoQ window

memoQ gives an add-in no pane, ribbon button or menu, so the chat cannot be docked in memoQ itself. It lives
in our own program instead, the **Supervertaler for memoQ** window (the companion editor opened from memoQ's
Settings > **Edit…**, or from the Start menu).

*First built (26 Nov) as a separate "Supervertaler Chat" window. Michael expected it inside the editor window, and
asked for it to work on both a big office screen and a laptop. Revised and agreed the same day:*

- **Wide window** (the area right of the prompt tree at least 1,000 logical pixels): the chat is a column on the
  right, beside the prompt; both in view. The divider can be dragged; its width is remembered (window.txt).
- **Narrow window** (below 920 logical pixels): the prompt and the chat share the space as two tabs, **Prompt**
  and **Chat**. Choosing a prompt in the tree shows Prompt; choosing a folder, or nothing, shows Chat.
- The switch is automatic, by width in logical pixels (a laptop at 150% scaling counts as narrow), with a gap
  between the thresholds so a window on the boundary does not flicker. Nothing is lost when it switches.
- **⧉ Pop out**, at any width: the same chat moves into a small window of its own, with **Keep on top**, to sit
  beside the memoQ grid. Closing it, or **⇲ Put back**, returns it. It is not owned by the editor, so it stays in
  view when the editor is minimised; closing the editor closes it too.
- **Opening it:** the Start menu entry **Supervertaler Chat** (`--chat`) opens the editor on the chat; when the
  editor is already open, it is brought forward on the chat. In the editor: **memoQ → Chat with the AI**. Later,
  a keyboard shortcut inside memoQ will do the same as the Start menu entry.

## What the Trados chat already has (and where the code is)

Read from `D:\SynologyDrive\Dev\Sv\Supervertaler-for-Trados\`.

| Feature | Trados today | Where |
|---|---|---|
| Message bubbles, Markdown shown formatted (bold, lists, tables, code) | Yes, plain WinForms + home-grown Markdown→RTF converter | plugin: `Controls\ChatBubble.cs`, `Core\MarkdownToRtf.cs` |
| Copy, Apply to target, Save as prompt, Save to memory bank (right-click) | Yes | plugin |
| Stop a reply | Yes | plugin + core (cancellation) |
| Model quick-switch from the chat | Yes | plugin |
| Paste an image (Ctrl+V), drag and drop, paperclip | Yes, 5 images × 10 MB | plugin |
| Documents (PDF, DOCX, XLSX, PPTX, TMX, XLIFF, TXT…) | Yes, **text only**, extracted by the plugin; PDF via iTextSharp | plugin: `Core\DocumentTextExtractor.cs` |
| Context: segment, neighbours, TM matches, terms, SuperMemory, whole document | Yes | plugin: `Core\ChatPrompt.cs` (almost all generic) |
| Tools (the AI looks things up itself) | Yes, 9 read-only "Studio Tools"; the tool loop itself is in core | core `LlmClient`, plugin `TradosTools.cs` |
| Prompt caching, cost per call in the Reports tab | Yes | core |
| Reply appears word by word | **No** (whole reply at once) | – |
| Regenerate / edit and resend | **No** | – |
| Several conversations | **No**, one global history (Clear archives it) | – |

Already in Plugin Core and usable by memoQ as is: the message types (`ChatMessage` with images and
documents), `SendChatAsync` and `SendChatWithToolsAsync` (images already go to every provider in its own
format), the tool loop, prompt caching, cancellation, usage and price calculation (`PricingTable`,
`TokenEstimator`, the `PromptCompleted` event).

Not in core yet, only in the Trados plugin: the bubbles, the Markdown converter, the document extractor,
the chat system prompt and the history file.

## What memoQ's plugin can and cannot give the chat

The chat reaches memoQ through the plugin's existing **bridge** (the same local connection the MCP server
uses for Claude Desktop and ChatGPT). From the companion program that is already done for AutoPrompt and
FigureLens.

| Context | Available? | How |
|---|---|---|
| Project languages, document names | Yes | bridge `/v1/project` |
| Current segment (source and target), what is selected | Yes, **when the Supervertaler preview tool is connected** | bridge `/v1/active` |
| Surrounding segments / whole document | Yes (same condition) | bridge `/v1/segments` |
| Termbase hits | Yes, Supervertaler's own termbases (not memoQ's) | bridge `/v1/terms` |
| Add a term | Yes | bridge `POST /v1/terms` |
| SuperMemory (bank context, search) | Yes | bridge `/v1/supermemory/*` |
| Prompts (list, read, save) | Yes | bridge `/v1/prompts` |
| QA checks (numbers, tags, nbsp, terminology), inconsistencies | Yes | bridge |
| Jump to a segment | Yes | bridge `/v1/goto` |
| memoQ TM matches | **Only** the fuzzy match memoQ forwards to Supervertaler; memoQ TMs cannot be read | – |
| Write straight into the target cell | **No** (memoQ allows no writes). Instead: **Copy**, or **Stage**: the translation is handed to memoQ when you land on that row and insert the Supervertaler hit (as the MCP server does) | bridge `/v1/stage` |

When memoQ is closed the chat still works, just without project context. The chat says so in one line
under the input box ("Not connected to memoQ: answers won't know your project").

## ChatGPT / Claude Desktop features, one by one

"Core" = Plugin Core, shared with Trados. "memoQ" = memoQ product only.

| # | Feature | Plan | Where |
|---|---|---|---|
| 1 | Type, Enter to send, Shift+Enter new line | as Trados | memoQ |
| 2 | Replies shown with formatting (Markdown) | Trados's Markdown→RTF converter, **moved into core** (it is pure text-to-text, no Windows code) | core + memoQ |
| 3 | Copy button on each reply (and on each code block / table) | Copy as Markdown or as plain text | memoQ |
| 4 | Stop a reply | cancellation already in core | memoQ |
| 5 | Regenerate the last reply; edit your last message and resend | new | memoQ |
| 6 | Reply appears word by word (streaming) | new: a "here is more text" callback in `LlmClient` for Claude, OpenAI-compatible and Gemini; the window redraws at most ~10×/second | core + memoQ |
| 7 | Model choice per conversation | a dropdown above the input, from the same model list as Settings; defaults to the translation model | memoQ |
| 8 | Paste an image (Ctrl+V), including a screenshot (Win+Shift+S) | as Trados; images are **shrunk to at most 1,600 px on the long side** before sending and saving | memoQ |
| 9 | Paste files copied in Explorer (Ctrl+C on a file, Ctrl+V in the chat) | new | memoQ |
| 10 | Drag and drop files and images; paperclip button | as Trados | memoQ |
| 11 | **PDF sent as a real PDF** (the AI sees layout, tables, scans, pictures), not just extracted text | new; see the provider table below | core |
| 12 | DOCX, XLSX, PPTX, TXT, CSV, TMX, XLIFF, TBX, HTML, Markdown → text | Trados's extractor **moved into core**, minus the PDF part (no iTextSharp: memoQ ships no extra libraries, and iTextSharp's licence is AGPL) | core |
| 13 | Several conversations, a list on the left, rename, delete, search by title | new | memoQ (store in core) |
| 14 | Conversations kept after closing | new store, see "Files on disk" | core |
| 15 | Cost of each reply and of the conversation so far | from the existing `PromptCompleted` event and price table | memoQ |
| 16 | Warning before an expensive send (big PDFs, long chats) | as Trados's $0.50 guard | memoQ |
| 17 | Context from the open memoQ project: current segment, neighbours, document, termbase hits, SuperMemory bank | a strip of tick boxes above the input ("Segment", "Document", "Terms", "SuperMemory"); the system prompt builder **moved from Trados into core** | core + memoQ |
| 18 | "Asked while segment 12 was active" on each question | as Trados (`AskedWhile`) | memoQ |
| 19 | The AI looks things up itself (tools): look up a term, **add a term**, search SuperMemory, read segments, go to a segment, run QA checks, **stage a translation** | the tool loop in core + the memoQ bridge; for Kate's case (brainstorm, then put the chosen term in the termbase) this is the key one | memoQ |
| 20 | Save a reply to the memory bank / as a prompt | as Trados | memoQ |
| 21 | Prompt library: start a chat from a saved prompt | later | memoQ |
| 22 | Dark mode | follows the Windows colours like the rest of the companion program; a true dark theme later | memoQ |
| 23 | Voice input, web search, image generation, "projects" | **not proposed** now | – |

## Which AI providers accept images and PDFs

To be re-checked against each provider's current documentation in the step that builds it.

| Provider | Images | PDF sent as PDF | Plan when not supported |
|---|---|---|---|
| Claude (Anthropic) | Yes | Yes ("document" block) | – |
| OpenAI (GPT) | Yes | Yes (file input) | – |
| Gemini | Yes | Yes (inline PDF) | – |
| OpenRouter | Yes, for vision models | Yes, through OpenRouter's file support | – |
| Mistral | Yes, vision models | Not as a chat file | the chat says so before sending and suggests a model that can read PDFs (reading PDF text ourselves would need a PDF library, which memoQ's "ship nothing extra" rule rules out) |
| Grok | Yes | No | as Mistral |
| DeepSeek | **No** | No | the chat says "This model can't see images/PDFs – switch to …" before sending, not after a failed call |
| Ollama (local) | Only vision models (e.g. Gemma, Qwen-VL) | No | as above |

## Files on disk

`D:\Supervertaler\memoq\chats\` (the user's Supervertaler data folder, not AppData):

```
chats\
  2026-11-26_1432_<short id>\
    conversation.json   messages, model, title (text only – small)
    files\              each attachment once, as a normal file (image.png, guide.pdf)
```

- **Attachments are stored once as files, never inside the JSON.** (Trados stores pasted images inside
  `chat_history.json` as JSON number arrays and rewrites the whole file on every message, so the file grows
  without limit. Worth fixing in Trados later; not part of this work.)
- Saving is atomic (core `AtomicFile`), so a crash mid-save leaves the previous version, not a broken file.
- A failed or stopped reply keeps your question, marked "not answered – Retry", and leaves nothing half-written.
- Deleting a conversation moves its folder to the Recycle Bin.

## Scale assumptions (the questions to ask about real data)

- **Long conversations (500+ messages):** only the last 10–13 messages go to the AI with each question (as
  Trados), plus the system prompt. The window shows the newest 50 bubbles and loads older ones on scroll.
  Designed for 10,000 messages in one conversation without freezing.
- **Many conversations (5,000):** the list reads only folder names and titles, newest first, 100 at a time.
- **Images:** at most 10 per message, each shrunk to ≤1,600 px (a 4K screenshot becomes ~300 KB). Older
  images are not re-sent once their message falls out of the 10–13 message window.
- **Big PDFs:** at most 5 files and 30 MB per message; page count shown on the chip; a PDF of more than
  100 pages gets a warning with the estimated cost before sending. **A PDF is re-sent with every later
  question while it is in the window**, so a 200-page PDF costs its tokens each turn (prompt caching cuts
  that by ~90% on Claude for questions asked within 5 minutes). The chip has a ✕ "stop sending this file"
  button for that reason.
- **Whole-document context:** capped at the existing 500-segment limit (80% head, 20% tail).
- Every send runs off the UI thread; the window never waits on the network.

## Shared (Plugin Core) versus memoQ only

**Plugin Core** (needs the core lock; Trados keeps working unchanged because every change is additive):
1. `MarkdownToRtf` moved in from Trados (Trados switches to the core copy in a later, separate step).
2. `DocumentTextExtractor` moved in, without the PDF part.
3. Native PDF attachments in `LlmClient` (Claude, OpenAI, Gemini, OpenRouter), plus "can this model take
   images / PDFs?" answers.
4. A streaming callback in `LlmClient`.
5. The chat system-prompt builder from Trados's `ChatPrompt.cs`, with the product wording ("memoQ" /
   "Trados Studio") passed in.
6. `ChatStore`: the conversation folders above.

**memoQ only:** the chat panel and its place in the editor window, the bridge client calls for context, the
memoQ tool definitions and their executor, the keyboard shortcut in the plugin, the Start menu entry in the
installer, Help pages.

The window is **not** shared with Trados now: Trados's chat is tied into a 19,000-line panel, and changing a
live product's chat is a separate decision. Once the memoQ window is proven, moving it into core so Trados
can use the same one is a natural follow-up.

## Proposed order (each step built, tested, and shown to Michael before the next)

1. **Plain chat window**: open with `--chat` / Start menu, type and get answers, Markdown, Copy, Stop,
   model dropdown, cost per reply, conversations saved and listed. (core: MarkdownToRtf, ChatStore)
2. **Images**: paste, drag and drop, paperclip, shrink, thumbnails, history on disk.
3. **Documents**: PDF sent natively; DOCX/XLSX/PPTX/text extracted. (core: extractor, PDF in LlmClient)
4. **memoQ context**: segment, neighbours, document, terms, SuperMemory, with tick boxes; the
   Ctrl+Alt+C shortcut in memoQ. (core: prompt builder)
5. **Tools**: look up / add terms, search SuperMemory, QA checks, go to segment, stage a translation.
6. **Polish**: streaming, Regenerate, Edit and resend, Save to memory bank / as prompt, Keep on top.
7. Help pages and CHANGELOG, then a release through the orchestrator on Michael's word.

This session aims to finish steps 1 and 2 on the branch.

## Things noticed along the way (not part of this work)

- Trados `chat_history.json`: images stored inline, unbounded growth, full rewrite per message (see above).
- Trados reads PDFs with iTextSharp 5, which is AGPL-licensed: worth a check for a commercial product.
