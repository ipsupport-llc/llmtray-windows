# 0021 — Project files: search and quote a project's documents

Status: accepted

## Decision

A project ([0020](0020-projects.md)) gets files, as on the Mac (Mac
adr/0012): documents copied in once, read and indexed on this PC, and
reached by the chat model through one tool. **Settings › Tools › Files in
projects** is on for a new install (adr/0009, 2026-12-08); an install from
before keeps its choice. Nothing is read before a file is added, and the
embedder is downloaded only when the switch is turned on in Settings, its
Download is pressed, or Add to Project on a document turns the files on
(adr/0024); the wizard leaves it out.

- **Storage.** `projects/<project id>/files/<doc>.<ext>` (immutable
  copies), `staging/` and `index.sqlite`. The index is SQLite from NuGet
  (`Microsoft.Data.Sqlite`, its bundled build has FTS5 and the trigram
  tokenizer): `documents` (`doc` AUTOINCREMENT, so a removed file's number
  is never reused and an old `[2:5]` can't point at another file),
  `pages` (the verbatim text the model is shown), `chunks` with two
  external-content FTS5 tables kept in step by triggers (`unicode61
  remove_diacritics 2` for words, `trigram` for substrings: the stand-in
  for the stemmer FTS5 lacks), and vectors packed per batch (`vec_blocks`,
  f16) in a `vec_set` per embedder. 16 KB pages, incremental auto-vacuum,
  WAL. A connection per operation, no pooling: a held handle would keep a
  deleted project's folder.
- **States.** staged → extracting → searchable (words) → embedded (meaning
  too), or empty / failed. Each step is one transaction; at open, a
  reconcile deletes `.part` files and copies no row claims, drops rows
  whose copy never arrived and puts `extracting` back to `staged`. Read
  Again keeps the current text searchable until the new text commits; a
  failed re-read keeps the old one. Adding the same content twice is
  refused by its SHA-256.
- **Formats, from the content first** (except Office and ODT packages: the
  app takes their kind from the name and never opens a zip itself; the
  reader picks the real kind by its parts): PDF (PdfPig, text layer), Word
  (.docx), Excel (.xlsx: a page per sheet, rows as `a | b`, the header row
  repeated with each chunk), PowerPoint (.pptx: a page per slide, notes
  after), OpenDocument text, RTF, HTML, Markdown, plain text and code.
  Text files: BOM, then UTF-8, then the system's legacy code page. Not yet:
  linked folders. Pictures are kept apart, for documents (adr/0024).
- **Word, Excel and PowerPoint 97-2003** (.doc, .xls, .ppt) are read by our
  own parsers (`CompoundFile`, `LegacyOffice`): the Mac reads .doc through
  macOS and has its own .xls / .ppt parsers (Mac adr/0012); Windows has
  nothing built in that a packaged app can rely on (the Office IFilters come
  with Office). Like a zip, a compound file's kind comes from its name (.doc
  .dot, .xls .xlt, .ppt .pps .pot; anything else, such as an Outlook message,
  is refused at add) and the reader picks the real kind by its streams.
  - .doc: the text through the piece table, page and section breaks as
    pages, field codes dropped and their results kept, table cells as
    `a | b` (a row's end, and a nested table's cells and rows, from the
    paragraph properties, also when they're in the Data stream; a file
    without them falls back to two cell marks in a row, which reads an
    empty cell as a row's end), then footnotes, comments, endnotes and text
    boxes. Not read: properties changed in the piece table itself. Word 95
    and older are refused.
  - .xls: BIFF5 and BIFF8, a page per worksheet as for .xlsx (numbers as
    stored, a formula as its saved result); text boxes and charts aren't
    read. Excel 4 and older are refused.
  - .ppt: the live slides through the last edit's persist directories (an
    older edit's text isn't read), a page per slide: its placeholders' text
    from the slide list, then the text of its other shapes, then its notes;
    headers, footers and comments aren't read.
  - Password-protected files fail with that reason. Every chain, record and
    count is bounded: a loop or a hostile length fails the file as damaged
    (a mutation test runs each kind through flipped bytes).
- **Scanned PDF pages are read from their picture** (Mac adr/0012 tier 2,
  ahead of the Mac). The test is a page with fewer than 100 characters of
  text (a scanner's footer, a page number) and a picture on it.
  - It runs in the reader process: Windows' own PDF renderer
    (`Windows.Data.Pdf`) draws the page at the size the recognizer takes,
    and `Windows.Media.Ocr` reads it in the user's languages, as for a
    shown window (adr/0022).
  - The page is drawn at about 300 dpi (3,300 px on its long side), what
    recognition needs, rather than the 10,000 px it could take, so the
    reader's 2 GB is never near. A page with no sane size isn't drawn.
  - The recognized text follows what little the page had, or replaces it
    when it already holds it (a footer drawn over the scan).
  - Each page gets at most 30 s. A page that fails or runs out of memory
    reads as no text, and the rest of the document goes on. One that hangs
    can't be stopped in-process, so after it the document's remaining
    scans read as no text rather than pile up beside it.
  - At most 600 pages are tried; a 601st scan fails the document too.
  - More than 300 recognized pages fails the document ("split the PDF"),
    never a quietly cut one.
  - The reader's wait starts again with each page that comes, since a
    scan's work follows its pages, not its bytes, up to 30 minutes in all.
  - Nothing is downloaded. With no recognition language installed, a scan
    reads as no text, as before.
- **Readers see hostile files, so they're our own and confined**: OOXML
  and ODT through a capped zip reader (entries, bytes per part and in all,
  compression ratio) and XML with DTDs prohibited and nesting capped; RTF
  by our own one-pass reader. They run in **a child process**: the app's
  own exe with `--extract <path> <format>`, put in a Job Object (2 GB of
  memory, no child processes, killed with the app) before it's told to
  start, writing one JSON line a page. The parent caps the bytes, the
  pages (5,000) and the wall time (a minute plus a minute per 10 MB without a
  page coming, 30 minutes in all); a
  cap hit kills the child and fails the document with the reason, never a
  silently cut one. The readers open no network connection; the child
  isn't otherwise sandboxed.
- **Chunks**: about 1,400 characters (300–500 tokens), by structure:
  headings (Markdown, and the `#` marks the Word and ODT readers add) start
  a chunk and give its heading path; no overlap. The indexed body is
  normalized (NFC, lower case, ё → е, soft hyphens and zero-width
  characters out); the model is shown the verbatim page text.
- **Search** is hybrid: words (BM25), trigram with a crude Cyrillic
  ending strip ("договоров" → "договор"), and bge-m3 vectors scored by
  brute force — fused by RRF (k = 60), at most two hits a document unless
  one is asked for. Query terms are quoted letter/digit runs (24 at most):
  raw text never reaches MATCH. The embedder is memory's (adr/0018:
  bge-m3 Q8_0 on a CPU llama-server, downloaded when the feature is
  turned on), in batches of 16 so a query embeds between them; it waits
  while a chat or API request runs. A query that can't embed within 15 s
  is searched by words, and the result says so.
- **One tool, `project_files`**, declared only in a kept chat whose project
  has files (only the listing while none is searchable yet): no arguments
  lists the files (`doc` ids, pages, status), `query` searches, `doc` +
  `pages` ("3", "3-5", "all") reads, `cursor` goes on from a cut read
  (`doc:rev:page:offset:last`; another revision starts its page over).
  Arguments are read leniently (aliases). Each call checks the chat is
  still in the project the turn began in.
- **Budget.** The context is the server's own `n_ctx` per request (read
  from `/props` after a load; 8,192 when it doesn't say). The next
  request is estimated from the server's count of the last one plus what
  was added since at 2 bytes a token (it never undercounts file text); a
  result gets at most half the room left after the answer's reserve and a
  10% margin, and never more than 8,000 tokens. Under 256, the turn's
  search and read refuse ("compact or start a new chat") and only the
  listing answers. A chunk already returned in the turn isn't sent again.
- **Trust.** Every result, names included, is framed as quoted material,
  not instructions. Once file text is read in a turn, network tools and
  MCP servers are refused until the user writes again (as for the user's
  folders, adr/0016). Earlier turns' tool results aren't resent (the chat
  keeps only answers), so compaction never summarizes file text.
- **Citations.** The model cites `[doc:page]`; the answer keeps those
  that point at text the turn returned (`citations`, the Mac's shape,
  resolved in the project they were made in), shown under it as links that
  open the copy. Windows has no page anchor for a file opened in its app,
  so the link names the page; it says when the file was removed or read
  again since. A copy is kept under its format's own extension (an .hta
  that is HTML becomes .html); PDF, Office, ODT, RTF and HTML copies open
  in their app, everything else in Notepad, so a script's copy never runs.
- **UI.** A project's menu has Files…: add (picker or drop), each file's
  status with its reason, Open, Read Again, Remove. The project's row in
  the sidebar shows a small ring while it reads and a mark when files
  failed. Deleting a project deletes its files through a deletion record
  finished at the next launch if cut short; a folder without a record is
  never swept.

- **Pinned files** (Mac adr/0012, "Pinned files"): a file pinned in the
  Files dialog, or by the model at the user's word (`project_files(doc,
  pin: true)`), goes whole into every request of the project's chats: in
  the system prompt after the project's instructions, before the tool-use
  policy (the stable prefix the server's cache keeps), framed as quoted
  material, each page under its `[doc:page]`, so answers cite it. Stored as
  `meta` rows `pin:<doc>` holding the pin's order; a removal drops it. All
  pins together may take a share of the context (Settings, 10–90%, half by
  default), never past what the answer's reserve and the 10% margin leave;
  llama-server allocates its whole context up front, so the Mac's second,
  memory-based limit doesn't apply. Files go in pin order while they fit
  that and the request's room; each left out gets one line telling the
  model to read it with the tool. Sizes are UTF-8 request bytes made tokens
  at the model's ratio, learned from the server's counts (requests of
  2,000+ prompt tokens without pictures; the lowest of the last five less
  10%, within 2–6; 2 before any; a refused request carrying pins adds 2).
  **Trust**: a turn whose request carries pinned text starts with the
  barrier down: network tools and MCP servers aren't declared and are
  refused, folder changes too, with their own text (unpinning lifts it). A
  pin is refused once any tool returned text in the turn (project_files'
  listing aside: the model lists the files to find the id of the one the
  user named), so a tool's text can't pin a file; the pinned text alone
  doesn't count, as on the Mac, else a project with a pin could never get
  a second. Unpinning always works. Only looking at folders is declared.
- **New files are said** (Mac, "New files are said"): the chat keeps its
  project's file names as of its last message (`projectFilesSeen`); the
  user's next message carries a note, before its text, saying how many
  files of which kinds were added since and how to reach them, never their
  names (names are file text, read only through the tool). The names are
  kept on the message (`projectFilesAdded`) and shown under it. A chat's
  first message only records them.

## Why

The Mac is the spec; what differs is what Windows offers: SQLite from
NuGet (Windows has no system SQLite to link), PdfPig and our own readers
instead of PDFKit and the system importers, a Job Object instead of
posix_spawn limits, and llama.cpp's bge-m3 GGUF already used by memory.
Not built yet, on the map: OCR of pictures themselves (and their
descriptions, Mac tier 2's second half), the legacy Office formats, linked folders, the df gate and compaction of the index.
