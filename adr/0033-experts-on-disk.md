# 0033. Models bigger than the graphics memory: experts on the disk

Status: accepted (2026-12-23, the maintainer).

## Decision

Settings › Server has a switch, off by default (Mac: "Run models bigger than
memory from the disk"). With it on, a mixture-of-experts model
(`<architecture>.expert_count` in its header) loaded on a graphics card gets
llama.cpp's `--moe-cache-fit`, and llama.cpp decides from the free memory.
Any other model is launched as before.

- a model that fits the card loads as before;
- a mixture-of-experts model that doesn't fit leaves its experts in the
  mapped model file, and a cache on the card keeps the ones used most. What
  isn't in the RAM is read from the disk; when the experts are more than 1.2
  times the free RAM, llama.cpp reads them past Windows' file cache, which is
  faster there;
- with no room on the card for such a cache, llama.cpp changes nothing: its
  usual `--fit` puts on the card what it can and leaves the rest mapped.

For a **built-in card** llama.cpp doesn't map the file by default, it reads
all of it into the RAM. There such a model bigger than the card may use also gets
`--load-mode mmap`. Its memory is the RAM, so there is often no room for the
cache and the mapping is what helps. The same flag is passed when the cards
couldn't be listed.

On the **CPU** nothing is passed: the file is mapped, so what doesn't fit the
RAM is read from the disk already.

The user's Extra server arguments come later on the command line and win.

## Differences from the Mac

The Mac's runtime also reads whole layers of other models from the disk.
llama.cpp has no such mode: a dense model that doesn't fit the card has its
other layers in the RAM, mapped. So the switch is only about experts here,
and its text says so.

## Limits

How much slower it is depends on the card, the RAM and the disk; it hasn't
been measured on Windows yet, so the app gives no figure.
