# 0031. Get models: a window, with our models asked live

Status: accepted (2026-12-23, the maintainer).

## Decision

- **A window, not a dialog** (Mac: `HFBrowserView`). One of its own, opened
  from the chat's header, Settings › Models and the tray menu. It can be
  resized, remembers its place, and the chat works beside it.
- **One list.** "Our models" or "All models" above it, the search box always
  in view. In "Our models" the words filter the list; in "All models" they
  search the source (a name, an owner, `owner/name`).
- **Our models come from our account, live**, newest first, on Hugging Face
  and Kaggle. `featured-models.json` stays for the setup wizard's picks, for
  pinned files with SHA-256, and for titles and notes: a model in both shows
  as the featured one. While the account is asked, or when it can't be, the
  featured ones are listed.
- **GGUF chat models only**, and the window says so. Image, speech and
  embedding repositories are left out by their Hugging Face task. Kaggle has
  no such field, so ours are left out by name.
- **A model the shipped llama.cpp doesn't know says so and has no Download.**
  `llama-architectures.txt` is made from the pinned build's source by
  `scripts/llama-architectures.py`; a test fails when the pin moves without
  it. Hugging Face names a repository's architecture; for Kaggle the first
  64 KB of the file are read.
- **Each model has its own button**, which turns into its progress with
  Cancel. Several can be queued. Downloads are matched by the file they
  write, not by title: two repositories may hold files of one name.
- An importance matrix (`imatrix-*.gguf`) and an MTP drafter are not offered
  as models, here or in `llmtray pull`.

## Why

The dialog held three lists with heights of their own inside a scrolling
page, so rows were cut. It closed after one download, blocked the chat, and
kept the search in a collapsed section. "Our models" was a list compiled into
the app: what was published after a release (LFM3, Muse Glimmer 1.5,
Cascade-3) didn't show until the next one.

Kaggle's `publishTime` order was oldest first when this was written
(2026-12-23); the app turns it around.
