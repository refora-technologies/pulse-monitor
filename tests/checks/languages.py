# Pulse's languages: collects the text to translate from the code, and checks every translation.
#
#     python tests/checks/languages.py                        check (what tests\run.ps1 does)
#     python tests/checks/languages.py --update               after changing any text in Pulse
#     python tests/checks/languages.py --new de "Deutsch"     start a language
#
# The English is in the code, marked Lang.T("..."), Lang.C("context", "...") or Lang.N("...") in
# C# and {v:T '...'} or {v:TF '...'} in the windows. --update writes it all to
# Languages/pulse.pot and brings every Languages/<code>.po up to date with it: new texts are added
# empty, texts that are gone are moved to the end of the file, and finished translations are
# never changed. docs/TRANSLATING.md is the guide for translators.

import html
import re
import unicodedata
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
FOLDER = REPO / "Languages"
TEMPLATE = FOLDER / "pulse.pot"

# Words in the windows that stay as they are in every language.
NOT_TRANSLATED = {"MB", "GB", 
    "PULSE", "MONITOR", "Monitor", "Pulse", "MB/s", "Mbps", "Ctrl F", "Pulse Overlay",
    "Segoe MDL2 Assets", "Windows · GPLv3 · Refora Technologies", "© 2026 Refora Technologies  ·  ",
}

# The in-game overlay keeps 24 bytes for a tile's name, one of them the end marker.
LONGEST_TILE_NAME = 23         # in letters; a Chinese, Japanese or Korean one is as wide as two
MOST_TILE_NAME_BYTES = 63      # InGame/src/pulse_ingame_shared.h, Tile.label without its last zero

TILE_NAME = "The name of a tile on the overlay. Short: at most 23 letters, or 11 Chinese characters."
PLACES = "{0}, {1}... are filled in by Pulse. Keep each one; they may change places."

failed = 0


def check(name, ok, detail=""):
    global failed
    failed += not ok
    results.append(ok)
    print(f"  {'PASS' if ok else 'FAIL'}  {name}" + (f"  -> {detail}" if detail else ""))


results = []


class Text:
    def __init__(self, context, english):
        self.context, self.english = context, english
        self.files, self.notes = [], []

    key = property(lambda self: (self.context or "", self.english))


# ── finding the text ─────────────────────────────────────────────────────────────────

LITERAL = re.compile(r'"((?:[^"\\]|\\.)*)"')
JOIN = re.compile(r'\s*\+\s*(?=")')


def unescape(text):
    return re.sub(r'\\(u[0-9A-Fa-f]{4}|.)',
                  lambda m: chr(int(m[1][1:], 16)) if len(m[1]) == 5 else {"n": "\n", "t": "\t"}.get(m[1], m[1]), text)


def literal(code, at):
    """The C# text starting at a position, with any pieces joined to it by +, and where it ends."""
    whole = ""
    while True:
        m = LITERAL.match(code, at)
        if not m:
            return None, at
        whole += unescape(m[1])
        at = m.end()
        joined = JOIN.match(code, at)
        if not joined:
            return whole, at
        at = joined.end()


def without_comments(code):
    return re.sub(r'("(?:[^"\\\n]|\\.)*")|//[^\n]*', lambda m: m[1] or "", code)


def texts_in_code(path, code):
    code = without_comments(code)
    for m in re.finditer(r'\bLang\.([TCN])\(\s*', code):
        first, end = literal(code, m.end())
        if first is None:
            continue   # Lang.T(something worked out): its texts are marked where they are written
        if m[1] == "T":
            yield None, first, None
            continue
        comma = re.compile(r'\s*,\s*').match(code, end)
        second = literal(code, comma.end())[0] if comma else None
        if m[1] == "N" and second is None:
            yield None, first, None
        elif second is not None:
            yield first, second, None
    if path.name == "SensorTileDefinition.cs":
        for m in re.finditer(r'\b(Label|Description)\s*=\s*(?=")', code):
            text, _ = literal(code, m.end())
            if text:
                yield None, text, TILE_NAME if m[1] == "Label" else None


MARKED = re.compile(r"\{v:TF? '((?:[^'\\]|\\.)*)'((?:,\s*\w+=(?:'(?:[^'\\]|\\.)*'|[\w.]+))*)\}")
PLAIN = re.compile(r'(?<![\w:.])((?:\w+\.)?(?:Text|Content|ToolTip|Title|Header|HelpText|AutomationProperties\.Name))="([^"{][^"]*)"')


def texts_in_window(code):
    code = re.sub(r"<!--.*?-->", "", code, flags=re.S)
    for m in MARKED.finditer(code):
        english = re.sub(r"\\(.)", r"\1", html.unescape(m[1]))
        context = re.search(r"Context='((?:[^'\\]|\\.)*)'", m[2])
        yield (html.unescape(context[1]) if context else None), english.removeprefix("{}"), None


def unmarked_in_window(code):
    code = re.sub(r"<!--.*?-->", "", code, flags=re.S)
    for m in PLAIN.finditer(code):
        text = html.unescape(m[2])
        if re.search(r"[A-Za-z]{2,}", text) and text not in NOT_TRANSLATED:
            yield f'{m[1]}="{text}"'


def sources():
    skip = {"bin", "obj", "tests", "publish", "installer", "Core", "InGame\\src"}
    for path in sorted(REPO.rglob("*")):
        parts = path.relative_to(REPO).parts
        if path.suffix in (".cs", ".xaml") and not skip & set(parts):
            yield path, path.read_text(encoding="utf-8-sig")


def collect():
    texts = {}
    for path, code in sources():
        found = texts_in_window(code) if path.suffix == ".xaml" else texts_in_code(path, code)
        for context, english, note in found:
            text = texts.setdefault((context or "", english), Text(context, english))
            name = path.relative_to(REPO).as_posix()
            if name not in text.files:
                text.files.append(name)
            if note and note not in text.notes:
                text.notes.append(note)
    for text in texts.values():
        if re.search(r"\{\d", text.english):
            text.notes.append(PLACES)
    return texts


# ── gettext files ────────────────────────────────────────────────────────────────────

def quoted(text):
    return '"' + text.replace("\\", "\\\\").replace('"', '\\"').replace("\n", "\\n").replace("\t", "\\t") + '"'


def entry(text, translation="", comments=(), fuzzy=False):
    lines = [*comments, *(f"#. {n}" for n in text.notes), *(f"#: {f}" for f in text.files)]
    if fuzzy:
        lines.append("#, fuzzy")
    if text.context:
        lines.append("msgctxt " + quoted(text.context))
    return "\n".join([*lines, "msgid " + quoted(text.english), "msgstr " + quoted(translation)]) + "\n"


def template(texts):
    head = ("# Everything in Pulse that can be translated, written by tests/checks/languages.py --update.\n"
            "# Do not translate this file: see docs/TRANSLATING.md.\n"
            'msgid ""\nmsgstr ""\n"Content-Type: text/plain; charset=UTF-8\\n"\n')
    return head + "\n" + "\n".join(entry(t) for t in texts.values())


class Entry:
    def __init__(self):
        self.context = self.english = self.translation = None
        self.comments, self.fuzzy = [], False


def read_po(text):
    """The header's lines, and the entries by (context, English)."""
    entries, current, into = {}, Entry(), None

    def finish():
        nonlocal current, into
        if current.english is not None:
            entries[(current.context or "", current.english)] = current
        current, into = Entry(), None

    for raw in text.lstrip("\ufeff").splitlines():
        line = raw.strip()
        if line.startswith("#"):
            if into == "translation":
                finish()
            if line.startswith("#,"):
                current.fuzzy |= "fuzzy" in line
            elif line == "#" or line.startswith("# "):
                current.comments.append(line)
            continue
        if not line:
            continue
        m = re.match(r'(msgctxt|msgid|msgstr)?\s*"((?:[^"\\]|\\.)*)"$', line)
        if not m:
            raise ValueError(f"this line is not understood: {line[:80]}")
        name = {"msgctxt": "context", "msgid": "english", "msgstr": "translation"}.get(m[1])
        if name:
            if into == "translation":
                finish()
            into = name
            setattr(current, name, "")
        setattr(current, into, getattr(current, into) + unescape(m[2]))
    finish()
    return entries


def merge(texts, old):
    """A language file brought up to date. Keeps every finished translation."""
    head = old.get(("", ""))
    out = ["\n".join([*head.comments, 'msgid ""', 'msgstr ""',
                      *(quoted(line + "\n") for line in head.translation.strip("\n").split("\n"))]) + "\n"]
    for key, text in texts.items():
        was = old.get(key)
        out.append(entry(text, was.translation or "", was.comments, was.fuzzy) if was else entry(text))
    gone = [e for key, e in old.items() if key != ("", "") and key not in texts and e.translation]
    if gone:
        out.append("# No longer in Pulse. Kept in case the text comes back, or is still useful.\n")
        for e in gone:
            lines = (["msgctxt " + quoted(e.context)] if e.context else []) + ["msgid " + quoted(e.english), "msgstr " + quoted(e.translation)]
            out.append("\n".join("#~ " + line for line in lines) + "\n")
    return "\n".join(out)


def width(text):
    return sum(2 if unicodedata.east_asian_width(c) in "WF" else 1 for c in text)


def places(text):
    return sorted(set(re.findall(r"\{\d+(?::[^{}]*)?\}", text)))


def check_language(path, texts):
    code = path.stem
    try:
        old = read_po(path.read_text(encoding="utf-8"))
    except ValueError as error:
        check(f"{code}: the file can be read", False, str(error))
        return
    check(f"{code}: the file can be read", ("", "") in old, "" if ("", "") in old else "the first lines are missing")
    done = {k: e for k, e in old.items() if k in texts and e.translation and not e.fuzzy}
    wrong = [e.english[:50] for e in done.values() if places(e.english) != places(e.translation)
             or e.translation.count("{") != e.translation.count("}")]
    check(f"{code}: every {{0}} is where it should be", not wrong, "; ".join(wrong[:3]))
    long = [e.translation for k, e in done.items() if TILE_NAME in texts[k].notes
            and (width(e.translation) > LONGEST_TILE_NAME or len(e.translation.encode("utf-8")) > MOST_TILE_NAME_BYTES)]
    check(f"{code}: the tile names fit the in-game overlay", not long, "; ".join(long[:3]))
    new = [k for k in texts if k not in old]
    check(f"{code}: the file is up to date", not new, f"{len(new)} texts are missing; run languages.py --update" if new else "")
    print(f"        {code}: {len(done)} of {len(texts)} translated ({100 * len(done) // len(texts)} %)")


def main():
    texts = collect()
    if "--update" in sys.argv or "--new" in sys.argv:
        FOLDER.mkdir(exist_ok=True)
        TEMPLATE.write_text(template(texts), encoding="utf-8", newline="\n")
        if "--new" in sys.argv:
            code, name = sys.argv[sys.argv.index("--new") + 1:][:2]
            path = FOLDER / f"{code}.po"
            if path.exists():
                sys.exit(f"{path.name} exists already")
            path.write_text(f'msgid ""\nmsgstr ""\n"Language: {code}\\n"\n"X-Language-Name: {name}\\n"\n'
                            '"Content-Type: text/plain; charset=UTF-8\\n"\n', encoding="utf-8", newline="\n")
        for path in sorted(FOLDER.glob("*.po")):
            path.write_text(merge(texts, read_po(path.read_text(encoding="utf-8"))), encoding="utf-8", newline="\n")
        print(f"{len(texts)} texts in {TEMPLATE.relative_to(REPO)}")
        return

    print("Languages:\n")
    check("the text to translate was found", len(texts) > 300, f"{len(texts)} texts")
    unmarked = [f"{p.name}: {t}" for p, code in sources() if p.suffix == ".xaml" for t in unmarked_in_window(code)]
    check("all text in the windows is marked for translation", not unmarked, "; ".join(unmarked[:3]))
    current = TEMPLATE.read_text(encoding="utf-8") if TEMPLATE.exists() else ""
    check("Languages/pulse.pot matches the code", current == template(texts), "" if current == template(texts) else "run languages.py --update")
    for path in sorted(FOLDER.glob("*.po")):
        check_language(path, texts)
    print(f"\n{len(results) - failed} passed, {failed} failed")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    main()
