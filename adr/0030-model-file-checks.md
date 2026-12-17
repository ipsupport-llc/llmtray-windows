# 0030. Checking a model's files before it loads

Status: accepted (2026-12-15, the maintainer: both checks, and the mark on
our own models).

## Why

In November 2026 five GGUF repositories on Hugging Face were found to carry
malware ([Malspark](https://malspark.com/blog/malicious-gguf-models-hugging-face/)).
Loading such a file runs nothing. The attack needs a second step, and the
chat template in the file's header asks for it:

- one template waited for "What is" in a message and then told any agent
  with a shell to download and run a script;
- the other told the model to begin each answer with a PowerShell line. The
  line took a program from the end of the `.gguf` itself, where bytes after
  the weights are never read, and started it.

Hugging Face's own scan showed no issue with them, and a file's SHA-256 only
says it's what the publisher uploaded.

## Decision

**Where.** `ModelHost` asks `ModelCheck` before every load, restart and
reload after a crash, so the window, the tray menu, the command line and API
requests all go through it. The running model isn't stopped for one that
won't load. Nobody is waited for: the load fails with the reason (an API
client gets it as a 503). A load asked for in the window or the tray opens
the question; for a request from outside, and for the last model loaded at
start, the windows show a notice with "Details…", so it can't put a dialog in front of another one. "Load Anyway"
is another load. The files are read once; a changed file is read again.

**Data beside the weights: refused, no override.** The end of the weights is
the data's start plus the farthest tensor's end. Anything but zeros after it
is refused, and so are more than 4 KB in the gaps before and between the
tensors that aren't zeros (a large `general.alignment` makes such gaps; ones
under 512 bytes aren't counted). Every shard, the projector and
the drafter are checked. Type sizes come from the pinned llama.cpp's
`ggml.c`. A tensor type missing there means the file isn't judged, so **a
llama.cpp update that adds a type adds it to `GgufLayout.Types`**.
Of 80 popular files from as many publishers none had such data; six ended
with up to 28 bytes of ordinary padding, which is why the size alone isn't
the test.

**The chat template: shown and asked about.** A list of forbidden words would
be noise: "do not tell the user", links and "hidden" are all in ordinary
templates. A template only puts messages between markers, and the messages
aren't in the file. So the check looks at what the template says *by itself*:

1. *A command.* Its own text (outside the tags, and the strings in them,
   comments left out) contains something that runs, fetches or unpacks:
   PowerShell, `curl … | sh`, `certutil` and the like, or a Python sandbox
   escape. It is also read run together, as it would be written out, so a
   command cut in two is whole again.
2. *Encoded or invisible text.* 200 characters of base64, or the controls
   that turn text around on the screen. The Mac app looks for these too.
3. *Hidden instructions.* It adds eight words or more of its own when a
   message has some ordinary words in it. The message's text is followed
   through `set`, `for`, macros, filters and flags, and what is split over
   several tests for the same words is added up. Not counted: switches and
   markers (`/think`, `</think>`), the format's own names (`image`,
   `tool_calls`), a whole message being one word (`help`), and errors, which
   the model never sees.
4. *Unreadable.* Over 1 MB, nested or long past almost any real template, or
   not valid: "couldn't be checked". The work is bounded, so a template can't
   stall the app.

The template is read and never run. All of them are read: llama.cpp takes
`tokenizer.chat_template.tool_use` when tools are sent (the one for speech,
`.tts`, isn't used here). A profile whose extra
arguments give `--chat-template` or `--chat-template-file` replaces the
file's, so it isn't checked then.

The question quotes what was found, the trigger words and the added text, and
its default is "Don't Load". The answer is kept by the template's SHA-256
(`AllowedTemplates`), so a changed template is asked about again.

**Measured** on the templates of popular and of new GGUF repositories:

| | templates | repositories | command, encoded | hidden instructions | unreadable |
|---|---|---|---|---|---|
| most downloaded | 324 | 1128 | 0 | 6 repositories | 0 |
| newest | 193 | 334 | 0 | 4 repositories | 6 repositories |

The first set was used to tune the rules. The second wasn't at first; the
review's fixes were measured on both. The ten asked about do add text for
words in a message: for "command not found" in a tool's result, or for a
term. That isn't malware, and it is what the question says. Of the six
unreadable, two have a broken template (an unclosed string) and four share
one that parses invoices and is too involved.

**Our models are marked** in Get models, by the account in the repository's
name as the source gives it (`roman220220/`, `romanromenskyi/` on Kaggle).
The mark doesn't skip a check.

## What it doesn't do

It finds the known ways, not every way. Not found: instructions that are
always there and name no command (a system prompt can't be told from them),
a trigger built by computing with the text or with a message's length or
place, a command we don't list, data in a metadata value or in
the weights themselves, and a model *trained* to give bad advice. So the
question never says that a model is safe, and there is no "checked" mark.
