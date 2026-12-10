#!/usr/bin/env python3
"""Cheap member check for the guitar settings record and graph.

Catches the class of bug where a file references a member that was removed or renamed
(for example the master `Mix` lost from GuitarSettings during the slot refactor).
This is a static text check, not a compiler: run it after touching GuitarSettings,
GuitarDsp, AudioEngine or the guitar tab of MainWindow.
"""
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SETTINGS = ROOT / "src/VoiceKit.Core/GuitarSettings.cs"
DSP = ROOT / "src/VoiceKit.Core/GuitarDsp.cs"
ENGINE = ROOT / "src/VoiceKit.Windows/Audio/AudioEngine.cs"
WINDOW = ROOT / "src/VoiceKit.Windows/MainWindow.xaml.cs"


def type_body(path: Path, declaration: str) -> str:
    text = path.read_text()
    start = text.index(declaration)
    body = text[start + len(declaration):]
    nxt = re.search(r"\n(?:public|internal)\s+(?:sealed\s+|static\s+|partial\s+)*(?:class|record|enum|struct)\s+\w+", body)
    return body[: nxt.start()] if nxt else body


def members(body: str) -> set[str]:
    props = re.findall(r"public\s+(?:const\s+)?[\w<>\[\]?,. ]+\s+(\w+)\s*(?:\{|=>|;)", body)
    methods = re.findall(r"public\s+(?:static\s+)?[\w<>\[\]?,. ]+\s+(\w+)\s*\(", body)
    return set(props) | set(methods)


def enum_members(path: Path, name: str) -> set[str]:
    body = type_body(path, f"enum {name}")
    return set(re.findall(r"^\s*(\w+)\s*(?:=|,)", body, flags=re.MULTILINE))


SETTINGS_MEMBERS = members(type_body(SETTINGS, "sealed record GuitarSettings"))
STAGE_MEMBERS = enum_members(SETTINGS, "GuitarStages")
GRAPH_MEMBERS = members(type_body(DSP, "public sealed class GuitarGraph"))
PROCESSOR_MEMBERS = members(type_body(DSP, "public sealed class GuitarProcessor"))


def references(path: Path, prefixes: tuple[str, ...]) -> set[str]:
    text = path.read_text()
    found: set[str] = set()
    for prefix in prefixes:
        found |= set(re.findall(rf"\b{re.escape(prefix)}\.(\w+)", text))
    return found


def report(label: str, unknown: list[str]) -> bool:
    if unknown:
        print(f"FAIL {label}: {', '.join(unknown)}")
        return False
    print(f"PASS {label}")
    return True


def main() -> int:
    ok = True

    # DSP reads GuitarSettings directly (settings/valid/previous) and through the live block (_block).
    dsp = references(DSP, ("settings", "_block", "s.", "valid", "previous"))
    dsp = {name for name in dsp if name != "s"}  # "s." prefix match is already stripped
    ok &= report("GuitarDsp -> GuitarSettings", sorted(dsp - SETTINGS_MEMBERS))

    # The host only talks to GuitarGraph.
    engine = references(ENGINE, ("Guitar",))
    ok &= report("AudioEngine -> GuitarGraph", sorted(engine - GRAPH_MEMBERS))

    # The window builds GuitarSettings from 'g' locals.
    window = references(WINDOW, ("g",))
    noisy = {"Value", "SelectedIndex", "IsChecked", "Text", "Audio", "Guitar", "Effects"}
    ok &= report("MainWindow -> GuitarSettings", sorted(n for n in window - SETTINGS_MEMBERS - noisy if n[0].isupper()))

    # Enum members used as GuitarStages.X must exist on the enum (the `All` vs `AllStages` mix-up).
    stages_used: set[str] = set()
    for path in ROOT.rglob("*.cs"):
        if any(part in str(path) for part in ("/bin/", "/obj/")):
            continue
        stages_used |= set(re.findall(r"\bGuitarStages\.(\w+)", path.read_text()))
    ok &= report("GuitarStages enum members", sorted(stages_used - STAGE_MEMBERS))

    # Reported state is read from the graph by the window; it must not go stale between blocks.
    graph_body = type_body(DSP, "public sealed class GuitarGraph")
    ok &= report("Graph exposes live state",
                 [] if all(name in graph_body for name in ("CurrentStages", "LatencySamples", "BeginBlock")) else
                 [name for name in ("CurrentStages", "LatencySamples", "BeginBlock") if name not in graph_body])

    print("RESULT:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
