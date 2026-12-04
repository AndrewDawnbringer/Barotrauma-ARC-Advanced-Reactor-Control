"""Build check (SPEC 6.4): the localized command words must not collide.

Reads the word lists from src/Shared/ArcCommandWords.cs and the "arc.kw.*"
keys from every mod/Texts/*.xml. In each position (command, value, battery
option, pin option, help topic or command) two different English ids must
not fold (lower case, accents removed) to the same word, and every command
needs an arc.kw.<command> display word in every language. Exit code 1 on any
problem, so the build fails.
"""
import os
import re
import sys
import unicodedata
import xml.etree.ElementTree as ET

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def fold(word):
    d = unicodedata.normalize("NFD", word.strip().lower())
    return unicodedata.normalize("NFC", "".join(c for c in d if unicodedata.category(c) != "Mn"))


def lists():
    src = open(os.path.join(ROOT, "src", "Shared", "ArcCommandWords.cs"), encoding="utf-8").read()
    out = {}
    for name, body in re.findall(r"internal static readonly string\[\] (\w+) =\s*\{([^}]*)\}", src):
        out[name] = re.findall(r'"([^"]+)"', body)
    return out


def main():
    ids = lists()
    problems = []
    texts = os.path.join(ROOT, "mod", "Texts")
    for fn in sorted(os.listdir(texts)):
        if not fn.endswith(".xml"):
            continue
        root = ET.parse(os.path.join(texts, fn)).getroot()
        words = {el.tag: (el.text or "") for el in root}
        scopes = {}

        def add(scope, ident, key):
            m = scopes.setdefault(scope, {})
            for w in [ident] + [x.strip() for x in words.get(key, "").split(",") if x.strip()]:
                f = fold(w)
                if f in m and m[f] != ident:
                    problems.append("%s: %s word '%s' is both %s and %s" % (fn, scope, f, m[f], ident))
                m.setdefault(f, ident)

        for c in ids["Commands"]:
            if not words.get("arc.kw." + c, "").strip():
                problems.append("%s: missing arc.kw.%s" % (fn, c))
            add("command", c, "arc.kw." + c)
            add("help", c, "arc.kw." + c)
        for t in ids["Topics"]:
            add("help", t, "arc.help.topic." + t)
        for v in ids["Values"]:
            add("value", v, "arc.kw.val." + v)
            add("battery", v, "arc.kw.val." + v)
        for b in ids["BatteryOptions"]:
            add("battery", b, "arc.kw.battery." + b)
        for p in ids["PinOptions"]:
            add("pin", p, "arc.kw.pin." + p)
    for p in problems:
        print("error ARC0001: command words: " + p)
    if problems:
        return 1
    print("ARC command words: no collisions.")
    return 0


if __name__ == "__main__":
    sys.exit(main())