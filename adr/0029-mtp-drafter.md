# 0029. Speculative decoding with a model's MTP drafter

Status: accepted (2026-12-06, the maintainer: "only from settings").
Mac adr/0005's "MTP drafter" launch setting, off by default here.

## Decision

- **A profile setting.** *Speculative decoding (MTP)* sits under
  Performance in the profile editor (`launch.mtpDrafter`, the Mac's name).
  It is off in the built-in profile; the Mac has it on. A change takes
  effect at the next load, like the other launch settings.
- **The drafter is a file beside the model.** Our GGUF repositories name it
  `mtp-<model>-<quant>.gguf` (Qwen 4: `mtp-Qwen4-35B-A3B-Q8_0.gguf`, 2 GB).
  The models folder lists it with its model, like a projector, never as a
  model of its own: with the models whose names begin with its model part
  (both Qwen 4 quants share one drafter; another model in the folder
  doesn't take it). Deleting the last model that uses it deletes it too.
- **Downloaded only when asked for.** A featured model may name its drafter
  (`draft` in `featured-models.json`, pinned by size and SHA-256 like the
  model). It is fetched only when the profile the model runs under has the
  setting on and the file isn't there yet: at the model's load, or when
  the setting is turned on while it runs. It is fetched once per run of the
  app, as its own row in the download queue, from the chosen source when
  the model is there, into the folder the model's file is in. The model
  runs without it meanwhile. When the
  drafter arrives, the launch options differ from the running ones, so the
  window offers the restart that uses it.
- **The launch.** The arguments are `--spec-type draft-mtp --model-draft <file> -ngld 999
  --spec-draft-n-max 3`. They are left out when the extra server arguments
  choose a draft model themselves: `-md`, `--model-draft`,
  `--spec-draft-model`, `-hfd`, `-hfrd`, `--hf-repo-draft` or
  `--spec-draft-hf`, long flags also with `_` for `-`. Then the
  model's drafter isn't part of the launch options either: no retry
  without it, no restart when it arrives, and it isn't downloaded. Their
  own `--spec-type` (`draft-mtp,ngram-mod`, say) replaces only ours: the
  drafter still goes with it.
- **Never in the model's way.** If the server doesn't come up with the
  drafter on a device, the same device is tried without it. The status
  says so ("Without the MTP drafter: the model didn't load with it."). The
  window then doesn't ask for a restart that would fail the same way, and
  still asks for one when another launch setting changes.

## Why

Measured 2026-12-06 with llama.cpp b13024 (the pinned runtime, CUDA build)
on an A100, our Qwen 4 35B A3B `small` GGUF, `--ctx-size 32768`, greedy
generation of 256 tokens:

| | without | with the drafter | accepted drafts |
|---|---|---|---|
| code | 100.6 tok/s | 157.5 tok/s (x1.57) | 67 % |
| prose | 99.8 tok/s | 121.5 tok/s (x1.22) | 42 % |

The drafter takes 1.7 GB more memory. The app's own requests all came back
right with it: chat at Off, Low and High, a title, compaction, a tool call
and its result, and a picture.

## Limits

- Not measured on Vulkan, the backend the app runs on GPUs. The test
  machine's container had no Vulkan driver. The fallback above covers a
  drafter that doesn't load there. A drafter that loads but is slower isn't
  caught: the setting is off by default for that reason too.
- A model deleted while its drafter is still downloading leaves the
  drafter behind once it finishes (it isn't listed, so delete it by hand).
- Their own `--spec-type draft-mtp` in the extra arguments stays in the
  retry without our drafter: a model without MTP layers then fails that
  too. It's their setting.
- With the setting on, a device that fails to load the model is tried
  twice (with and without the drafter) before the next one: a slower
  failure, never a model that doesn't run.
- A drafter whose download couldn't start (its source unreachable) is
  tried again at the next start of the app, not on every request.
- A value in the extra arguments that reads like a drafter flag (`-md`)
  counts as one.
- Only featured models get a drafter downloaded. A drafter placed by hand
  beside any model is used when the setting is on.
