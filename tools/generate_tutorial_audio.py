#!/usr/bin/env python3
"""Generate tutorial narration clips with OpenAI text-to-speech.

Reads every tutorial definition under FilmSenseStudio/Tutorial/*.cs, extracts each step's
`Narration = "..."` string (the single source of truth - keep narrations as ONE-LINE string
literals so this parser sees them), and synthesizes one MP3 per step into

    FilmSenseStudio/Assets/TutorialAudio/<tutorialId>/<stepId>.mp3

which the app ships as Content and plays in place of live Windows speech synthesis
(TutorialNarrator falls back to the synthesizer for any step without a clip).

Usage (run whenever narration text changes):
    set OPENAI_API_KEY=sk-...        (or $env:OPENAI_API_KEY = "sk-..." in PowerShell)
    python tools/generate_tutorial_audio.py [--voice onyx] [--force]

A .txt sidecar with the synthesized text is stored next to each clip; unchanged steps are
skipped, so re-runs only bill for edited lines. The whole tutorial is ~3,000 characters
(fractions of a cent per full regeneration).
"""

import argparse
import json
import os
import re
import sys
import urllib.request

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TUTORIAL_DIR = os.path.join(REPO, "FilmSenseStudio", "Tutorial")
AUDIO_ROOT = os.path.join(REPO, "FilmSenseStudio", "Assets", "TutorialAudio")

API_URL = "https://api.openai.com/v1/audio/speech"
MODEL = "gpt-4o-mini-tts"
INSTRUCTIONS = (
    "You are the friendly voice assistant of an app, guiding a user through a tutorial. "
    "Sound like a phone voice assistant: warm, light, and encouraging, with a smile in the "
    "voice. Keep it effortless and easygoing - everything should feel simple. Clear "
    "enunciation, natural pace, brief pauses at sentence ends. Never lecture-y or dramatic."
)

TUTORIAL_ID_RE = re.compile(r'const\s+string\s+Id\s*=\s*"([^"]+)"')
STEP_RE = re.compile(
    r'Id\s*=\s*"(?P<sid>[A-Za-z0-9-]+)"\s*,\s*\n'
    r'\s*Narration\s*=\s*"(?P<text>(?:[^"\\]|\\.)*)"\s*,'
    r'(?:\s*\n\s*NarrationShort\s*=\s*"(?P<short>(?:[^"\\]|\\.)*)"\s*,)?',
    re.MULTILINE,
)
ADLIB_RE = re.compile(r'\(\s*"(?P<id>[A-Za-z0-9-]+)"\s*,\s*"(?P<text>(?:[^"\\]|\\.)*)"\s*\)')


def cs_unescape(s: str) -> str:
    return s.replace('\\"', '"').replace("\\n", "\n").replace("\\\\", "\\")


def collect_steps():
    """Yields (folder, clip_name, text) for every narrated step (full + .short variants) and adlib."""
    for name in sorted(os.listdir(TUTORIAL_DIR)):
        if not name.endswith(".cs"):
            continue
        path = os.path.join(TUTORIAL_DIR, name)
        with open(path, encoding="utf-8") as f:
            src = f.read()

        if name == "TutorialAdlibs.cs":
            for am in ADLIB_RE.finditer(src):
                yield "adlib", am.group("id"), cs_unescape(am.group("text"))
            continue

        m = TUTORIAL_ID_RE.search(src)
        steps = list(STEP_RE.finditer(src))
        if not m or not steps:
            continue
        tut_id = m.group(1)
        for sm in steps:
            yield tut_id, sm.group("sid"), cs_unescape(sm.group("text"))
            if sm.group("short"):
                yield tut_id, sm.group("sid") + ".short", cs_unescape(sm.group("short"))


def synthesize(api_key: str, voice: str, text: str) -> bytes:
    payload = json.dumps(
        {
            "model": MODEL,
            "voice": voice,
            "input": text.replace("Cauchy", "Koh-shee"),
            "instructions": INSTRUCTIONS,
            "response_format": "mp3",
        }
    ).encode("utf-8")
    req = urllib.request.Request(
        API_URL,
        data=payload,
        headers={
            "Authorization": f"Bearer {api_key}",
            "Content-Type": "application/json",
        },
    )
    with urllib.request.urlopen(req, timeout=120) as resp:
        return resp.read()


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--voice", default="nova",
                    help="OpenAI voice: alloy, ash, coral, echo, fable, nova, onyx, sage, shimmer (default: nova - bright, friendly female)")
    ap.add_argument("--force", action="store_true", help="regenerate every clip even if unchanged")
    args = ap.parse_args()

    api_key = os.environ.get("OPENAI_API_KEY")
    if not api_key:
        print("OPENAI_API_KEY is not set.", file=sys.stderr)
        return 1

    steps = list(collect_steps())
    if not steps:
        print(f"No narrated steps found under {TUTORIAL_DIR}", file=sys.stderr)
        return 1

    made = skipped = 0
    for tut_id, step_id, text in steps:
        out_dir = os.path.join(AUDIO_ROOT, tut_id)
        os.makedirs(out_dir, exist_ok=True)
        mp3 = os.path.join(out_dir, f"{step_id}.mp3")
        sidecar = os.path.join(out_dir, f"{step_id}.txt")
        stamp = f"{args.voice}|{MODEL}|{INSTRUCTIONS}|{text}"

        if not args.force and os.path.exists(mp3) and os.path.exists(sidecar):
            with open(sidecar, encoding="utf-8") as f:
                if f.read() == stamp:
                    skipped += 1
                    continue

        print(f"[{tut_id}/{step_id}] {len(text)} chars ...", flush=True)
        audio = synthesize(api_key, args.voice, text)
        with open(mp3, "wb") as f:
            f.write(audio)
        with open(sidecar, "w", encoding="utf-8") as f:
            f.write(stamp)
        made += 1

    print(f"Done: {made} generated, {skipped} unchanged.")
    print(f"Clips in {AUDIO_ROOT} - rebuild the app so they deploy with it.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
