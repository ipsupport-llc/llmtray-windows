# 0011. Thinking effort

Status: accepted (2026-11-10). Ports Mac adr/0022.

## Decision

The chat's Thinking toggle becomes a picker: **Off, Low, Medium, High**,
one setting for every chat (`settings.json` `thinkingEffort`), High until
changed. It shows only for a model that thinks, read from the chat
template in its GGUF header (`tokenizer.chat_template`, cached per file):

- `reasoning_effort` in the template (gpt-oss): its own levels, sent as
  `chat_template_kwargs.reasoning_effort`; Off is low.
- `reasoning_effort` with an `'off'` level and no `'medium'` (Qwen 4:
  xhigh, high, low, off; added 2026-12-06): Off is off, Low is low, High
  is high; the picker has no Medium, and a Medium chosen for another
  model is sent and shown as Low. The template raises on any other level
  and on a level that disagrees with `enable_thinking`, which llama-server
  b13024 sets to true for a thinking template unless the request (or a
  server started with `--reasoning off`) says otherwise (llama.cpp#33743), so
  chat requests say both (`enable_thinking` false only with off) and the
  app's titles send false with off. Compaction and background work send
  `enable_thinking: false` alone, which the template reads as off; a
  server-wide default level in Extra server arguments would clash there.
- `reasoning_effort` with `'low'` and `'high'` but neither `'medium'` nor
  `'off'` (Mistral 5 Nano: low, high, max; added 2026-12-23): the picker has
  Low and High. Off and Medium chosen for another model are sent and shown
  as Low; the template raises on any other level.
- `enable_thinking`, `<think>`, `<|channel>` or `<|think` (Qwen 3.5,
  Gemma 4, Nemotron, LFM2.5 Thinking): a budget. Off is
  `enable_thinking: false` alone (see below), or `thinking_budget_tokens: 0`
  for a template with tags but no `enable_thinking` switch; Low and Medium
  are 512 and 2048 tokens; High sends nothing.

The budget is llama-server's own per request (`thinking_budget_tokens`,
with `reasoning_budget_message` "I have to answer now." where it closes the
thought), as the Mac fork's server does. At Low and Medium the latest user
message also carries the Mac's note telling the model its budget, so it
plans a short thought; the note is never saved. Titles keep thinking off.
External clients send what they want; the proxy adds nothing.

## Limits

- The budget is per request: a turn with tool rounds can think up to the
  budget in each round. The note stays with the turn's message.
- llama-server enforces the budget only for templates whose reasoning
  tags it knows; for others Low and Medium rely on the note alone.
- The template is read from the GGUF header off the UI thread; until it
  has been read the picker stays hidden.
- Off sends no budget of 0 (2026-11-16; the Mac still does). Gemma 4's
  template closes the thought on a new turn but not after a tool's answer.
  The model starts one, a budget of 0 closes it at once, and the model then
  reasons on in the answer. Checked on llama-server b11889 with Gemma 4 E2B:
  without the budget the thought stays in the reasoning block. The app's own
  one-shot requests (titles), which have no tool rounds, keep it.
