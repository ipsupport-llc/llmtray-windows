#!/usr/bin/env python3
"""Writes src/LLMTray.Core/Downloads/llama-architectures.txt: the model
architectures the pinned llama.cpp (runtime-pins.json) loads, from its source.
Run it after changing the pin; a test compares the builds."""
import json
import pathlib
import re
import urllib.request

root = pathlib.Path(__file__).resolve().parent.parent
build = json.loads((root / "runtime-pins.json").read_text(encoding="utf-8"))["llama.cpp"]["build"]
url = f"https://raw.githubusercontent.com/ggml-org/llama.cpp/{build}/src/llama-arch.cpp"
source = urllib.request.urlopen(url, timeout=60).read().decode("utf-8")
table = source[source.index("LLM_ARCH_NAMES"):]
table = table[:table.index("};")]
names = [name for arch, name in re.findall(r'\{\s*(LLM_ARCH_\w+),\s*"([^"]+)"', table)
         if arch not in ("LLM_ARCH_UNKNOWN", "LLM_ARCH_CLIP")]
if len(names) < 50:
    raise SystemExit(f"only {len(names)} architectures found in {url}: has the table changed?")
target = root / "src/LLMTray.Core/Downloads/llama-architectures.txt"
target.write_text("\n".join([build, *names]) + "\n", encoding="utf-8", newline="\n")
print(f"{build}: {len(names)} architectures")
