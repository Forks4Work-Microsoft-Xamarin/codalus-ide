#!/usr/bin/env python3
"""Compiles Godot's class reference into the API file the GDScript language service carries (ADR 0121).

Usage: python3 eng/godot-api.py <godot checkout> <tag> [output]

Reads `doc/classes/*.xml`, every `modules/*/doc_classes/*.xml` and `platform/*/doc_classes/*.xml` the
checkout has (`modules/gdscript/doc_classes/@GDScript.xml` among them), and writes
`src/Codalus.GDScript/Api/godot-api.json.gz` (or `output`; plain JSON when it doesn't end in `.gz`):
compact JSON with short keys, one class a line, sorted, gzipped without a name or a time, so the same
input gives the same bytes and two versions compare with `diff <(zcat old) <(zcat new)`. The library
embeds it as `godot-api.json.gz` (`GodotApi.Load`). Godot's class reference is MIT (Godot Engine
contributors). Example: python3 eng/godot-api.py ../godot 4.8-stable

Shape (keys absent when empty, false or the default):
  root        tag, v (version), docs (docs URL), c: [class]
  class       n name, i inherits, k kind (o object class, b built-in Variant type, g @GlobalScope or
              @GDScript, v Variant), s 1 for an engine singleton, ed 1 for an editor-only class,
              dep / exp deprecated or experimental note, d description, m methods, p properties,
              sg signals, cs constants, en enums, op operators, ct constructors, an annotations
  method      n, r return type (absent for void), a args, q qualifiers ("const", "static", "vararg",
              "virtual", "required", space-separated), d, dep, exp
  arg         n, t type, v default text
  property    n, t, s setter, g getter, v default, ov the class whose property it overrides, d, dep, exp
  signal      n, a args, d, dep, exp
  constant    n, v value, d, dep, exp
  enum        n, bf 1 for a bitfield, cs its constants (in declaration order)
  operator    o operator ("+", "==", "[]", "unary-", "~"…), r right operand type (absent for unary), t, d
  constructor a args, d
  annotation  n (with "@"), a args, q, d
Types: Godot's names; a typed array is "Array[T]"; an enum is "enum::Class.Enum" or "enum::Enum" (global),
a bitfield "bitfield::…".
"""

import glob
import gzip
import json
import os
import re
import sys
import xml.etree.ElementTree as ET

GLOBAL_SCOPES = ("@GlobalScope", "@GDScript")


def main() -> int:
    if len(sys.argv) < 3:
        print(__doc__.strip().splitlines()[2], file=sys.stderr)
        return 2
    root, tag = sys.argv[1], sys.argv[2]
    here = os.path.dirname(os.path.abspath(__file__))
    output = sys.argv[3] if len(sys.argv) > 3 else os.path.normpath(os.path.join(
        here, "..", "src", "Codalus.GDScript", "Api", "godot-api.json.gz"))

    version = read_version(root)
    docs_url = "https://docs.godotengine.org/en/" + (version.get("docs") or "stable")
    files = sorted(glob.glob(os.path.join(root, "doc", "classes", "*.xml")))
    files += sorted(glob.glob(os.path.join(root, "modules", "*", "doc_classes", "*.xml")))
    files += sorted(glob.glob(os.path.join(root, "platform", "*", "doc_classes", "*.xml")))
    if not any(os.path.basename(f) == "@GDScript.xml" for f in files):
        print("error: modules/gdscript/doc_classes/@GDScript.xml not found under " + root, file=sys.stderr)
        return 1

    trees = {}
    for path in files:
        element = ET.parse(path).getroot()
        trees[element.get("name")] = element

    converter = BBCode(docs_url)
    singletons = {m.get("name") for m in trees["@GlobalScope"].iter("member")}
    classes = [read_class(element, singletons, converter) for element in trees.values()]
    classes.sort(key=lambda c: c["n"])

    check_enums(classes)

    def dump(value) -> str:
        return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":"))

    # One class a line, so two versions compare line by line (zcat both, then diff).
    # Godot's version number leaves a patch of 0 out (version.h's GODOT_VERSION_NUMBER): "4.8.stable", "4.7.2.stable".
    number = "{major}.{minor}".format(**version) + (".{patch}".format(**version) if version.get("patch") else "")
    head = {"docs": docs_url, "tag": tag, "v": number + "." + version["status"]}
    text = '{"c":[\n' + ",\n".join(dump(c) for c in classes) + "\n]," + dump(head)[1:] + "\n"
    data = text.encode("utf-8")
    json.loads(data)
    os.makedirs(os.path.dirname(os.path.abspath(output)), exist_ok=True)
    if output.endswith(".gz"):
        # No file name and no time in the header: the same input gives the same bytes.
        with open(output, "wb") as raw, \
                gzip.GzipFile(filename="", mode="wb", fileobj=raw, mtime=0, compresslevel=9) as f:
            f.write(data)
    else:
        with open(output, "wb") as f:
            f.write(data)
    print(f"{output}: {len(classes)} classes, {len(data)} bytes of JSON, {os.path.getsize(output)} bytes written")
    return 0


def read_version(root: str) -> dict:
    values = {}
    with open(os.path.join(root, "version.py"), encoding="utf-8") as f:
        for line in f:
            m = re.match(r'\s*(\w+)\s*=\s*(?:"([^"]*)"|(\d+))', line)
            if m:
                values[m.group(1)] = m.group(2) if m.group(2) is not None else int(m.group(3))
    return values


def read_class(element, singletons, converter) -> dict:
    name = element.get("name")
    inherits = element.get("inherits")
    if name in GLOBAL_SCOPES:
        kind = "g"
    elif name == "Variant":
        kind = "v"
    elif inherits is None and name != "Object":
        kind = "b"
    else:
        kind = "o"

    c = {"n": name, "k": kind}
    put(c, "i", inherits)
    if name in singletons and kind == "o":
        c["s"] = 1
    if element.get("api_type") == "editor":
        c["ed"] = 1
    notes(c, element, converter)
    description = first_sentence(text_of(element, "description"), converter) \
        or first_sentence(text_of(element, "brief_description"), converter)
    put(c, "d", description)

    methods = [read_method(m, converter) for m in children(element, "methods", "method")]
    put(c, "m", sorted(methods, key=lambda m: m["n"]))

    properties = []
    for member in children(element, "members", "member"):
        p = {"n": member.get("name"), "t": type_of(member)}
        put(p, "s", member.get("setter"))
        put(p, "g", member.get("getter"))
        put(p, "v", member.get("default"))
        put(p, "ov", member.get("overrides"))
        notes(p, member, converter)
        put(p, "d", first_sentence(member.text, converter))
        properties.append(p)
    put(c, "p", sorted(properties, key=lambda p: p["n"]))

    signals = []
    for signal in children(element, "signals", "signal"):
        s = {"n": signal.get("name")}
        put(s, "a", args_of(signal))
        notes(s, signal, converter)
        put(s, "d", first_sentence(text_of(signal, "description"), converter))
        signals.append(s)
    put(c, "sg", sorted(signals, key=lambda s: s["n"]))

    constants, enums = [], {}
    for constant in children(element, "constants", "constant"):
        k = {"n": constant.get("name"), "v": constant.get("value")}
        notes(k, constant, converter)
        put(k, "d", first_sentence(constant.text, converter))
        enum = constant.get("enum")
        if enum:
            group = enums.setdefault(enum, {"n": enum, "cs": []})
            if constant.get("is_bitfield") == "true":
                group["bf"] = 1
            group["cs"].append(k)
        else:
            constants.append(k)
    put(c, "cs", constants)
    put(c, "en", sorted(enums.values(), key=lambda e: e["n"]))

    operators = []
    for operator in children(element, "operators", "operator"):
        o = {"o": operator.get("name").removeprefix("operator").strip(), "t": return_of(operator)}
        params = operator.findall("param")
        if params:
            o["r"] = type_of(params[0])
        put(o, "d", first_sentence(text_of(operator, "description"), converter))
        operators.append(o)
    put(c, "op", operators)

    constructors = []
    for constructor in children(element, "constructors", "constructor"):
        k = {}
        put(k, "a", args_of(constructor))
        put(k, "d", first_sentence(text_of(constructor, "description"), converter))
        constructors.append(k)
    put(c, "ct", constructors)

    annotations = []
    for annotation in children(element, "annotations", "annotation"):
        a = {"n": annotation.get("name")}
        put(a, "a", args_of(annotation))
        put(a, "q", annotation.get("qualifiers"))
        put(a, "d", first_sentence(text_of(annotation, "description"), converter))
        annotations.append(a)
    put(c, "an", sorted(annotations, key=lambda a: a["n"]))
    return c


def read_method(method, converter) -> dict:
    m = {"n": method.get("name")}
    returned = return_of(method)
    if returned != "void":
        m["r"] = returned
    put(m, "a", args_of(method))
    put(m, "q", method.get("qualifiers"))
    notes(m, method, converter)
    put(m, "d", first_sentence(text_of(method, "description"), converter))
    return m


def children(element, group, name):
    container = element.find(group)
    return [] if container is None else container.findall(name)


def args_of(element) -> list:
    args = []
    for param in sorted(element.findall("param"), key=lambda p: int(p.get("index", "0"))):
        a = {"n": param.get("name"), "t": type_of(param)}
        put(a, "v", param.get("default"))
        args.append(a)
    return args


def return_of(element) -> str:
    returned = element.find("return")
    return "void" if returned is None else type_of(returned)


def type_of(element) -> str:
    enum = element.get("enum")
    if enum:
        return ("bitfield::" if element.get("is_bitfield") == "true" else "enum::") + enum
    t = element.get("type") or "Variant"
    if t.endswith("[]"):
        return "Array[" + t[:-2] + "]"
    return t


def notes(target, element, converter) -> None:
    for attribute, key in (("deprecated", "dep"), ("experimental", "exp")):
        value = element.get(attribute)
        if value is not None:
            target[key] = first_sentence(value, converter) or ""


def text_of(element, name):
    child = element.find(name)
    return None if child is None else child.text


def put(target, key, value) -> None:
    if value not in (None, "", []):
        target[key] = value


def check_enums(classes) -> None:
    """Every enum a type names exists, so the loader can resolve it."""
    known = set()
    for c in classes:
        for e in c.get("en", []):
            known.add(e["n"] if c["n"] in GLOBAL_SCOPES else c["n"] + "." + e["n"])

    def types(c):
        for m in c.get("m", []):
            yield m.get("r", "void")
            yield from (a["t"] for a in m.get("a", []))
        yield from (p["t"] for p in c.get("p", []))
        for s in c.get("sg", []):
            yield from (a["t"] for a in s.get("a", []))
        for o in c.get("op", []):
            yield o["t"]
            yield o.get("r", "void")
        for k in c.get("ct", []):
            yield from (a["t"] for a in k.get("a", []))

    missing = set()
    for c in classes:
        for t in types(c):
            if "::" in t and t.split("::", 1)[1] not in known:
                missing.add(c["n"] + ": " + t)
    for line in sorted(missing):
        print("warning: unknown enum " + line, file=sys.stderr)


class BBCode:
    """Godot's documentation BBCode to Markdown, for one sentence of hover text."""

    CODE = re.compile(r"\[(code|kbd)(?:\s[^\]]*)?\](.*?)\[/\1\]", re.S)
    TYPED = re.compile(r"\[([A-Z][A-Za-z0-9_]*)\]\[lb\](.*?)\[rb\]")
    URL = re.compile(r"\[url=([^\]]+)\](.*?)\[/url\]", re.S)
    BARE_URL = re.compile(r"\[url\](.*?)\[/url\]", re.S)
    REFERENCE = re.compile(
        r"\[(method|member|signal|constant|enum|annotation|constructor|operator|theme_item|param)"
        r"\s+([^\]]+)\]")
    CLASS = re.compile(r"\[([A-Za-z@_][A-Za-z0-9_.]*)\]")
    DROP = re.compile(r"\[/?(?:u|center|color|font|font_size|img|gdscript|csharp|codeblocks?)(?:=[^\]]*)?\]")
    TAGS = {"b", "i", "s", "u", "br", "lb", "rb", "code", "kbd", "codeblock", "codeblocks", "gdscript",
            "csharp", "center", "url", "img", "color", "font", "font_size"}

    def __init__(self, docs_url: str):
        self.docs_url = docs_url

    def convert(self, text: str) -> str:
        text = text.replace("$DOCS_URL", self.docs_url)
        # Code, typed collections and link targets are set aside first, so nothing in them is read as a tag.
        kept = []

        def keep(value: str) -> str:
            kept.append(value)
            return "\0" + str(len(kept) - 1) + "\0"

        text = self.CODE.sub(lambda m: keep("`" + m.group(2).replace("[lb]", "[").replace("[rb]", "]") + "`"), text)
        # "[Array][lb][int][rb]" is one type: `Array[int]`.
        text = self.TYPED.sub(lambda m: keep("`" + m.group(1) + "[" + self.CLASS.sub(r"\1", m.group(2)) + "]`"), text)
        text = self.URL.sub(lambda m: "\1" + m.group(2) + "\2" + keep("(" + m.group(1) + ")"), text)
        text = self.BARE_URL.sub(lambda m: keep("<" + m.group(1) + ">"), text)

        def reference(m):
            target = m.group(2).strip()
            for prefix in ("@GlobalScope.", "@GDScript."):
                target = target.removeprefix(prefix)
            return "`" + target + "`"

        text = self.REFERENCE.sub(reference, text)
        text = self.DROP.sub("", text)
        text = text.replace("[b]", "**").replace("[/b]", "**")
        text = text.replace("[i]", "*").replace("[/i]", "*")
        text = text.replace("[s]", "~~").replace("[/s]", "~~")
        text = text.replace("[br]", " ")
        text = self.CLASS.sub(lambda m: m.group(0) if m.group(1) in self.TAGS else "`" + m.group(1) + "`", text)
        text = text.replace("[lb]", "[").replace("[rb]", "]")
        text = text.replace("\1", "[").replace("\2", "]")
        text = re.sub(r"\0(\d+)\0", lambda m: kept[int(m.group(1))], text)
        return re.sub(r"\s+", " ", text).strip()


# Never the end of a sentence ("etc." is when a capital follows).
ABBREVIATIONS = ("e.g", "i.e", "vs", "approx", "resp", "cf")


def first_sentence(text, converter: BBCode):
    if not text:
        return None
    # The first paragraph (a line of the XML), before any code block.
    paragraph = ""
    for line in text.strip().splitlines():
        line = line.strip()
        if line:
            paragraph = line
            break
    paragraph = re.split(r"\[codeblocks?\]", paragraph)[0].strip()
    if not paragraph:
        return None
    markdown = converter.convert(paragraph)
    in_code = False
    for i, ch in enumerate(markdown):
        if ch == "`":
            in_code = not in_code
        elif ch == "." and not in_code and (i + 1 == len(markdown) or markdown[i + 1] == " "):
            word = re.search(r"([A-Za-z.]*)$", markdown[:i]).group(1).lower()
            if word in ABBREVIATIONS or markdown[i + 2:i + 3].islower():
                continue
            return markdown[:i + 1]
    return markdown


if __name__ == "__main__":
    sys.exit(main())
