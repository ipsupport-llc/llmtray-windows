# 0032. What fits this PC, and what a model takes

Status: accepted (2026-12-23, the maintainer).

## Decision

- **Every model in Get models is marked** Fits, Tight or Too big (Mac:
  `ModelFitLevel`'s coloured dot), and so is every build in a repository's
  list. A repository of several builds is marked by its smallest.
- **The estimate** is the Mac's: under 45 % of the RAM fits, under 70 % is
  tight. Here a graphics card has memory of its own, so 85 % of it is added
  to both: llama.cpp puts what a card doesn't hold in the RAM. A built-in
  card's memory is the RAM and adds nothing. Settings' "Run models on"
  decides which cards count.
- A model of ours whose needs we know (`minMemoryGB`) is never "Too big" on
  a PC that has them: the setup wizard offers it there.
- **"Recommended for this PC"** is the setup wizard's pick, first in "Our
  models"; the rest stay newest first.
- **What the running model takes** is shown in the chat's status line and in
  Settings › Server: RAM and, on a graphics card, GPU memory. RAM is the
  server's working set, which counts the pages of the model file it maps.
  GPU memory comes from Windows' "GPU Process Memory" counters, as in Task
  Manager; on a built-in card it is the RAM the card uses, which may be
  counted in both. Read every three seconds while a model runs and the chat
  or Settings is open.

## Limits

An estimate goes by the file's size. The context's memory isn't in it, so a
long context can still not fit. No marks are shown until the cards are listed.
A repository found in "All models" is marked once its files are listed: asking
for the files of every hit would be dozens of requests per search.
