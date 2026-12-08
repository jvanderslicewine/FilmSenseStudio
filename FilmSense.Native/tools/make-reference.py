#!/usr/bin/env python3
"""
make-reference.py - builds the FilmSense SDK's searchable command reference: sdk/docs/reference.html.

INTERNAL tool (it sits beside FilmSense.Native, which is never shipped). Python 3.9+, standard library only.

    python FilmSense.Native/tools/make-reference.py

Every run reads the sources, so the page always follows the code:
    C#        FilmSense.Sdk/**/*.cs, FilmSense.Sdk.Ui/*.cs: public declarations and their /// comments
              (FilmSense.Sdk.xml / FilmSense.Sdk.Ui.xml, when built, are only cross-checked)
    C / C++   sdk/include/filmsense.h, sdk/include/filmsense.hpp
    Python    sdk/src/python/filmsense.py
    LabVIEW   derived from filmsense.h (Call Library Function Node settings for every function)

It then checks the page (well-formed, every command present, the search index) and exits 1 on a failed check.
"""
from __future__ import annotations

import ast
import html
import json
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field
from html.parser import HTMLParser
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SDK = REPO / "sdk"
OUT = SDK / "docs" / "reference.html"
HEADER = SDK / "include" / "filmsense.h"
HPP = SDK / "include" / "filmsense.hpp"
PYMOD = SDK / "src" / "python" / "filmsense.py"
CS_DIRS = [REPO / "FilmSense.Sdk", REPO / "FilmSense.Sdk.Ui"]
CS_XML = [REPO / "FilmSense.Sdk" / "bin" / "Release" / "net10.0" / "FilmSense.Sdk.xml",
          REPO / "FilmSense.Sdk.Ui" / "bin" / "Release" / "net10.0-desktop" / "FilmSense.Sdk.Ui.xml"]

LANGS = [("cs", "C#"), ("c", "C / C++"), ("py", "Python"), ("lv", "LabVIEW")]
AREAS = ["Getting started", "Measurements", "Models & layers", "Projects", "Fitting & statistics", "AI fit",
         "Instruments", "Model builder UI", "Licensing & library"]

esc = html.escape


def slug(s: str) -> str:
    return re.sub(r"[^a-z0-9]+", "-", s.lower()).strip("-")


def plain(h: str) -> str:
    """Text of an HTML fragment (for the search index)."""
    return html.unescape(re.sub(r"<[^>]+>", " ", h))


def version() -> str:
    m = re.search(r"<Version>([^<]+)</Version>", (REPO / "FilmSense.Sdk" / "FilmSense.Sdk.csproj").read_text(encoding="utf-8"))
    return m.group(1) if m else ""


@dataclass
class Param:
    name: str
    type: str = ""
    default: str | None = None
    doc: str = ""          # HTML


@dataclass
class Entry:
    lang: str
    id: str
    area: str
    group: str             # group key within the area (type name, header group)
    kind: str              # "class", "method", "function", "property", ...
    name: str              # display name
    signature: str = ""    # plain text, escaped at render
    summary: str = ""      # HTML
    params: list = field(default_factory=list)
    param_head: str = "Parameters"
    returns: str = ""      # HTML
    notes: str = ""        # HTML
    example: str = ""      # code
    extra: str = ""        # HTML (tables)
    parent: str = ""       # id of the group's card
    is_card: bool = False
    search_extra: str = ""


# ======================================================================================================================
# C# : declarations and /// comments from the source
# ======================================================================================================================

def _skip_char(s: str, i: int) -> int:
    j, n = i + 1, len(s)
    while j < n and s[j] != "'":
        if s[j] == "\\":
            j += 1
        if j < n and s[j] == "\n":
            return j
        j += 1
    return min(j + 1, n)


def _skip_hole(s: str, j: int) -> int:
    n, depth = len(s), 0
    while j < n:
        c = s[j]
        if c == '"' or (c in "$@" and j + 1 < n and s[j + 1] in '"$@'):
            j = _skip_string(s, j)
            continue
        if c == "'":
            j = _skip_char(s, j)
            continue
        if c == "{":
            depth += 1
        elif c == "}":
            if depth == 0:
                return j + 1
            depth -= 1
        j += 1
    return n


def _skip_string(s: str, i: int) -> int:
    """i at a string literal (optional $ / @ prefixes); returns the index after it."""
    n, j, dollars, verbatim = len(s), i, 0, False
    while j < n and s[j] in "$@":
        dollars += s[j] == "$"
        verbatim |= s[j] == "@"
        j += 1
    q = 0
    while j + q < n and s[j + q] == '"':
        q += 1
    if q >= 3:   # raw string literal
        end = s.find('"' * q, j + q)
        return n if end < 0 else end + q
    if q == 2 and not verbatim:
        return j + 2
    j += 1
    while j < n:
        c = s[j]
        if verbatim:
            if c == '"':
                if j + 1 < n and s[j + 1] == '"':
                    j += 2
                    continue
                return j + 1
        else:
            if c == "\\":
                j += 2
                continue
            if c == '"':
                return j + 1
            if c == "\n":
                return j
        if dollars and c == "{":
            if j + 1 < n and s[j + 1] == "{":
                j += 2
                continue
            j = _skip_hole(s, j + 1)
            continue
        j += 1
    return n


def blank_cs(src: str) -> str:
    """The source with comments, preprocessor lines and string/char literals replaced by spaces (same length), so
    braces, parentheses and semicolons can be counted."""
    out, n, i, line_start = list(src), len(src), 0, True

    def blank(a, b):
        for k in range(a, min(b, n)):
            if out[k] not in "\r\n":
                out[k] = " "

    while i < n:
        c = src[i]
        if c == "\n":
            line_start = True
            i += 1
            continue
        if line_start and c in " \t\r":
            i += 1
            continue
        if line_start and c == "#":
            j = src.find("\n", i)
            j = n if j < 0 else j
            blank(i, j)
            i = j
            continue
        line_start = False
        if src.startswith("//", i):
            j = src.find("\n", i)
            j = n if j < 0 else j
            blank(i, j)
            i = j
        elif src.startswith("/*", i):
            j = src.find("*/", i + 2)
            j = n if j < 0 else j + 2
            blank(i, j)
            i = j
        elif c == '"' or (c in "$@" and i + 1 < n and src[i + 1] in '"$@'):
            j = _skip_string(src, i)
            blank(i, j)
            i = j
        elif c == "'":
            j = _skip_char(src, i)
            blank(i, j)
            i = j
        else:
            i += 1
    return "".join(out)


MODIFIERS = {"public", "internal", "private", "protected", "file", "static", "readonly", "const", "sealed", "override",
             "virtual", "abstract", "async", "new", "partial", "unsafe", "extern", "required", "volatile"}
ACCESS = {"public", "internal", "private", "protected", "file"}
VALUE_TYPES = {"double", "int", "bool", "long", "float", "byte", "char", "decimal", "short", "uint", "ulong",
               "DateOnly", "DateTime", "TimeSpan", "Guid", "CancellationToken", "EmaMethod", "GradeShape",
               "ParameterGroupKind", "Color"}


@dataclass
class CsDecl:
    kind: str                      # class/record/struct/interface/enum, method, ctor, property, field, const, event, enummember
    name: str
    owner: str = ""                # enclosing type name ("" for top-level types)
    namespace: str = ""
    access: str = "private"
    mods: list = field(default_factory=list)
    type: str = ""                 # return/property/field type
    params: list = field(default_factory=list)   # [Param]
    signature: str = ""
    doc: ET.Element | None = None
    members: list = field(default_factory=list)  # for types
    record_params: list = field(default_factory=list)
    bases: str = ""
    accessors: str = ""
    value: str | None = None
    file: str = ""
    line: int = 0
    is_public: bool = False


def _collapse(s: str) -> str:
    return re.sub(r"\s+", " ", s).strip()


def _find_stop(b: str, i: int, end: int):
    depth, k = 0, i
    while k < end:
        c = b[k]
        if c in "([":
            depth += 1
        elif c in ")]":
            depth -= 1
        elif depth == 0:
            if c in "{;}":
                return k, c
            if c == "=":
                nxt = b[k + 1] if k + 1 < end else ""
                prv = b[k - 1] if k > 0 else ""
                if nxt == ">":
                    return k, "=>"
                if nxt == "=" or prv in "!<>=":
                    k += 2 if nxt == "=" else 1
                    continue
                return k, "="
        k += 1
    return end, None


def _match(b: str, i: int, open_c: str = "{", close_c: str = "}") -> int:
    depth = 0
    for k in range(i, len(b)):
        if b[k] == open_c:
            depth += 1
        elif b[k] == close_c:
            depth -= 1
            if depth == 0:
                return k + 1
    return len(b)


def _skip_statement(b: str, i: int) -> int:
    depth = 0
    for k in range(i, len(b)):
        c = b[k]
        if c in "([{":
            depth += 1
        elif c in ")]}":
            depth -= 1
            if depth < 0:
                return k
        elif c == ";" and depth == 0:
            return k + 1
    return len(b)


def _skip_attributes(b: str, i: int, end: int) -> int:
    while True:
        while i < end and b[i].isspace():
            i += 1
        if i < end and b[i] == "[":
            i = _match(b, i, "[", "]")
            continue
        return i


def _split_top(text_b: str, text_o: str, sep: str = ","):
    """Splits at top-level separators (outside () [] {} <>), returning original-text pieces."""
    parts, depth, last = [], 0, 0
    for k, c in enumerate(text_b):
        if c in "([{<":
            depth += 1
        elif c in ")]}>":
            depth -= 1
        elif c == sep and depth == 0:
            parts.append(text_o[last:k])
            last = k + 1
    parts.append(text_o[last:])
    return [p for p in parts if p.strip()]


def _strip_mods(text: str):
    words, mods = text.split(), []
    while words and words[0] in MODIFIERS | {"event"}:
        mods.append(words.pop(0))
    return mods, " ".join(words)


def _parse_params(pb: str, po: str) -> list:
    out = []
    for raw in _split_top(pb, po):
        s = _collapse(re.sub(r"^\s*\[[^\]]*\]\s*", "", raw))
        default = None
        bb = blank_cs(s)
        d = 0
        for k, c in enumerate(bb):
            if c in "([{<":
                d += 1
            elif c in ")]}>":
                d -= 1
            elif c == "=" and d == 0:
                default = s[k + 1:].strip()
                s = s[:k].strip()
                break
        m = re.search(r"([A-Za-z_]\w*)$", s)
        if not m:
            continue
        out.append(Param(m.group(1), s[:m.start()].strip(), default))
    return out


def _accessors(block_b: str) -> str:
    acc = []
    for m in re.finditer(r"\b(?:(private|protected|internal)\s+)?(get|set|init)\b", block_b):
        if m.group(1) is None:
            acc.append(m.group(2))
    return "{ " + " ".join(a + ";" for a in acc) + " }" if acc else "{ }"


def _doc_before(lines, li):
    buf, j = [], li - 1
    while j >= 0 and lines[j].strip().startswith("///"):
        buf.append(lines[j].strip()[3:])
        j -= 1
    if not buf:
        return None
    buf.reverse()
    text = "\n".join(s[1:] if s.startswith(" ") else s for s in buf)
    for attempt in (text, re.sub(r"&(?!\w+;|#\d+;)", "&amp;", text)):
        try:
            return ET.fromstring("<doc>" + attempt + "</doc>")
        except ET.ParseError:
            continue
    d = ET.Element("doc")
    s = ET.SubElement(d, "summary")
    s.text = re.sub(r"<[^>]+>", "", text)
    return d


class CsFile:
    def __init__(self, path: Path):
        self.path = path
        self.src = path.read_text(encoding="utf-8-sig")
        self.b = blank_cs(self.src)
        self.lines = self.src.split("\n")
        self.line_starts = [0]
        for ln in self.lines[:-1]:
            self.line_starts.append(self.line_starts[-1] + len(ln) + 1)
        m = re.search(r"^\s*namespace\s+([\w.]+)\s*;", self.b, re.M)
        self.namespace = m.group(1) if m else ""
        self.types: list[CsDecl] = []
        start, end = 0, len(self.b)
        if not m:
            mb = re.search(r"^\s*namespace\s+([\w.]+)\s*\{", self.b, re.M)
            if mb:
                self.namespace = mb.group(1)
                start = mb.end() - 1
                end = _match(self.b, start) - 1
                start += 1
        else:
            start = m.end()
        self.scan(start, end, None, self.types)

    def line_of(self, pos: int) -> int:
        lo, hi = 0, len(self.line_starts) - 1
        while lo < hi:
            mid = (lo + hi + 1) // 2
            if self.line_starts[mid] <= pos:
                lo = mid
            else:
                hi = mid - 1
        return lo

    def scan(self, i: int, end: int, owner: CsDecl | None, out: list):
        b, src = self.b, self.src
        while i < end:
            while i < end and (b[i].isspace() or b[i] == ";"):
                i += 1
            if i >= end or b[i] == "}":
                return
            decl_start = i
            hs = _skip_attributes(b, i, end)
            k, stop = _find_stop(b, hs, end)
            if stop is None or stop == "}":
                return
            hb, ho = b[hs:k], src[hs:k]
            li = self.line_of(decl_start)
            doc = _doc_before(self.lines, li)
            paren = hb.find("(")
            upto = hb if paren < 0 else hb[:paren]
            tm = re.search(r"\b(record\s+struct|record\s+class|class|struct|interface|enum|record)\s+([A-Za-z_]\w*)", upto)
            if tm and "delegate" not in upto.split():
                d = self.type_decl(hb, ho, tm, owner, doc, li)
                out.append(d)
                if stop == "{":
                    close = _match(b, k)
                    if d.kind == "enum":
                        self.enum_members(k + 1, close - 1, d)
                    else:
                        self.scan(k + 1, close - 1, d, d.members)
                    i = close
                else:
                    i = _skip_statement(b, k) if stop != ";" else k + 1
                continue
            # a member
            if stop == "{":
                nxt = _match(b, k)
                j = nxt
                while j < end and b[j].isspace():
                    j += 1
                if j < end and b[j] == "=":
                    nxt = _skip_statement(b, j)
                    value = _collapse(src[j + 1:nxt - 1]) if nxt - 1 > j else None
                else:
                    value = None
                body_b = b[k:_match(b, k)]
            elif stop == "=>":
                nxt = _skip_statement(b, k)
                body_b, value = "", None
            elif stop == "=":
                nxt = _skip_statement(b, k)
                body_b, value = "", None
            else:   # ";"
                nxt = k + 1
                body_b, value = "", None
            if owner is not None:
                stmt_b, stmt_o = b[hs:nxt], src[hs:nxt]
                self.member_decl(hb, ho, stop, body_b, value, stmt_b, stmt_o, owner, doc, li)
            i = nxt

    def type_decl(self, hb, ho, tm, owner, doc, li) -> CsDecl:
        mods, _ = _strip_mods(_collapse(hb[:tm.start()]))
        kind = tm.group(1).split()[0]
        name = tm.group(2)
        access = next((m for m in mods if m in ACCESS), "internal" if owner is None else "private")
        rest_b, rest_o = hb[tm.end():], ho[tm.end():]
        rparams, bases = [], ""
        rb = rest_b.lstrip()
        off = len(rest_b) - len(rb)
        if rb.startswith("("):
            close = _match(rest_b, off, "(", ")")
            rparams = _parse_params(rest_b[off + 1:close - 1], rest_o[off + 1:close - 1])
            rest_o, rest_b = rest_o[close:], rest_b[close:]
        bm = re.search(r":\s*(.+)$", _collapse(rest_o), re.S)
        if bm:
            bases = re.sub(r"\(.*?\)", "", bm.group(1)).strip()
        d = CsDecl(kind=kind, name=name, owner=owner.name if owner else "", namespace=self.namespace, access=access,
                   mods=mods, doc=doc, record_params=rparams, bases=bases, file=self.path.name, line=li + 1)
        d.is_public = access == "public" and (owner is None or owner.is_public)
        shown_mods = [m for m in mods if m in ("public", "static", "sealed", "abstract")]
        decl = " ".join(shown_mods + [tm.group(1).replace("record class", "record"), name])
        if rparams:
            decl += "(" + ", ".join(_param_text(p) for p in rparams) + ")"
        if bases:
            decl += " : " + bases
        d.signature = decl
        return d

    def enum_members(self, i, end, d: CsDecl):
        b, src = self.b, self.src
        for piece_start, piece in self._enum_pieces(i, end):
            name = re.match(r"\s*([A-Za-z_]\w*)", piece)
            if not name:
                continue
            pos = piece_start + name.start(1)
            li = self.line_of(pos)
            val = piece.split("=", 1)[1].strip() if "=" in piece else None
            m = CsDecl(kind="enummember", name=name.group(1), owner=d.name, namespace=self.namespace, access="public",
                       doc=_doc_before(self.lines, li), value=val, file=self.path.name, line=li + 1)
            m.is_public = d.is_public
            d.members.append(m)

    def _enum_pieces(self, i, end):
        b, src = self.b, self.src
        depth, last = 0, i
        for k in range(i, end + 1):
            c = b[k] if k < end else ","
            if c in "([{":
                depth += 1
            elif c in ")]}":
                depth -= 1
            elif c == "," and depth == 0:
                s = _skip_attributes(b, last, k)
                if b[s:k].strip():
                    yield s, src[s:k]
                last = k + 1

    def member_decl(self, hb, ho, stop, body_b, value, stmt_b, stmt_o, owner: CsDecl, doc, li):
        h = hb.rstrip()
        if re.search(r"\boperator\b|\bthis\s*\[|~\s*[A-Za-z_]", h):
            return
        core_end = len(h)
        wm = re.search(r"\swhere\s+[A-Za-z_]\w*\s*:", h)
        if wm:
            core_end = wm.start()
        core = h[:core_end].rstrip()
        im = re.search(r"\)\s*:\s*(base|this)\s*\(", core)
        if im:
            core = core[:im.start() + 1]
        words = _collapse(core).split()
        mods = []
        for w in words:
            if w in MODIFIERS or w == "event":
                mods.append(w)
            else:
                break
        access = next((m for m in mods if m in ACCESS), "public" if owner.kind == "interface" else "private")
        is_public = access == "public" and owner.is_public
        base = dict(owner=owner.name, namespace=self.namespace, access=access, doc=doc, file=self.path.name,
                    line=li + 1)
        if core.endswith(")"):
            # method or constructor
            k, depth = len(core) - 1, 0
            while k >= 0:
                if core[k] == ")":
                    depth += 1
                elif core[k] == "(":
                    depth -= 1
                    if depth == 0:
                        break
                k -= 1
            before = core[:k].rstrip()
            gen = ""
            if before.endswith(">"):
                g = _match_back(before)
                gen = _collapse(ho[g:len(before)])
                before = before[:g].rstrip()
            nm = re.search(r"([A-Za-z_]\w*)$", before)
            if not nm:
                return
            name = nm.group(1)
            pre_o = _collapse(ho[:nm.start()])
            mods2, rtype = _strip_mods(pre_o)
            params = _parse_params(hb[k + 1:len(core) - 1], ho[k + 1:len(core) - 1])
            is_ctor = rtype == "" and name == owner.name
            d = CsDecl(kind="ctor" if is_ctor else "method", name=name, mods=mods2, type=_collapse(rtype),
                       params=params, **base)
            d.is_public = is_public
            shown = [m for m in mods2 if m in ("static", "abstract", "virtual", "override")]
            sig = " ".join(shown + ([d.type] if d.type else []) + [name + gen])
            d.signature = sig + "(" + ", ".join(_param_text(p) for p in params) + ")"
            owner.members.append(d)
            return
        if "event" in mods:
            for name, typ, _ in self._declarators(stmt_b, stmt_o, event=True):
                d = CsDecl(kind="event", name=name, mods=mods, type=typ, **base)
                d.is_public = is_public
                d.signature = " ".join([m for m in mods if m == "static"] + ["event", typ, name])
                owner.members.append(d)
            return
        if stop in ("{", "=>"):
            nm = re.search(r"([A-Za-z_]\w*)\s*$", core)
            if not nm:
                return
            name = nm.group(1)
            mods2, ptype = _strip_mods(_collapse(ho[:nm.start()]))
            acc = _accessors(body_b) if stop == "{" else "{ get; }"
            d = CsDecl(kind="property", name=name, mods=mods2, type=ptype, accessors=acc, value=value, **base)
            d.is_public = is_public
            shown = [m for m in mods2 if m in ("static", "abstract", "virtual", "override")]
            d.signature = " ".join(shown + [ptype, name, acc])
            owner.members.append(d)
            return
        # fields / constants
        for name, typ, val in self._declarators(stmt_b, stmt_o):
            kind = "const" if "const" in mods else "field"
            d = CsDecl(kind=kind, name=name, mods=mods, type=typ, value=val, **base)
            d.is_public = is_public
            shown = [m for m in mods if m in ("static", "readonly", "const")]
            sig = " ".join(shown + [typ, name])
            if kind == "const" and val is not None and len(val) <= 60:
                sig += " = " + val
            d.signature = sig
            owner.members.append(d)

    def _declarators(self, stmt_b, stmt_o, event=False):
        sb = stmt_b.rstrip().rstrip(";")
        so = stmt_o[:len(sb)]
        hs = _skip_attributes(sb, 0, len(sb))
        sb, so = sb[hs:], so[hs:]
        pieces = _split_top(sb, so)
        out, typ = [], ""
        for n, piece in enumerate(pieces):
            pb = blank_cs(piece)
            eq = pb.find("=")
            head = piece if eq < 0 else piece[:eq]
            val = None if eq < 0 else _collapse(piece[eq + 1:])
            head = _collapse(head)
            if n == 0:
                mods, rest = _strip_mods(head)
                if rest.startswith("event "):
                    rest = rest[6:]
                parts = rest.rsplit(" ", 1)
                if len(parts) != 2:
                    continue
                typ, name = parts
            else:
                name = head
            out.append((name, typ, val))
        return out


def _match_back(s: str) -> int:
    depth = 0
    for k in range(len(s) - 1, -1, -1):
        if s[k] == ">":
            depth += 1
        elif s[k] == "<":
            depth -= 1
            if depth == 0:
                return k
    return 0


def _param_text(p: Param) -> str:
    t = f"{p.type} {p.name}".strip()
    return t + (f" = {p.default}" if p.default is not None else "")


# ---- /// comments to HTML ----------------------------------------------------------------------------------------------

def _inline(el: ET.Element, ctx: str) -> str:
    """Contents of a doc element as HTML (text and inline tags)."""
    out = [esc(el.text or "")]
    for ch in el:
        tag = ch.tag
        if tag in ("see", "seealso"):
            cref = ch.get("cref")
            if cref:
                text = "".join(ch.itertext()).strip()
                out.append(f'<cref t="{esc(cref)}" c="{esc(ctx)}">{esc(text)}</cref>')
            elif ch.get("langword"):
                out.append(f"<code>{esc(ch.get('langword'))}</code>")
            elif ch.get("href"):
                out.append(f'<a href="{esc(ch.get("href"))}">{esc("".join(ch.itertext()) or ch.get("href"))}</a>')
        elif tag in ("paramref", "typeparamref"):
            out.append(f"<code>{esc(ch.get('name', ''))}</code>")
        elif tag == "c":
            out.append(f"<code>{esc(''.join(ch.itertext()))}</code>")
        elif tag == "code":
            out.append(f"<pre><code>{esc(_dedent(''.join(ch.itertext())))}</code></pre>")
        elif tag == "para":
            out.append(f"<p>{_inline(ch, ctx)}</p>")
        elif tag == "br":
            out.append("<br>")
        elif tag in ("b", "strong", "i", "em"):
            out.append(f"<{tag}>{_inline(ch, ctx)}</{tag}>")
        elif tag == "list":
            items = []
            for it in ch.findall("item"):
                term, desc = it.find("term"), it.find("description")
                if term is not None or desc is not None:
                    t = f"<b>{_inline(term, ctx)}</b> " if term is not None else ""
                    items.append(f"<li>{t}{_inline(desc, ctx) if desc is not None else ''}</li>")
                else:
                    items.append(f"<li>{_inline(it, ctx)}</li>")
            tagname = "ol" if ch.get("type") == "number" else "ul"
            out.append(f"<{tagname}>{''.join(items)}</{tagname}>")
        else:
            out.append(_inline(ch, ctx))
        out.append(esc(ch.tail or ""))
    return "".join(out)


def _dedent(code: str) -> str:
    lines = code.strip("\n").split("\n")
    ind = min((len(l) - len(l.lstrip()) for l in lines if l.strip()), default=0)
    return "\n".join(l[ind:] for l in lines)


def _tidy(h: str) -> str:
    h = re.sub(r"[ \t]*\n[ \t]*", " ", h) if "<pre>" not in h else _tidy_keep_pre(h)
    return re.sub(r"  +", " ", h).strip()


def _tidy_keep_pre(h: str) -> str:
    parts = re.split(r"(<pre>.*?</pre>)", h, flags=re.S)
    return "".join(p if p.startswith("<pre>") else re.sub(r"[ \t]*\n[ \t]*", " ", p) for p in parts)


def doc_parts(doc: ET.Element | None, ctx: str):
    if doc is None:
        return "", "", {}, "", ""
    summary = _tidy(_inline(doc.find("summary"), ctx)) if doc.find("summary") is not None else ""
    remarks = _tidy(_inline(doc.find("remarks"), ctx)) if doc.find("remarks") is not None else ""
    params = {p.get("name"): _tidy(_inline(p, ctx)) for p in doc.findall("param")}
    returns = _tidy(_inline(doc.find("returns"), ctx)) if doc.find("returns") is not None else ""
    value = _tidy(_inline(doc.find("value"), ctx)) if doc.find("value") is not None else ""
    if remarks:
        summary = summary + f"<p>{remarks}</p>"
    exc = [f'<li><cref t="{esc(e.get("cref", ""))}" c="{esc(ctx)}"></cref>: {_tidy(_inline(e, ctx))}</li>'
           for e in doc.findall("exception")]
    if exc:
        returns += ("<br>" if returns else "") + "<b>Throws</b><ul>" + "".join(exc) + "</ul>"
    return summary, value, params, returns, ""


CS_AREA = {
    "Measurement": "Measurements",
    "FilmModel": "Models & layers", "ModelLayer": "Models & layers", "Material": "Models & layers",
    "Oscillator": "Models & layers", "ModelOptions": "Models & layers", "ModelParameter": "Models & layers",
    "ParameterGroup": "Models & layers", "LabeledParameter": "Models & layers", "ParameterGroupKind": "Models & layers",
    "GradeShape": "Models & layers", "EmaMethod": "Models & layers", "LibraryMaterial": "Models & layers",
    "DiagramTheme": "Models & layers",
    "FilmProject": "Projects", "ProjectSample": "Projects",
    "Fitting": "Fitting & statistics", "FitResult": "Fitting & statistics", "FittedParameter": "Fitting & statistics",
    "SmoothCurve": "Fitting & statistics", "NkFitResult": "Fitting & statistics",
    "AiFitting": "AI fit", "AiFitResult": "AI fit",
    "Instrument": "Instruments", "ICalibrationGuide": "Instruments", "InstrumentInfo": "Instruments",
    "AlignmentReading": "Instruments", "CalibrationProgress": "Instruments", "CalibrationResult": "Instruments",
    "InstrumentException": "Instruments", "InstrumentControl": "Instruments",
    "ModelBuilder": "Model builder UI", "SpectrumPlot": "Model builder UI", "PoweredByFilmSense": "Model builder UI",
    "WindowPicture": "Model builder UI",
    "FilmSenseSdk": "Licensing & library", "License": "Licensing & library", "Attribution": "Licensing & library",
    "IAttributionBadge": "Licensing & library", "MachineIdentity": "Licensing & library",
    "LicenseException": "Licensing & library", "AttributionException": "Licensing & library",
    "LicenseCheckIn": "Licensing & library", "LicenseNotice": "Licensing & library",
}
CS_ORDER = list(CS_AREA)
SKIP_MEMBERS = {"Equals", "GetHashCode", "Deconstruct", "PrintMembers", "<Clone>$", "EqualityContract"}

# Members the source documents only inside their type's summary (record positional properties) or not at all: the page
# uses this text, and the generator still lists them as missing a /// summary.
CS_FALLBACK = {
    "ModelParameter.Key": "The model-wide name used to read or set the parameter (<code>Thickness.Layer1</code>, "
                          "<code>A.Layer1</code>, <code>Amp.Osc0.Layer2</code>, <code>NonUniformityPct</code>).",
    "ModelParameter.Name": "The name FS Studio shows.",
    "ModelParameter.Value": "The value.",
    "ModelParameter.Fit": "True when the parameter is fitted.",
    "ModelParameter.Min": "The lower end of the fit range.",
    "ModelParameter.Max": "The upper end of the fit range.",
    "ModelParameter.Unit": 'The unit ("nm", "eV", or empty).',
    "ModelParameter.Layer": "The layer number (null for a model-wide parameter such as the angle offset).",
    "ParameterGroup.Title": "The group's title, as FS Studio shows it.",
    "ParameterGroup.Kind": 'What the group holds (<cref t="ParameterGroupKind" c="ParameterGroup"></cref>).',
    "ParameterGroup.AccentColor": 'The oscillator\'s accent color ("#RRGGBB"), or null.',
    "ParameterGroup.OscillatorIndex": "The oscillator's index in the layer, for an oscillator's group; else null.",
    "ParameterGroup.Enabled": "False for a switched-off oscillator.",
    "ParameterGroup.Lines": "The parameters, line by line, as FS Studio lays them out.",
    "LabeledParameter.Label": 'The label FS Studio shows ("ε∞", "Amp.1", "%Mat2").',
    "LabeledParameter.Parameter": "The parameter.",
    "LibraryMaterial.Name": "The material's name.",
    "LibraryMaterial.Category": "Its category in the library.",
    "LibraryMaterial.FilePath": "Its material file.",
    "FitResult.Rmse": "The RMSE after the fit.",
    "FitResult.Parameters": "The fitted parameters, in the order of the covariance and correlation rows and columns.",
    "FittedParameter.Key": "The parameter key (<code>Thickness.Layer2</code>).",
    "FittedParameter.Value": "The fitted value.",
    "FittedParameter.Error": "The 90 % error bar (NaN when not determined).",
    "FittedParameter.Unit": 'The unit ("nm", "eV", or empty).',
    "FittedParameter.Max": "The upper end of the fit range.",
    "SmoothCurve.Wavelengths": "Wavelengths in nm (a 1 nm grid).",
    "SmoothCurve.N": "The model's N at each wavelength.",
    "SmoothCurve.C": "The model's C at each wavelength.",
    "SmoothCurve.S": "The model's S at each wavelength.",
    "NkFitResult.RmseBefore": "The RMSE before the n,k fit.",
    "NkFitResult.Rmse": "The RMSE after the n,k fit.",
    "NkFitResult.Wavelengths": "The measured wavelengths, nm.",
    "NkFitResult.N": "The fitted n at each wavelength.",
    "NkFitResult.K": "The fitted k at each wavelength.",
    "Instrument.IsConnected": "True while the connection to the instrument is up.",
    "Instrument.DisconnectAsync": "Disconnects from the instrument.",
    "Instrument.DisposeAsync": "Disconnects (so <code>await using</code> closes the connection).",
    "Instrument.LoadWaferMessage": 'The message of the calibration\'s first step (FS Studio\'s wording); see '
                                   '<cref t="LoadWaferTitle" c="Instrument"></cref>.',
    "InstrumentInfo.SerialNumber": "The instrument's serial number.",
    "InstrumentInfo.Firmware": "The firmware version.",
    "InstrumentInfo.Leds": "How many LEDs (wavelengths) it measures.",
    "InstrumentInfo.NominalAngle": "The nominal angle of incidence, in degrees.",
    "AlignmentReading.X": "The spot's horizontal offset (aligned within ±0.02).",
    "AlignmentReading.Y": "The spot's vertical offset (aligned within ±0.02).",
    "AlignmentReading.Intensity": "The signal (usable at 1 or more).",
    "AlignmentReading.Tolerance": "The alignment tolerance for X and Y: ±0.02.",
    "AlignmentReading.XWithin": "X is within the tolerance.",
    "AlignmentReading.YWithin": "Y is within the tolerance.",
    "AlignmentReading.SignalOk": "The signal is usable (Intensity ≥ 1).",
    "AlignmentReading.IsAligned": "X and Y within ±0.02 with a usable signal.",
    "CalibrationProgress.Fraction": "How far the calibration is, 0 to 1.",
    "CalibrationProgress.Text": "What it is doing.",
    "CalibrationResult.Succeeded": "True when the calibration succeeded.",
    "CalibrationResult.Cancelled": "True when it was cancelled.",
    "CalibrationResult.Message": "The outcome, in a sentence.",
    "ModelBuilder.ModelProperty": 'The dependency property behind <cref t="Model" c="ModelBuilder"></cref> (for data binding).',
    "ModelBuilder.ctor": 'Creates the model builder. It pins the "Powered by Film Sense" badge to its window when it loads.',
    "SpectrumPlot.ctor": "Creates the graph.",
    "PoweredByFilmSense.ctor": 'Creates a badge; <cref t="PinTo" c="PoweredByFilmSense"></cref> places one in a window.',
    "License.Format": "The format of the first, internal development license files (\"FilmSense-License-1\"); <cref t=\"SupportedFormats\" c=\"License\"></cref> lists what this build reads.",
    "License.Features": 'The features the license file lists ("ai", "sdk", "studio"). Any valid license unlocks everything.',
    "License.Issued": "The day it was issued (UTC).",
    "License.HasFeature": "True when the license file lists <code>feature</code>. Informational: any valid license unlocks everything.",
    "Attribution.Text": 'The badge\'s text: "Powered by Film Sense".',
    "ModelLayer.IsSubstrate": "True for the substrate (layer 0).",
    "ModelLayer.IsRoughness": "True for the roughness layer.",
    "ModelLayer.IsBackside": "True for a backside film.",
}


def collect_cs():
    files = []
    for d in CS_DIRS:
        for p in sorted(d.rglob("*.cs")):
            if any(part in ("bin", "obj") for part in p.parts):
                continue
            files.append(CsFile(p))
    types = []

    def walk(ts):
        for t in ts:
            types.append(t)
            walk([m for m in t.members if m.kind in ("class", "record", "struct", "interface", "enum")])
    for f in files:
        walk(f.types)
    return files, types


def cs_entries(types):
    entries, undocumented, missing_area = [], [], []
    public_types = [t for t in types if t.is_public]
    public_types.sort(key=lambda t: (CS_ORDER.index(t.name) if t.name in CS_ORDER else 999, t.name))
    for t in public_types:
        area = CS_AREA.get(t.name)
        if area is None:
            missing_area.append(t.name)
            area = "Licensing & library"
        tid = f"cs-{t.name}"
        summary, value, pdocs, returns, _ = doc_parts(t.doc, t.name)
        if not summary:
            undocumented.append(f"{t.name} (type)")
        card = Entry("cs", tid, area, t.name, t.kind, t.name, t.signature, summary, is_card=True)
        card.notes = f"Namespace <code>{esc(t.namespace)}</code>"
        if t.kind == "enum":
            rows = []
            for m in t.members:
                s, *_ = doc_parts(m.doc, t.name)
                if not s:
                    undocumented.append(f"{t.name}.{m.name}")
                rows.append(f'<tr id="cs-{esc(t.name)}.{esc(m.name)}"><td><code>{esc(m.name)}</code></td><td>{s}</td></tr>')
            card.extra = ('<div class="tablewrap"><table class="params"><thead><tr><th>Value</th><th>Meaning</th></tr>'
                          '</thead><tbody>' + "".join(rows) + "</tbody></table></div>")
            card.search_extra = " ".join(m.name for m in t.members)
        entries.append(card)
        if t.kind == "enum":
            continue
        seen = {}
        # record positional parameters are properties
        if t.kind == "record":
            for p in t.record_params:
                pid = f"{tid}.{p.name}"
                seen[p.name] = 1
                desc = pdocs.get(p.name, "")
                if not desc:
                    undocumented.append(f"{t.name}.{p.name}")
                    desc = CS_FALLBACK.get(f"{t.name}.{p.name}", "")
                entries.append(Entry("cs", pid, area, t.name, "property", f"{t.name}.{p.name}",
                                     f"{p.type} {p.name} {{ get; }}", desc, parent=tid))
        elif t.record_params:
            card.params = [Param(p.name, p.type, p.default, pdocs.get(p.name, "")) for p in t.record_params]
            card.param_head = "Constructor parameters"
        for m in t.members:
            if not m.is_public or m.kind in ("class", "record", "struct", "interface", "enum"):
                continue
            if m.name in SKIP_MEMBERS:
                continue
            if m.name == "ToString" and m.doc is None:
                continue
            if "override" in m.mods and m.doc is None:
                continue
            n = seen.get(m.name, 0) + 1
            seen[m.name] = n
            mid = f"{tid}.{m.name}" + (f"-{n}" if n > 1 else "")
            if m.kind == "ctor":
                mid = f"{tid}.ctor" + (f"-{n}" if n > 1 else "")
            summary, value, pdocs2, returns, _ = doc_parts(m.doc, t.name)
            if m.kind == "property" and value:
                summary = summary + (" " if summary else "") + value
            if not summary:
                key = f"{t.name}.ctor" if m.kind == "ctor" else f"{t.name}.{m.name}"
                undocumented.append(f"{t.name} (constructor)" if m.kind == "ctor" else key)
                summary = CS_FALLBACK.get(key, "")
            kind = {"ctor": "constructor", "const": "constant"}.get(m.kind, m.kind)
            if "static" in m.mods and m.kind in ("method", "property", "field"):
                kind = "static " + kind
            e = Entry("cs", mid, area, t.name, kind, f"{t.name}.{m.name}" if m.kind != "ctor" else f"new {t.name}",
                      m.signature, summary, parent=tid)
            if m.params:
                e.params = [Param(p.name, p.type, p.default, pdocs2.get(p.name, "")) for p in m.params]
            if returns:
                e.returns = returns
            if m.kind == "property" and m.value and len(m.value) <= 40:
                e.notes = f"Default: <code>{esc(m.value)}</code>"
            entries.append(e)
    return entries, undocumented, missing_area


# ======================================================================================================================
# C : filmsense.h
# ======================================================================================================================

@dataclass
class CFunc:
    name: str
    ret: str
    params: list
    doc: str
    section: str
    group: int
    decl: str


@dataclass
class CTypedef:
    name: str
    decl: str
    doc: str


def _clean_comment(lines):
    out = []
    for ln in lines:
        s = ln.rstrip()
        s = re.sub(r"^\s*/\*+", "", s)
        s = re.sub(r"\*+/\s*$", "", s)
        s = re.sub(r"^\s*\*(?!/)", "", s)
        out.append(s)
    while out and not out[0].strip():
        out.pop(0)
    while out and not out[-1].strip():
        out.pop()
    return "\n".join(out)


def parse_header():
    lines = HEADER.read_text(encoding="utf-8").split("\n")
    funcs, typedefs = [], []
    section, group, in_group, pending = "", 0, False, None
    i = 0
    while i < len(lines):
        s = lines[i].strip()
        sec = re.match(r"/\* ---- (.+?) -+ \*/", s)
        if sec:
            section, group, in_group, pending = sec.group(1).strip(), 0, False, None
            i += 1
            continue
        if s.startswith("/*"):
            buf = [lines[i]]
            while "*/" not in lines[i]:
                i += 1
                buf.append(lines[i])
            pending = _clean_comment(buf)
            i += 1
            continue
        if s.startswith("FS_API") or s.startswith("typedef"):
            decl = s
            while not decl.rstrip().endswith(";"):
                i += 1
                decl += " " + lines[i].strip()
            decl = _collapse(decl)
            if decl.startswith("typedef"):
                m = re.search(r"\(\s*FS_CALL\s*\*\s*(\w+)\s*\)", decl) or re.search(r"(\w+)\s*;$", decl)
                typedefs.append(CTypedef(m.group(1), decl, pending or ""))
            else:
                m = re.match(r"FS_API\s+(.+?)\s+FS_CALL\s+(fs_\w+)\s*\((.*)\)\s*;$", decl)
                ret, name, plist = m.group(1), m.group(2), m.group(3).strip()
                params = []
                if plist and plist != "void":
                    for p in plist.split(","):
                        p = p.strip()
                        pm = re.match(r"(.+?)\s*\b(\w+)$", p)
                        ptype = re.sub(r"\s*\*", "*", pm.group(1).strip())
                        params.append(Param(pm.group(2), ptype))
                funcs.append(CFunc(name, ret, params, pending or "", section, group, decl))
                in_group = True
            pending = None
            i += 1
            continue
        if not s:
            if in_group:
                group += 1
                in_group = False
            pending = None
        elif not s.startswith("#") and not s.startswith("extern") and s != "}":
            pending = None
        i += 1
    return funcs, typedefs


C_SECTION_AREA = {"library": "Licensing & library", "measurements": "Measurements", "models": "Models & layers",
                  "fitting": "Fitting & statistics", "the AI fit": "AI fit", "instruments": "Instruments"}
C_GROUP_TITLES = {"fs_version": "Library", "fs_measurement_open": "Measurements", "fs_model_create": "Create, open and save",
                  "fs_model_add_library_layer": "Layers", "fs_model_set": "Parameters", "fs_rmse": "Fitting",
                  "fs_ai_fit": "AI fit", "fs_instrument_connect": "Instruments"}


def c_doc_html(doc: str) -> str:
    """A header comment as HTML: prose joined into paragraphs, indented example lines kept as code."""
    out, prose, code = [], [], []

    def flush_prose():
        if prose:
            out.append("<p>" + _link_fs(esc(" ".join(x.strip() for x in prose))) + "</p>")
            prose.clear()

    def flush_code():
        if code:
            out.append("<pre><code>" + esc(_dedent("\n".join(code))) + "</code></pre>")
            code.clear()

    lines = doc.split("\n")
    base = min((len(l) - len(l.lstrip()) for l in lines if l.strip()), default=0)
    for ln in lines:
        ind = len(ln) - len(ln.lstrip()) - base
        if ln.strip() and ind >= 3 and re.search(r"[{}\[\]]", ln):
            flush_prose()
            code.append(ln)
        else:
            flush_code()
            if ln.strip():
                prose.append(ln)
    flush_prose()
    flush_code()
    return "".join(out)


FUNC_NAMES: set = set()


def _link_fs(h: str, lang: str = "c") -> str:
    """Links the C function names in an HTML fragment (outside tags and code) to their entries."""
    parts = re.split(r"(<code>.*?</code>|<a\b.*?</a>|<[^>]+>)", h, flags=re.S)
    for k, p in enumerate(parts):
        if p.startswith("<"):
            continue
        parts[k] = re.sub(r"\bfs_[a-z0-9_]+\b",
                          lambda m: f'<a href="#{lang}-{m.group(0)}"><code>{m.group(0)}</code></a>'
                          if m.group(0) in FUNC_NAMES else m.group(0), p)
    return "".join(parts)


CALLBACKS = {"fs_verbose_fn", "fs_alignment_fn", "fs_confirm_fn"}


def c_param_doc(f: CFunc, p: Param) -> str:
    names = [q.name for q in f.params]
    t, n = p.type, p.name
    if t == "fs_handle":
        what = {"model": "a model", "measurement": "a measurement", "fit": "a fit result (from fs_fit)",
                "ai_result": "an AI result (from fs_ai_fit)", "instrument": "an instrument",
                "sample_model": "the model the simulated instrument measures (0 = a built-in sample)",
                "handle": "any handle"}.get(n, n)
        return f"Handle: {what}."
    if t == "char*":
        size = names[names.index(n) + 1] if names.index(n) + 1 < len(names) else "len"
        return f"Receives the text (UTF-8, 0-terminated, cut to fit). NULL with <code>{esc(size)}</code> = 0 to ask the length."
    if t == "int" and (n == "len" or n.endswith("_len")):
        arrays = [q.name for q in f.params if q.type == "double*"]
        if any(q.type == "char*" and names.index(q.name) == names.index(n) - 1 for q in f.params):
            return "Size of the text buffer in bytes (0 to ask the length)."
        if arrays:
            return f"Length of each array ({', '.join(arrays)})."
        return "Size of the buffer."
    if t == "double*":
        if "len" in names:
            return "Array of <code>len</code> doubles to fill (NULL to skip it)."
        return "Receives one value (NULL to skip it)."
    if t == "const char*":
        hint = {"path": "File path (UTF-8).", "svg_path": "Path of the SVG file to write.", "host": "IP address or host name.",
                "substrate": "Substrate name (see the description); NULL for the default.",
                "instrument": '"FS-8" or "FS-4" (NULL = FS-8).', "key": 'Parameter key, e.g. "Thickness.Layer1".',
                "json": "FS Studio model JSON.", "material": "Library material name.",
                "material_json": "The film's material as JSON (see the description).", "name": "The model's name.",
                "path_or_text": "Path of a .fslic license file, or the license text."}.get(n, "Text (UTF-8).")
        return hint
    if t in CALLBACKS:
        return f"Callback (<a href=\"#c-{t}\"><code>{t}</code></a>) or NULL."
    if t == "int":
        if n.startswith("fit"):
            return "1 = fitted, 0 = fixed."
        return {"angle_index": "Angle of incidence index (0 = the first).", "index": "Index (0-based).",
                "max_iterations": "Iteration limit (0 = 100).", "layer_number": "Layer number (0 = substrate)."}.get(n, "")
    if t == "double":
        return {"thickness_nm": "Thickness in nm.", "angle_deg": "Angle of incidence in degrees (0 = 65).",
                "noise": "Random noise added to N, C, S (0 = none; 0.001 is typical).", "value": "The value.",
                "timeout_seconds": "Seconds before giving up (0 = 120).",
                "acquisition_seconds": "Acquisition time in seconds (0 = the instrument's setting).",
                "a": "Cauchy A.", "b": "Cauchy B (µm²)."}.get(n, "")
    return ""


def c_returns(f: CFunc) -> str:
    m = re.search(r"Returns ([^.]*)\.", f.doc)
    said = m.group(1).strip() if m else ""

    def cap(x):
        return x[:1].upper() + x[1:]
    if f.ret == "void":
        return ""
    if f.ret == "double":
        return "The value; NaN on failure."
    if f.ret == "fs_handle":
        return f"{esc(cap(said) if said else 'A handle')}; 0 on failure "                "(<a href=\"#c-fs_last_error\"><code>fs_last_error</code></a> says why)."
    if f.name == "fs_instrument_alignment":
        return "1 aligned, 0 not aligned, −1 no reading yet (or the call failed)."
    if f.name in ("fs_last_error", "fs_last_failure", "fs_last_message"):
        return "The full length of the text in bytes (0 when there is none)."
    if said.lower() == "the length" or (not said and any(p.type == "char*" for p in f.params)):
        return "The full length of the text in bytes (it can be more than the buffer holds); 0 on failure."
    if said:
        return f"{esc(cap(said))}; 0 on failure."
    return "1 on success, 0 on failure."


# ======================================================================================================================
# C++ : filmsense.hpp
# ======================================================================================================================

@dataclass
class CppItem:
    cls: str            # "" for free functions
    name: str
    signature: str
    doc: str
    calls: list
    kind: str           # method / static method / function / class / struct / alias / field


def parse_hpp():
    text = HPP.read_text(encoding="utf-8")
    text = re.sub(r"namespace detail \{.*?\}\s*// namespace detail", "", text, flags=re.S)
    lines = text.split("\n")
    items, classes = [], {}
    depth, cls, access, pending = 0, None, "private", None
    out_of_class = {}
    i = 0
    callpat = re.compile(r"\bfs_(?!handle\b|verbose_fn\b|alignment_fn\b|confirm_fn\b)[a-z_]+\b")

    def grab(start):
        """Declaration text up to the body (or ';'), and the body; returns (decl, body, next_line)."""
        buf, j, par = "", start, 0
        while j < len(lines):
            ln = lines[j]
            for k, ch in enumerate(ln):
                if ch == "(":
                    par += 1
                elif ch == ")":
                    par -= 1
                elif par == 0 and ch in "{;":
                    decl = buf + ln[:k]
                    if ch == ";":
                        return decl, "", j + 1
                    rest = ln[k:]
                    body, d = "", 0
                    while True:
                        for c in rest:
                            body += c
                            if c == "{":
                                d += 1
                            elif c == "}":
                                d -= 1
                        if d <= 0:
                            return decl, body, j + 1
                        j += 1
                        body += "\n"
                        rest = lines[j]
            buf += ln + "\n"
            j += 1
        return buf, "", j

    while i < len(lines):
        s = lines[i].strip()
        if s.startswith("/*"):
            buf = [lines[i]]
            while "*/" not in lines[i]:
                i += 1
                buf.append(lines[i])
            pending = _collapse(_clean_comment(buf))
            i += 1
            continue
        if depth == 0 and s.startswith("namespace fs"):
            depth = 1
            i += 1
            continue
        if depth == 1:
            cm = re.match(r"(class|struct)\s+(\w+)\s*(?::\s*([^{]+))?\{", s)
            if cm:
                cls, access = cm.group(2), ("public" if cm.group(1) == "struct" else "private")
                classes[cls] = CppItem("", cls, f"{cm.group(1)} {cls}" + (f" : {cm.group(3).strip()}" if cm.group(3) else ""),
                                       pending or "", [], cm.group(1))
                items.append(classes[cls])
                pending = None
                if s.endswith("};"):
                    cls = None
                else:
                    depth = 2
                i += 1
                continue
            if re.match(r"(class|struct)\s+\w+\s*;", s):
                i += 1
                continue
            um = re.match(r"using\s+(\w+)\s*=\s*(.+);", s)
            if um:
                items.append(CppItem("", um.group(1), f"using {um.group(1)} = {um.group(2)}", pending or "", [], "alias"))
                pending = None
                i += 1
                continue
            if s.startswith("inline"):
                decl, body, nxt = grab(i)
                decl = _collapse(decl)
                fm = re.search(r"(\w+(?:::\w+)?)\s*\(", decl)
                name = fm.group(1)
                calls = sorted(set(callpat.findall(body)))
                if "::" in name:
                    out_of_class[name] = calls
                else:
                    sig = re.sub(r"^inline\s+", "", decl)
                    items.append(CppItem("", name, sig, pending or "", calls, "function"))
                pending = None
                i = nxt
                continue
            if s.startswith("}"):
                depth = 0
            i += 1
            continue
        if depth == 2:
            if s.startswith("};"):
                depth, cls = 1, None
                i += 1
                continue
            am = re.match(r"(public|private|protected)\s*:", s)
            if am:
                access = am.group(1)
                i += 1
                continue
            if not s or s.startswith("//") or s.startswith("using "):
                if s.startswith("using "):
                    pending = None
                i += 1
                continue
            if access != "public":
                decl, body, nxt = grab(i) if "(" in s else (s, "", i + 1)
                i = nxt
                pending = None
                continue
            if "(" in s:
                decl, body, nxt = grab(i)
                d = _collapse(decl)
                d = re.sub(r"\s*:\s*h_\(.*$", "", d)
                nm = re.search(r"(~?\w+|operator=)\s*\(", d)
                name = nm.group(1) if nm else d
                if name in (cls, "~" + cls, "operator=") or "= delete" in d or "= default" in d or d.startswith("explicit"):
                    i = nxt
                    pending = None
                    continue
                calls = sorted(set(callpat.findall(body)))
                kind = "static method" if d.startswith("static ") else "method"
                items.append(CppItem(cls, name, d, pending or "", calls, kind))
                pending = None
                i = nxt
                continue
            fm = re.match(r"(.+?)\s+(\w+(?:\s*=\s*[^,;]+)?(?:\s*,\s*\w+(?:\s*=\s*[^,;]+)?)*)\s*;\s*(?://\s*(.*))?$", s)
            if fm and classes[cls].kind == "struct":
                typ, names, comment = fm.group(1), fm.group(2), fm.group(3) or ""
                for nm in [x.strip() for x in names.split(",")]:
                    base = nm.split("=")[0].strip()
                    items.append(CppItem(cls, base, f"{typ} {base}", pending or comment, [], "field"))
                pending = None
            i += 1
            continue
        i += 1
    for it in items:
        key = f"{it.cls}::{it.name}"
        if key in out_of_class:
            it.calls = out_of_class[key]
    return items


# ======================================================================================================================
# Python : filmsense.py
# ======================================================================================================================

@dataclass
class PyItem:
    cls: str
    name: str
    kind: str            # function / class / method / static method / property / attribute / field / indexer
    signature: str
    doc: str
    calls: list
    line: int = 0


def _ann(node) -> str:
    if node is None:
        return ""
    s = ast.unparse(node)
    return s.strip("'\"") if isinstance(node, ast.Constant) and isinstance(node.value, str) else s


def _pyargs(fn: ast.FunctionDef, drop_self: bool) -> str:
    a = fn.args
    pos = list(a.args)
    if drop_self and pos and pos[0].arg in ("self", "cls"):
        pos = pos[1:]
    defaults = [None] * (len(pos) - len(a.defaults)) + list(a.defaults) if len(a.defaults) <= len(pos) else list(a.defaults[-len(pos):])
    parts = []
    for p, d in zip(pos, defaults):
        t = f"{p.arg}: {_ann(p.annotation)}" if p.annotation is not None else p.arg
        if d is not None:
            t += f" = {ast.unparse(d)}" if p.annotation is not None else f"={ast.unparse(d)}"
        parts.append(t)
    if a.vararg:
        parts.append("*" + a.vararg.arg)
    return ", ".join(parts)


def parse_python():
    src = PYMOD.read_text(encoding="utf-8")
    lines = src.split("\n")
    tree = ast.parse(src)
    items = []
    callpat = re.compile(r"_lib\.(fs_\w+)")

    def calls(node):
        seg = ast.get_source_segment(src, node) or ""
        return sorted(set(callpat.findall(seg)))

    def trailing_comment(lineno):
        ln = lines[lineno - 1]
        m = re.search(r"#\s*(.+)$", ln)
        return m.group(1).strip() if m and "\"" not in ln[m.start():] else ""

    for n in tree.body:
        if isinstance(n, ast.FunctionDef) and not n.name.startswith("_"):
            ret = _ann(n.returns)
            items.append(PyItem("", n.name, "function", f"{n.name}({_pyargs(n, False)})" + (f" -> {ret}" if ret else ""),
                                ast.get_docstring(n) or "", calls(n), n.lineno))
        elif isinstance(n, ast.ClassDef):
            public = not n.name.startswith("_")
            deco = [ast.unparse(d) for d in n.decorator_list]
            bases = [ast.unparse(b) for b in n.bases]
            if public:
                kind = "dataclass" if "dataclass" in deco else ("exception" if "Exception" in bases else "class")
                items.append(PyItem("", n.name, kind, f"class {n.name}" + (f"({', '.join(b for b in bases if not b.startswith('_'))})"
                                                                         if [b for b in bases if not b.startswith('_')] else ""),
                                    ast.get_docstring(n) or "", [], n.lineno))
            cname = n.name if public else "Handle"
            for m in n.body:
                if isinstance(m, ast.AnnAssign) and isinstance(m.target, ast.Name):
                    items.append(PyItem(cname, m.target.id, "field", f"{m.target.id}: {_ann(m.annotation)}",
                                        trailing_comment(m.lineno), [], m.lineno))
                if not isinstance(m, ast.FunctionDef):
                    continue
                decos = [ast.unparse(d) for d in m.decorator_list]
                ret = _ann(m.returns)
                doc = ast.get_docstring(m) or ""
                if m.name == "__init__":
                    for st in ast.walk(m):
                        if isinstance(st, ast.AnnAssign) and isinstance(st.target, ast.Attribute) and \
                                isinstance(st.target.value, ast.Name) and st.target.value.id == "self":
                            items.append(PyItem(cname, st.target.attr, "attribute",
                                                f"{st.target.attr}: {_ann(st.annotation)}", trailing_comment(st.lineno), [],
                                                st.lineno))
                    continue
                if m.name in ("__del__",):
                    continue
                if not public and m.name not in ("release", "__enter__", "__exit__"):
                    continue
                lower = cname[0].lower() + cname[1:]
                if m.name == "__getitem__":
                    sig, kind = f"{lower}[{_pyargs(m, True)}] -> {ret}", "indexer"
                elif m.name == "__setitem__":
                    a = [x.strip() for x in _pyargs(m, True).split(",")]
                    sig, kind = f"{lower}[{a[0]}] = {a[1] if len(a) > 1 else 'value'}", "indexer"
                elif m.name == "__str__":
                    sig, kind = f"str({lower}) -> str", "method"
                elif m.name == "__enter__":
                    sig, kind = f"with {lower}: ...", "context manager"
                elif m.name == "__exit__":
                    continue
                elif m.name.startswith("_"):
                    continue
                elif "property" in decos:
                    sig, kind = f"{lower}.{m.name} -> {ret}", "property"
                elif "staticmethod" in decos:
                    sig, kind = f"{cname}.{m.name}({_pyargs(m, False)})" + (f" -> {ret}" if ret else ""), "static method"
                else:
                    sig, kind = f"{lower}.{m.name}({_pyargs(m, True)})" + (f" -> {ret}" if ret else ""), "method"
                items.append(PyItem(cname, m.name, kind, sig, doc, calls(m), m.lineno))
    return items


PY_ATTR_DOCS = {
    ("FitResult", "rmse"): "RMSE after the fit.",
    ("FitResult", "rmse_before"): "RMSE before the fit.",
    ("FitResult", "iterations"): "Levenberg-Marquardt iterations taken.",
    ("FitResult", "stop_reason"): '"converged", "no further improvement" (at a minimum), "iteration limit" (fit again or '
                                  'allow more iterations) or "no parameters to fit".',
    ("FitResult", "converged"): "True when the fit reached a minimum (it did not stop at the iteration limit).",
    ("FitResult", "points"): "Data points in the fit (N, C, S × wavelengths × angles).",
    ("FitResult", "degrees_of_freedom"): "Points − fitted parameters.",
    ("FitResult", "chi_square"): "χ²: the sum of squared N, C, S differences at the solution (unscaled).",
    ("FitResult", "reduced_chi_square"): "χ²/(N−m) for a noise of 0.001 per point: about 1 for a fit at the instrument noise.",
    ("FitResult", "seconds"): "How long the fit took, in seconds.",
    ("FitResult", "parameters"): "The fitted parameters (<code>FittedParameter</code>), in the order of the matrices' rows and columns.",
    ("FitResult", "covariance"): "Parameter covariance, m×m (a list of rows), rows and columns in <code>parameters</code> order; "
                                 "None when not available. A 90 % error bar is 1.65·√C<sub>ii</sub>.",
    ("FitResult", "correlation"): "Parameter correlation ρ, m×m, in <code>parameters</code> order. |ρ| near 1: the two "
                                  "parameters trade against each other.",
    ("AiResult", "substrate"): 'The substrate model used ("si", "glass", "sio2").',
    ("AiResult", "structure"): 'The layer structure of the fitted model, in words (e.g. "Metal on thermal SiO2").',
    ("AiResult", "thickness"): "Film thickness(es), in words.",
    ("AiResult", "rmse"): "The RMSE of the fitted model.",
    ("AiResult", "metal_substrate_suspected"): "A warning about this result: the data looks like a film on a metal (or other "
                                               "absorbing) substrate, which the AI's substrates can't represent: model the "
                                               "substrate yourself. Auto detection only.",
    ("AiResult", "other_possible_substrate"): "With automatic substrate detection: another substrate the data cannot rule out, "
                                              "or None. Ask the user; to fit on it, call ai_fit(data, that_substrate).",
    ("FittedParameter", "key"): 'The parameter key (e.g. "Thickness.Layer2").',
    ("FittedParameter", "value"): "The fitted value.",
    ("FittedParameter", "start"): "The value before the fit.",
    ("FittedParameter", "unit"): "The unit (\"nm\", \"eV\", or empty).",
    ("FittedParameter", "sensitivity"): "How much the data moves per unit change of the parameter (RMS over N, C, S); "
                                        "near zero: the data cannot see it.",
    ("FittedParameter", "error"): "The 90 % error bar (nan when not determined).",
    ("FittedParameter", "at_limit"): "True when the fit ended at the edge of the parameter's range.",
}


PY_FALLBACK = {
    "Handle.__enter__": "Use the object in a <code>with</code> block: it is released at the end of the block.",
    "Model.__setitem__": 'Sets a parameter\'s value: <code>model["Thickness.Layer1"] = 120</code>.',
    "Model.__str__": "The model in words, one line per layer (the same as <code>describe()</code>).",
    "FittedParameter": "A fitted parameter: its key, value and 90 % error bar, with what else the fit knows about it.",
    "FitResult.strongly_correlated": "Parameter pairs whose correlation is at least <code>threshold</code> in size, "
                                     "strongest first, as (key, key, ρ): the data hardly tells such a pair apart.",
}


def _python_text(doc: str) -> str:
    """A C function's description reworded for an object API (no handles, no lengths)."""
    s = re.sub(r"\s*Returns (a|an|its|the)[^.]*\.", "", doc)
    s = re.sub(r";\s*NULL = [^);]*", "", s)
    s = re.sub(r"\s*\(NULL = [^)]*\)", "", s)
    s = s.replace("NULL / ", "").replace(", or NULL", "").replace(" or NULL", "")
    s = re.sub(r"\s+", " ", s).strip()
    return s


# ======================================================================================================================
# LabVIEW : Call Library Function Node settings from the C declarations
# ======================================================================================================================

def lv_return(t: str):
    return {"fs_handle": ("Numeric", "Signed 64-bit Integer"), "int": ("Numeric", "Signed 32-bit Integer"),
            "double": ("Numeric", "8-byte Double"), "void": ("Void", "")}.get(t, ("?", t))


def lv_param(f: CFunc, p: Param):
    names = [q.name for q in f.params]
    t, n = p.type, p.name
    if t == "fs_handle":
        return "Numeric", "Signed 64-bit Integer", "Value", "", "Handle from an earlier call."
    if t == "int":
        if n == "len" or n.endswith("_len"):
            return "Numeric", "Signed 32-bit Integer", "Value", "", "Buffer or array size: the same number as the minimum size."
        return "Numeric", "Signed 32-bit Integer", "Value", "", ""
    if t == "double":
        return "Numeric", "8-byte Double", "Value", "", ""
    if t == "const char*":
        return "String", "C String Pointer", "", "", "Input text."
    if t == "char*":
        size = names[names.index(n) + 1]
        return "String", "C String Pointer", "", size, "Output text: set Minimum size to the size parameter."
    if t == "double*":
        if "len" in names:
            return "Array", "8-byte Double, 1 dimension", "Array Data Pointer", "len", "Output array."
        return "Numeric", "8-byte Double", "Pointer to Value", "", "Output value."
    if t in CALLBACKS:
        return "Numeric", "Unsigned Pointer-sized Integer", "Value", "", "Wire 0: LabVIEW can't supply a C callback."
    return "?", t, "", "", ""


def lv_table(f: CFunc) -> str:
    rt, rf = lv_return(f.ret)
    rows = [f"<tr><td><i>return type</i></td><td>{esc(rt)}</td><td>{esc(rf)}</td><td></td><td></td><td>{esc(c_returns(f) and plain(c_returns(f)))}</td></tr>"]
    for p in f.params:
        typ, fmt, pas, mins, note = lv_param(f, p)
        rows.append(f"<tr><td><code>{esc(p.name)}</code></td><td>{esc(typ)}</td><td>{esc(fmt)}</td><td>{esc(pas)}</td>"
                    f"<td>{('<code>' + esc(mins) + '</code>') if mins else ''}</td><td>{esc(note)}</td></tr>")
    return ('<div class="lvsetup"><div class="lvfn"><span>Function name</span><code>' + esc(f.name) + '</code>'
            '<span>Calling convention</span><code>C</code><span>Thread</span><code>Run in any thread</code></div>'
            '<div class="tablewrap"><table class="params lv"><thead><tr><th>Parameter</th><th>Type</th><th>Data type / format</th>'
            '<th>Pass</th><th>Minimum size</th><th>Notes</th></tr></thead><tbody>' + "".join(rows) + "</tbody></table></div></div>")


def lv_notes(f: CFunc) -> str:
    notes = []
    if any(p.type in CALLBACKS for p in f.params):
        if "verbose" in [p.name for p in f.params]:
            notes.append("For progress, poll <a href=\"#lv-fs_last_message\"><code>fs_last_message</code></a> from a parallel "
                         "loop while this call runs.")
        if any(p.type == "fs_alignment_fn" for p in f.params):
            notes.append("For the live readings, poll <a href=\"#lv-fs_instrument_alignment\"><code>fs_instrument_alignment"
                         "</code></a> from a parallel loop.")
        if any(p.type == "fs_confirm_fn" for p in f.params):
            notes.append("With confirm = 0 the calibration goes straight on: show your own \"Load the calibration wafer\" "
                         "dialog before calling it.")
    if f.name == "fs_instrument_calibrate":
        # it returns 1 or 0, not the length: calling again would calibrate again
        notes.append("Wire 65536 as len (and as the minimum size): a smaller buffer cuts the result JSON.")
    elif any(p.type == "char*" for p in f.params):
        notes.append("The return value is the full text length: if it is not less than the size you passed, call again "
                     "with a larger size.")
    if f.ret == "fs_handle":
        notes.append("Free the handle with <a href=\"#lv-fs_release\"><code>fs_release</code></a> when you are done.")
    if f.name in ("fs_ai_fit", "fs_instrument_align", "fs_instrument_calibrate", "fs_instrument_measure"):
        notes.append("Takes time: keep \"Run in any thread\" so the front panel stays responsive; "
                     "<a href=\"#lv-fs_cancel\"><code>fs_cancel</code></a> stops it"
                     + ("" if f.name == "fs_ai_fit" else ", and this call returns once the instrument has stopped")
                     + (" (firmware before 9.x finishes a measurement first)" if f.name == "fs_instrument_measure" else "") + ".")
    elif f.name in ("fs_fit", "fs_instrument_connect"):
        notes.append("Takes time: keep \"Run in any thread\" so the front panel stays responsive.")
    return " ".join(notes)


# ======================================================================================================================
# Hand-written content: getting started, conventions, examples
# ======================================================================================================================

RMSE_NOTE = ("<b>RMSE</b> is Film Sense's goodness-of-fit number: the root-mean-square difference between measured and "
             "modelled N, C and S, <b>scaled ×1000</b> (an RMSE of 0.222 is an RMS difference of 0.000222). Lower is better.")

PLATFORMS = """<div class="tablewrap"><table class="params"><thead><tr><th>Folder</th><th>For</th></tr></thead><tbody>
<tr><td><code>bin/win-x64</code></td><td>64-bit Windows (and 64-bit LabVIEW)</td></tr>
<tr><td><code>bin/win-x86</code></td><td>32-bit Windows programs (32-bit LabVIEW). Everything except the AI fit: the network runtime has no 32-bit build.</td></tr>
<tr><td><code>bin/win-arm64</code></td><td>Windows on ARM</td></tr>
<tr><td><code>bin/osx-arm64</code></td><td>Mac with Apple silicon</td></tr>
<tr><td><code>bin/osx-x64</code></td><td>Mac with an Intel processor</td></tr>
</tbody></table></div>
<p>Each folder holds the library (<code>filmsense.dll</code> / <code>libfilmsense.dylib</code>), the AI fit's network runtime
(<code>onnxruntime</code>), the material library (<code>layers/</code>) and the AI models (<code>Assets/</code>). Ship the whole
folder next to your program: the library finds its material library and AI models in its own folder. No .NET is needed.</p>"""

C_CONVENTIONS = """<ul class="conv">
<li><b>Handles.</b> Objects are <code>fs_handle</code> values (64-bit integers). <code>0</code> means the call failed:
<a href="#{L}-fs_last_error"><code>fs_last_error</code></a> says why (LabVIEW: <a href="#{L}-fs_last_failure"><code>fs_last_failure</code></a>,
because LabVIEW may run consecutive calls on different threads). Free every handle with <a href="#{L}-fs_release"><code>fs_release</code></a>.</li>
<li><b>Return values.</b> Functions returning <code>int</code> return 1 on success and 0 on failure, unless they return a count,
a length or a layer number. Functions returning <code>double</code> return NaN on failure.</li>
<li><b>Text out.</b> Text is UTF-8. Pass a buffer and its size: the function writes what fits (always 0-terminated) and
returns the <i>full</i> length in bytes, so call once with <code>(NULL, 0)</code> to learn the size.</li>
<li><b>Arrays out.</b> Pass arrays of length <code>len</code> (NULL to skip one): the function fills up to <code>len</code>
values and returns the full count.</li>
<li><b>Progress.</b> Functions that take time accept a verbose callback receiving one line at a time (NULL for none). The
latest line is also kept for <a href="#{L}-fs_last_message"><code>fs_last_message</code></a>, to poll from another thread.</li>
<li><b>Cancel.</b> <a href="#{L}-fs_cancel"><code>fs_cancel</code></a> stops whatever is running (AI fit, measurement, alignment,
calibration); that call fails with "Cancelled." (a calibration: "cancelled" in its result), an instrument call once the
instrument has stopped. Firmware before 9.x can't stop a measurement: it finishes first, and its data is discarded.</li>
<li><b>Layers.</b> Layer numbers: 0 the substrate, 1, 2, … the films upward (the roughness layer last), −1, −2, … the
backside films.</li>
<li><b>Parameter keys.</b> <code>{name}.Layer{n}</code>: <code>Thickness.Layer1</code>, <code>A.Layer1</code>,
<code>Amp.Osc0.Layer2</code> (oscillators by index), and model-wide keys such as <code>NonUniformityPct</code> and
<code>AngleOffset</code>. <a href="#{L}-fs_model_parameters_json"><code>fs_model_parameters_json</code></a> lists every key of a model.</li>
<li><b>Declarations.</b> Every function is declared <code>FS_API … FS_CALL</code>: exported, C calling convention
(<code>__cdecl</code> on Windows).</li>
</ul>"""

EX = {}
EX["cs-start"] = """using FilmSense.Sdk;

var data = Measurement.Open("SiNx on Si.fs");

// The AI fit finds the layer structure and fits it (a few seconds).
var ai = AiFitting.Run(data);
Console.WriteLine($"{ai.Structure}, {ai.Thickness} on {ai.Substrate}: RMSE {ai.Rmse:0.000}");

// Fit again for the statistics: values, 90 % error bars, covariance and correlation.
var model = ai.Model;
var fit = Fitting.Fit(model, data, verbose: Console.WriteLine);
foreach (var p in fit.Parameters)
    Console.WriteLine($"{p.Key} = {p.Value:G6} ± {p.Error:G3} {p.Unit}");
model.Save("model.mod");"""
EX["c-start"] = """#include <stdio.h>
#include "filmsense.h"

static void FS_CALL show(const char* line) { printf("  %s\\n", line); }

int main(void) {
    char text[4096];
    fs_handle data = fs_measurement_open("SiNx on Si.fs");
    if (!data) { fs_last_error(text, sizeof text); printf("Error: %s\\n", text); return 1; }

    fs_handle ai = fs_ai_fit(data, "auto", NULL);      /* the AI finds the model (fitted) */
    fs_handle model = fs_ai_model(ai);
    fs_handle fit = fs_fit(model, data, 0, show);      /* values, error bars, statistics */
    printf("RMSE %.3f\\n", fs_fit_rmse(fit));
    for (int i = 0; i < fs_fit_parameter_count(fit); i++) {
        double value, error;
        fs_fit_parameter(fit, i, text, sizeof text, &value, &error);
        printf("%s = %g +/- %g\\n", text, value, error);
    }
    fs_model_save(model, "model.mod");
    fs_release(fit); fs_release(model); fs_release(ai); fs_release(data);
    return 0;
}"""
EX["cpp-start"] = """#include "filmsense.hpp"
#include <iostream>

int main() {
    try {
        auto data  = fs::Measurement::open("SiNx on Si.fs");
        auto ai    = fs::aiFit(data);
        auto model = ai.model();
        auto fit   = model.fit(data);
        for (auto& p : fit.parameters())
            std::cout << p.key << " = " << p.value << " +/- " << p.error << "\\n";
        model.save("model.mod");
    } catch (const fs::Error& e) {
        std::cerr << "FilmSense: " << e.what() << "\\n";
        return 1;
    }
}"""
EX["py-start"] = """import filmsense as fs

data = fs.Measurement.open("SiNx on Si.fs")
ai = fs.ai_fit(data)                         # the AI finds the model (fitted)
print(ai.structure, ai.thickness, ai.rmse)

model = ai.model
fit = model.fit(data, verbose=print)          # values, error bars, statistics
for p in fit.parameters:
    print(p.key, p.value, "+/-", p.error)
model.save("model.mod")"""

EX["cs-AiFitting.Run"] = """var ai = AiFitting.Run(data);                       // substrate detected
if (ai.MetalSubstrateSuspected)
    Console.WriteLine("Model the substrate yourself (FilmModel.SetSubstrate) and fit.");
if (ai.OtherPossibleSubstrate is { } other)         // e.g. a thin absorbing film fits on Si and on glass
    Console.WriteLine($"The substrate could also be {other}: ask the user; AiFitting.Run(data, \"{other}\") fits it there.");"""
EX["cs-Fitting.Fit"] = """var fit = Fitting.Fit(model, data);
Console.WriteLine($"RMSE {fit.RmseBefore:0.000} -> {fit.Rmse:0.000} ({fit.Iterations} iterations, {fit.StopReason})");
// Covariance and Correlation are m x m; rows and columns follow fit.Parameters
for (int i = 0; i < fit.Parameters.Count; i++)
    Console.WriteLine($"{fit.Parameters[i].Key}: sigma = {Math.Sqrt(fit.Covariance![i, i]):G3}");
foreach (var (a, b, rho) in fit.StronglyCorrelated(0.9))
    Console.WriteLine($"{a} and {b} are strongly correlated (rho = {rho:0.00})");"""
EX["cs-FilmModel"] = """var model = FilmModel.Create("Si");
model.AddLayer(Material.Library("SiO2 (Native - Herzinger)"), 1.5, fitThickness: false);
model.AddLayer(Material.Cauchy(a: 1.9, b: 0.01), thicknessNm: 100).Name = "SiNx";
model.AddRoughness(2.0);
Console.WriteLine(model.Describe());
model.SaveDiagram("model.svg");                     // FS Studio's layer stack picture"""
EX["cs-Measurement.Simulate"] = """var model = FilmModel.Prebuilt("Cauchy on Si");
var data = Measurement.Simulate(model, "FS-8", 65).WithNoise(0.001, seed: 1);
data.Save("simulated.fs");"""
EX["cs-Instrument.CalibrateAsync"] = """sealed class ConsoleGuide : ICalibrationGuide
{
    public Task<bool> ConfirmAsync(string title, string message, CancellationToken ct)
    {
        Console.WriteLine($"{title}\\n{message}\\nPress Enter to go on.");
        Console.ReadLine();
        return Task.FromResult(true);
    }
    public void ShowAlignment(AlignmentReading r) => Console.WriteLine(r.Advice);
    public void ShowProgress(CalibrationProgress p) => Console.WriteLine($"{p.Fraction:P0} {p.Text}");
}

await using var instrument = await Instrument.ConnectAsync("169.254.1.1");
var result = await instrument.CalibrateAsync(new ConsoleGuide());
Console.WriteLine(result.Message);"""
EX["cs-Instrument.AlignAsync"] = """await instrument.AlignAsync(r => Console.WriteLine($"X {r.X:+0.000;-0.000}  Y {r.Y:+0.000;-0.000}  {r.Advice}"));
var data = await instrument.MeasureAsync();"""
EX["cs-ModelBuilder"] = """var builder = new ModelBuilder { Model = FilmModel.Create("Si"), Measurement = data };
var plot = new SpectrumPlot();
builder.Edited += (_, _) => plot.Show(data, builder.Model);
builder.AiFitCompleted += (_, ai) => plot.Show(data, ai.Model);
PoweredByFilmSense.PinTo(window);                  // the badge, bottom-right of the window"""
EX["cs-FilmProject"] = """var project = FilmProject.Create(data, model);
project.LastFit = fit;
project.Save("analysis.proj");                     // FS Studio opens it"""

EX["c-fs_fit"] = """static void FS_CALL show(const char* line) { printf("  %s\\n", line); }

fs_handle fit = fs_fit(model, data, 0, show);       /* 0 = up to 100 iterations */
if (!fit) { char e[512]; fs_last_error(e, sizeof e); printf("%s\\n", e); }
printf("RMSE %.3f\\n", fs_fit_rmse(fit));"""
EX["c-fs_ai_fit"] = """fs_handle ai = fs_ai_fit(data, NULL, NULL);        /* NULL = detect the substrate */
fs_handle model = fs_ai_model(ai);
char json[8192];
fs_ai_json(ai, json, sizeof json);                  /* substrate, structure, thickness, rmse */"""
EX["c-fs_model_parameters_json"] = """int n = fs_model_parameters_json(model, NULL, 0);   /* the length */
char* json = malloc(n + 1);
fs_model_parameters_json(model, json, n + 1);
/* [{"key":"Thickness.Layer1","name":"Thickness","value":100,"fit":true,...}, ...] */
free(json);"""
EX["c-fs_measurement_data"] = """int n = fs_measurement_data(data, 0, NULL, NULL, NULL, NULL, 0);   /* how many wavelengths */
double *wl = malloc(n * sizeof(double)), *N = malloc(n * sizeof(double)),
       *C = malloc(n * sizeof(double)), *S = malloc(n * sizeof(double));
fs_measurement_data(data, 0, wl, N, C, S, n);"""
EX["c-fs_fit_covariance"] = """int m = fs_fit_covariance(fit, NULL, 0);           /* m fitted parameters */
double* cov = malloc(m * m * sizeof(double));
fs_fit_covariance(fit, cov, m * m);
/* cov[i * m + j]: row i, column j, in fs_fit_parameter order; error bar = 1.65 * sqrt(cov[i * m + i]) */"""
EX["c-fs_model_add_layer_json"] = """int film = fs_model_add_layer_json(model,
    "{\\"kind\\":\\"tauclorentz\\",\\"einf\\":1.5,\\"amp\\":60,\\"en\\":4.5,\\"br\\":1.8,\\"eg\\":2.2,\\"name\\":\\"a-SiC\\"}",
    50, 1);
/* film is the new layer's number: its thickness is "Thickness.Layer<film>" */"""
EX["c-fs_instrument_align"] = """static void FS_CALL reading(double x, double y, double signal, int aligned) {
    printf("\\rX %+.3f  Y %+.3f  signal %5.1f  %s   ", x, y, signal, aligned ? "aligned" : "adjust the stage");
}

if (!fs_instrument_align(instrument, 120, reading)) { /* timed out or cancelled: fs_last_error */ }"""
EX["c-fs_instrument_calibrate"] = """static int FS_CALL ask(const char* title, const char* message) {
    printf("%s\\n%s\\nPress Enter to go on, c to cancel: ", title, message);
    return getchar() != 'c';
}

char result[65536];
int ok = fs_instrument_calibrate(instrument, ask, show, result, sizeof result);   /* result: JSON */"""

EX["py-ai_fit"] = """ai = fs.ai_fit(data)                       # substrate detected
print(ai.structure, ai.thickness, ai.substrate, ai.rmse)
if ai.other_possible_substrate:            # e.g. a thin absorbing film fits on Si and on glass
    print("the substrate could also be", ai.other_possible_substrate)   # ask the user; ai_fit(data, it) fits it there
model = ai.model"""
EX["py-Model.add_layer"] = """model = (fs.Model.create("Si")
         .add_library_layer("SiO2 (Native - Herzinger)", 1.5, fit_thickness=False)
         .add_layer({"kind": "tauclorentz", "einf": 1.5, "amp": 60, "en": 4.5, "br": 1.8, "eg": 2.2,
                     "name": "a-SiC"}, 50))
print(model)"""
EX["py-FitResult"] = """fit = model.fit(data)
for name, row in zip(fit.names, fit.correlation):
    print(f"{name:<18}", " ".join(f"{r:7.3f}" for r in row))
for a, b, rho in fit.strongly_correlated(0.9):
    print(f"{a} and {b} trade against each other (rho = {rho:.2f})")"""
EX["py-Measurement.simulate"] = """model = fs.Model.prebuilt("Cauchy on Si")
data = fs.Measurement.simulate(model, "FS-8", 65, noise=0.001)
data.save("simulated.fs")"""
EX["py-Instrument.calibrate"] = """with fs.Instrument.connect("169.254.1.1") as instrument:
    result = instrument.calibrate(
        confirm=lambda title, message: input(f"{title}\\n{message}\\nEnter to go on, c to cancel: ") != "c",
        verbose=print)
    print(result["message"])"""
EX["py-Model.__getitem__"] = """t = model["Thickness.Layer2"]
model["Thickness.Layer2"] = t + 1
model.set_fit("Thickness.Layer2", True)"""


def rules_html(lang: str) -> str:
    use = {"cs": '<a href="#cs-FilmSenseSdk.UseLicense"><code>FilmSenseSdk.UseLicense</code></a>',
           "c": '<a href="#c-fs_use_license"><code>fs_use_license</code></a>',
           "py": '<a href="#py-use_license"><code>fs.use_license</code></a>',
           "lv": '<a href="#lv-fs_use_license"><code>fs_use_license</code></a>'}[lang]
    activate = {"cs": '<a href="#cs-License.ActivateAsync"><code>License.ActivateAsync</code></a>',
                "c": '<a href="#c-fs_license_activate"><code>fs_license_activate</code></a>',
                "py": '<a href="#py-license_activate"><code>fs.license_activate</code></a>',
                "lv": '<a href="#lv-fs_license_activate"><code>fs_license_activate</code></a>'}[lang]
    notice = {"cs": '<a href="#cs-License.Notice"><code>License.Notice</code></a>',
              "c": '<a href="#c-fs_license_status_json"><code>fs_license_status_json</code></a> (its <code>notice</code>)',
              "py": '<a href="#py-license_status"><code>fs.license_status()</code></a> (its <code>notice</code>)',
              "lv": '<a href="#lv-fs_license_status_json"><code>fs_license_status_json</code></a> (its <code>notice</code>)'}[lang]
    badge = ('<a href="#cs-PoweredByFilmSense.PinTo"><code>PoweredByFilmSense.PinTo(window)</code></a> places it (a '
             '<a href="#cs-ModelBuilder"><code>ModelBuilder</code></a> pins one itself); the SDK checks that it is showing '
             'and otherwise throws <a href="#cs-AttributionException"><code>AttributionException</code></a>'
             if lang == "cs" else "draw it in your program's toolkit, fixed to that corner")
    stamp = (' and add <a href="#cs-Attribution.FileStamp"><code>Attribution.FileStamp</code></a> to result files your program '
             'writes (CSV, reports)' if lang == "cs" else " and credit Film Sense in result files your program writes")
    return f"""<h4>License terms the code must follow</h4>
<ul class="conv">
<li><b>License.</b> The SDK needs a license on the computer: run <code>filmsense license activate</code> once (or {activate})
with the license key from the Film Sense customer portal, or, on a computer without internet, use a request file
(<code>filmsense license offline-request</code>, upload it in the customer portal, then <code>filmsense license import</code>
with the license file you get back). After activation, the SDK never needs the internet; a host that blocks Film Sense keeps
working. Without a license every call except the license functions fails with "FS SDK is not activated on this computer;
run filmsense license activate." A computer removed in the customer portal, or whose license is turned off, gets a 3-day
notice at its next check-in and stops at a check-in after that; {notice} reports it so programs can warn.
<code>FILMSENSE_LICENSE_OFFLINE=1</code> turns off all network calls; services and scheduled tasks use a machine-wide license
file or <code>FILMSENSE_HOME</code>, and hosts whose processes are short-lived schedule <code>filmsense license checkin</code>.
{use} uses a license file for one run without installing it.</li>
<li><b>"Powered by Film Sense" badge.</b> A program with a user interface shows the badge in the bottom-right corner of its
main window, always visible: {badge}. Only a white-label license removes this requirement.</li>
<li><b>File stamp.</b> Files the SDK saves carry "Powered by Film Sense (FilmSense SDK x.y.z)": keep it{stamp}.</li>
</ul>"""


def guide_cs() -> str:
    return f"""<p>The FilmSense SDK for .NET 10: plain C# types in the <code>FilmSense.Sdk</code> namespace. Open a measurement, build
or load a model, fit it, run the AI fit, save files FS Studio opens, control an instrument.</p>
<ul class="conv">
<li><b>Packages</b> (NuGet), in the SDK's <code>bin/dotnet</code> folder: <code>FilmSense.Sdk</code> (the engine, any .NET 10
program on Windows or macOS) and <code>FilmSense.Sdk.Ui</code> (FS Studio's model builder and spectrum graph for Uno Platform
desktop programs). The examples' <code>nuget.config</code> points .NET at that folder.</li>
<li><b>Examples</b> in <code>src/c_sharp</code>: <code>01-Analysis</code> (desktop: the model builder with its AI button, the
smooth plot, fit statistics, files), <code>02-Measurement</code> (desktop: connect, align, calibrate, measure, AI fit),
<code>03-QuickFit</code>, <code>04-AiBatchToCsv</code>, <code>05-Simulation</code> (console) and <code>06-Playground</code>
(local web page). Run one with <code>dotnet run</code> in its folder.</li>
</ul>
<pre><code>{esc(EX['cs-start'])}</code></pre>
{rules_html('cs')}"""


def guide_c() -> str:
    return f"""<p>The SDK as one native library with a C interface (<code>include/filmsense.h</code>) and header-only C++17
classes over it (<code>include/filmsense.hpp</code>). Machine code: no .NET on the user's computer.</p>
<ul class="conv">
<li><b>Build.</b> Add <code>sdk/include</code> to the include path and link <code>bin/&lt;platform&gt;/filmsense.lib</code>
(Windows) or <code>libfilmsense.dylib</code> (macOS). The examples build with <code>src/cpp/build.cmd</code>
(<code>build.cmd</code>, <code>build.cmd x86</code>, <code>build.cmd arm64</code>; Visual Studio's compiler) or with CMake
(<code>src/cpp/CMakeLists.txt</code>, any platform).</li>
<li><b>Examples</b> in <code>src/cpp</code>: <code>analysis</code>, <code>measurement</code>, <code>quickfit</code>,
<code>aibatch</code>, <code>simulation</code>.</li>
<li><b>C++.</b> <code>filmsense.hpp</code> wraps every handle in a move-only class that frees itself and turns failures into
<code>fs::Error</code> exceptions; each C function below names its C++ counterpart.</li>
</ul>
{PLATFORMS}
<h4>C</h4><pre><code>{esc(EX['c-start'])}</code></pre>
<h4>C++</h4><pre><code>{esc(EX['cpp-start'])}</code></pre>
{rules_html('c')}
<h4>Conventions</h4>{C_CONVENTIONS.replace('{L}', 'c')}"""


def guide_py() -> str:
    return f"""<p>The SDK for Python 3.9+: <code>filmsense.py</code>, one file using only the standard library (ctypes), over the
native library.</p>
<ul class="conv">
<li><b>Setup.</b> Copy <code>src/python/filmsense.py</code> next to your script and <code>import filmsense as fs</code>. The
library is found through the <code>FILMSENSE_LIB</code> environment variable (the library file or its folder), then the
module's own folder, then the SDK's <code>bin/&lt;platform&gt;</code> folder.</li>
<li><b>Errors</b> raise <a href="#py-FilmSenseError"><code>FilmSenseError</code></a> with the reason. Objects free themselves
(or call <code>release()</code>, or use <code>with</code>).</li>
<li><b>Examples</b> in <code>src/python</code>: <code>01_analysis.py</code> (AI fit, fit, the smooth plot with matplotlib when
installed), <code>02_measurement.py</code>, <code>03_quickfit.py</code>, <code>04_ai_batch_to_csv.py</code>,
<code>05_simulation.py</code>.</li>
</ul>
{PLATFORMS}
<pre><code>{esc(EX['py-start'])}</code></pre>
<p>Parameter keys: <code>model["Thickness.Layer1"]</code>, <code>"A.Layer1"</code>, <code>"Amp.Osc0.Layer2"</code>; layer
numbers: 0 the substrate, 1, 2, … the films upward. <a href="#py-Model.parameters"><code>model.parameters</code></a> lists every key.</p>
{rules_html('py')}"""


def guide_lv() -> str:
    return f"""<p>LabVIEW calls the SDK's native library through <b>Call Library Function Nodes</b> (Connectivity ▸ Libraries &amp;
Executables). Every function of the C interface is listed below with the node's settings.</p>
<ul class="conv">
<li><b>Which library.</b> 64-bit LabVIEW: <code>bin\\win-x64\\filmsense.dll</code>. 32-bit LabVIEW:
<code>bin\\win-x86\\filmsense.dll</code> (everything except the AI fit). Keep the folder intact: the library finds its
material library and AI models next to itself. To move a project, use a path relative to your VI ("Specify path on diagram").</li>
<li><b>Every node.</b> Calling convention <b>C</b>; <b>Run in any thread</b> (long calls then don't freeze the front panel).
Handles are <b>Signed 64-bit Integers</b>.</li>
<li><b>Errors.</b> A returned handle of 0, an int of 0 (where 1 means success) or NaN means the call failed: call
<a href="#lv-fs_last_failure"><code>fs_last_failure</code></a> for the reason (not <code>fs_last_error</code>: LabVIEW may run
the next node on another thread).</li>
<li><b>Text out.</b> String parameter, <b>C String Pointer</b>, Minimum size = the size parameter; wire a size such as 4096.
The function returns the full length: if it is not less than the size, call again larger (a fit's JSON with its covariance
can be long).</li>
<li><b>Arrays out.</b> Array of 8-byte Doubles, <b>Array Data Pointer</b>, Minimum size = <code>len</code>. Ask the count first
by wiring empty arrays and <code>len</code> = 0.</li>
<li><b>Progress and live readings.</b> LabVIEW can't supply C callbacks: wire 0 to every callback parameter. Run the long call
in one loop and, in a parallel loop, poll <a href="#lv-fs_last_message"><code>fs_last_message</code></a> (and during alignment
<a href="#lv-fs_instrument_alignment"><code>fs_instrument_alignment</code></a>) every 100–250 ms. A Stop button calls
<a href="#lv-fs_cancel"><code>fs_cancel</code></a>.</li>
<li><b>JSON.</b> Results such as <a href="#lv-fs_fit_json"><code>fs_fit_json</code></a> and
<a href="#lv-fs_ai_json"><code>fs_ai_json</code></a> are JSON: Unflatten From JSON into a matching cluster.</li>
<li><b>Clean up.</b> <a href="#lv-fs_release"><code>fs_release</code></a> every handle when you are done (an instrument handle
also disconnects).</li>
</ul>
{rules_html('lv')}
<h4>Building the examples</h4>
<p>The SDK has no ready-made VIs yet; each example is a few nodes in a row:</p>
<ol>
<li><b>Analysis:</b> <code>fs_measurement_open</code> → <code>fs_ai_fit</code> (substrate "auto", verbose 0) →
<code>fs_ai_model</code> → <code>fs_fit</code> → <code>fs_fit_json</code> → Unflatten From JSON; <code>fs_smooth_curve</code>
for an XY graph of the model.</li>
<li><b>Measurement:</b> <code>fs_instrument_connect</code> → <code>fs_instrument_align</code> (with a parallel loop polling
<code>fs_instrument_alignment</code>) → <code>fs_instrument_measure</code> → <code>fs_ai_fit</code>.</li>
<li><b>Quick fit:</b> <code>fs_model_create</code> → <code>fs_model_add_library_layer</code> /
<code>fs_model_add_cauchy_layer</code> → <code>fs_fit</code> → <code>fs_fit_parameter</code> in a loop to
<code>fs_fit_parameter_count</code>.</li>
<li><b>Simulation:</b> <code>fs_model_prebuilt</code> → <code>fs_measurement_simulate</code> → <code>fs_measurement_save</code>.</li>
</ol>
<h4>Conventions</h4>{C_CONVENTIONS.replace('{L}', 'lv')}"""


# ======================================================================================================================
# Build the entries
# ======================================================================================================================

def build():
    entries: list[Entry] = []
    report = {"undocumented_cs": [], "undocumented_py": [], "undocumented_cpp": [], "warnings": []}

    # ---- C# ----
    files, types = collect_cs()
    entries.append(Entry("cs", "cs-start", "Getting started", "start", "guide", "The C# SDK", "", guide_cs(),
                         is_card=True))
    cs, undoc, missing_area = cs_entries(types)
    report["undocumented_cs"] = undoc
    if missing_area:
        report["warnings"].append("C# types with no area (put in Licensing & library): " + ", ".join(missing_area))
    for e in cs:
        if e.id in EX or (e.id.rsplit("-", 1)[0] in EX and e.id.endswith("-1")):
            e.example = EX.get(e.id, "")
    entries += cs

    # ---- C / C++ ----
    funcs, typedefs = parse_header()
    FUNC_NAMES.update(f.name for f in funcs)
    cpp = parse_hpp()
    cdoc = {f.name: f.doc for f in funcs}
    entries.append(Entry("c", "c-start", "Getting started", "start", "guide", "The C and C++ library", "", guide_c(),
                         is_card=True))
    for t in typedefs:
        entries.append(Entry("c", f"c-{t.name}", "Getting started", "types", "type", t.name, t.decl.replace("FS_CALL ", "FS_CALL "),
                             c_doc_html(t.doc) if t.doc else ("<p>A handle to an SDK object (a 64-bit integer); 0 = none.</p>"
                                                              if t.name == "fs_handle" else "")))
    cpp_by_call = {}
    for it in cpp:
        for fn in it.calls:
            cpp_by_call.setdefault(fn, []).append(it)
    for f in funcs:
        area = C_SECTION_AREA.get(f.section, "Licensing & library")
        e = Entry("c", f"c-{f.name}", area, f"{f.section}-{f.group}", "function", f.name,
                  f"{f.ret} {f.name}(" + (", ".join(f"{p.type} {p.name}" for p in f.params) or "void") + ")",
                  c_doc_html(f.doc))
        e.params = [Param(p.name, p.type, None, c_param_doc(f, p)) for p in f.params]
        e.returns = c_returns(f)
        uses = cpp_by_call.get(f.name, [])
        if uses:
            sigs = [("fs::" + (u.cls + "::" if u.cls else "") + u.name, u.signature) for u in uses]
            e.notes = "<b>C++</b> " + " · ".join(
                f'<a href="#cpp-{(u.cls + "." if u.cls else "")}{u.name}"><code>{esc(n)}</code></a>' for (n, _), u in zip(sigs, uses))
            e.search_extra = " ".join(n for n, _ in sigs)
        e.example = EX.get(e.id, "")
        entries.append(e)
    # C++ classes and functions
    cpp_area = {"Error": "Licensing & library", "Handle": "Licensing & library", "Spectrum": "Measurements",
                "Measurement": "Measurements", "FittedParameter": "Fitting & statistics", "FitResult": "Fitting & statistics",
                "Model": "Models & layers", "AiResult": "AI fit", "Instrument": "Instruments", "Verbose": "Licensing & library",
                "version": "Licensing & library", "useLicense": "Licensing & library", "cancel": "Licensing & library",
                "lastMessage": "Licensing & library", "aiFit": "AI fit"}
    for it in cpp:
        key = it.cls or it.name
        area = cpp_area.get(key, "Licensing & library")
        cid = f"cpp-{it.cls + '.' if it.cls else ''}{it.name}"
        doc = it.doc
        if not doc and it.calls:
            doc = _python_text(cdoc.get(it.calls[0], ""))
            if it.kind not in ("class", "struct", "alias", "field"):
                report["undocumented_cpp"].append(f"{it.cls + '::' if it.cls else ''}{it.name}")
        e = Entry("c", cid, area, f"cpp-{key}", ("C++ " + it.kind), f"fs::{it.cls + '::' if it.cls else ''}{it.name}",
                  it.signature, f"<p>{_link_fs(esc(doc))}</p>" if doc else "",
                  parent=f"cpp-{it.cls}" if it.cls else "", is_card=it.kind in ("class", "struct"))
        if it.calls:
            e.notes = "<b>C</b> " + " · ".join(f'<a href="#c-{c}"><code>{c}</code></a>' for c in it.calls)
            e.search_extra = " ".join(it.calls)
        if it.name == "Handle":
            e.summary += "<p>The base of every object class: move-only, frees its handle when destroyed.</p>"
        entries.append(e)

    # ---- Python ----
    py = parse_python()
    entries.append(Entry("py", "py-start", "Getting started", "start", "guide", "The Python module", "", guide_py(),
                         is_card=True))

    def py_area(cls: str, name: str, kind: str) -> str:
        if cls == "" and kind == "function":
            return "AI fit" if name == "ai_fit" else "Licensing & library"
        owner = cls or name
        if owner in ("Handle", "FilmSenseError"):
            return "Licensing & library"
        if owner == "AiResult":
            return "AI fit"
        if owner in ("FitResult", "FittedParameter") or (cls == "Model" and name in ("fit", "rmse", "smooth_curve")):
            return "Fitting & statistics"
        if owner == "Measurement":
            return "Measurements"
        if owner == "Instrument":
            return "Instruments"
        return "Models & layers"

    entries.append(Entry("py", "py-Handle", "Licensing & library", "py-Handle", "common", "Every object",
                         "Measurement, Model, FitResult, AiResult, Instrument",
                         "<p>What every SDK object has: it frees its native object when garbage-collected, or now with "
                         "<code>release()</code>, or at the end of a <code>with</code> block.</p>", is_card=True))
    for it in py:
        area = py_area(it.cls, it.name, it.kind)
        if it.cls == "":
            pid, group, parent, name = f"py-{it.name}", f"py-{it.name}", "", it.name
            is_card = it.kind in ("class", "dataclass", "exception")
        else:
            pid, name, is_card = f"py-{it.cls}.{it.name}", f"{it.cls}.{it.name}", False
            if area == py_area("", it.cls, "class"):
                group, parent = f"py-{it.cls}", f"py-{it.cls}"
            else:   # a method shown in another area than its class (Model.fit under Fitting)
                group, parent = f"py-{it.cls}-{slug(area)}", ""
        doc = it.doc or PY_FALLBACK.get(name, "")
        if it.kind in ("attribute", "field") and not doc:
            doc = PY_ATTR_DOCS.get((it.cls, it.name), "")
        elif it.kind in ("attribute", "field") and (it.cls, it.name) in PY_ATTR_DOCS and len(doc) < 25:
            doc = PY_ATTR_DOCS[(it.cls, it.name)]
        if not it.doc and it.kind not in ("attribute", "field"):
            report["undocumented_py"].append(name)
        if not doc and it.calls:
            doc = _python_text(cdoc.get(it.calls[0], ""))
        summary = f"<p>{_link_fs(doc if '<' in doc else esc(doc), 'c')}</p>" if doc else ""
        e = Entry("py", pid, area, group, it.kind, name, it.signature, summary, parent=parent, is_card=is_card)
        if it.calls:
            e.notes = "<b>C</b> " + " · ".join(f'<a href="#c-{c}"><code>{c}</code></a>' for c in it.calls)
            e.search_extra = " ".join(it.calls)
        e.example = EX.get(pid, "")
        entries.append(e)

    # ---- LabVIEW ----
    entries.append(Entry("lv", "lv-start", "Getting started", "start", "guide", "LabVIEW: Call Library Function Nodes", "", guide_lv(),
                         is_card=True))
    for f in funcs:
        area = C_SECTION_AREA.get(f.section, "Licensing & library")
        e = Entry("lv", f"lv-{f.name}", area, f"{f.section}-{f.group}", "function", f.name,
                  f"{f.ret} {f.name}(" + (", ".join(f"{p.type} {p.name}" for p in f.params) or "void") + ")",
                  c_doc_html(f.doc).replace('href="#c-', 'href="#lv-'))
        e.extra = lv_table(f)
        e.notes = lv_notes(f)
        entries.append(e)
    return entries, report, (files, types, funcs, typedefs, cpp, py)


# ======================================================================================================================
# Render
# ======================================================================================================================

def resolve_crefs(html_text: str, ids: set, cs_names: dict) -> str:
    def rep(m):
        target, ctx, text = html.unescape(m.group(1)), html.unescape(m.group(2)), m.group(3)
        t = re.sub(r"^[TMPFE]:", "", target)
        t = re.sub(r"\(.*\)$", "", t)
        t = re.sub(r"^FilmSense\.Sdk\.(Ui\.|Licensing\.)?", "", t)
        shown = text or esc(t)
        parts = t.split(".")
        cands = []
        if len(parts) >= 2:
            cands.append(f"cs-{parts[-2]}.{parts[-1]}")
        cands += [f"cs-{ctx}.{parts[-1]}", f"cs-{parts[-1]}"]
        if parts[-1] in cs_names:
            cands.append(cs_names[parts[-1]])
        for c in cands:
            if c in ids:
                return f'<a href="#{c}"><code>{shown}</code></a>'
        return f"<code>{shown}</code>"
    return re.sub(r'<cref t="([^"]*)" c="([^"]*)">(.*?)</cref>', rep, html_text, flags=re.S)


CSS = r"""
:root{--bg:#ffffff;--fg:#1c1e21;--muted:#5d6570;--faint:#8a919b;--line:#e2e5e9;--panel:#f6f7f9;--code:#f2f3f5;
--accent:#b3261e;--accent-soft:rgba(179,38,30,.08);--hl:#fff3b0;--head:118px;--shadow:0 6px 24px rgba(0,0,0,.12)}
@media (prefers-color-scheme:dark){:root{--bg:#15171a;--fg:#e5e7ea;--muted:#a0a7b1;--faint:#7c838d;--line:#2a2e34;
--panel:#1c1f23;--code:#1f2328;--accent:#ff7a70;--accent-soft:rgba(255,122,112,.10);--hl:#5a4a00;--shadow:0 6px 24px rgba(0,0,0,.5)}}
*{box-sizing:border-box}
[hidden]{display:none!important}
html{scroll-behavior:auto}
body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.55 system-ui,-apple-system,"Segoe UI",Roboto,Helvetica,Arial,sans-serif}
code,pre,.sig,kbd{font-family:ui-monospace,SFMono-Regular,Menlo,Consolas,"Liberation Mono",monospace;font-size:13px}
a{color:var(--accent);text-decoration:none}a:hover{text-decoration:underline}
a code{color:inherit}
code{background:var(--code);padding:1px 4px;border-radius:4px}
pre{background:var(--code);padding:12px 14px;border-radius:6px;overflow:auto;line-height:1.45;margin:10px 0}
pre code{background:none;padding:0}
header.top{position:sticky;top:0;z-index:30;background:var(--bg);border-bottom:1px solid var(--line)}
.bar{display:flex;align-items:center;gap:16px;padding:10px 24px 6px;max-width:1440px;margin:0 auto;flex-wrap:wrap}
.brand{font-weight:600;font-size:16px;white-space:nowrap}.brand small{color:var(--muted);font-weight:400;margin-left:6px}
.search{flex:1;min-width:220px;display:flex;align-items:center;gap:10px}
.search input{flex:1;font:inherit;padding:7px 12px;border:1px solid var(--line);border-radius:7px;background:var(--panel);color:var(--fg);min-width:0}
.search input:focus{outline:2px solid var(--accent-soft);border-color:var(--accent)}
#count{color:var(--muted);font-size:13px;white-space:nowrap}
.tabs{display:flex;gap:2px;padding:0 24px;max-width:1440px;margin:0 auto;overflow-x:auto}
.tabs button{font:inherit;font-size:14px;background:none;border:0;border-bottom:2px solid transparent;color:var(--muted);
padding:8px 14px;cursor:pointer;white-space:nowrap}
.tabs button[aria-selected=true]{color:var(--fg);border-bottom-color:var(--accent);font-weight:600}
.tabs button .n{font-size:12px;color:var(--faint);margin-left:6px;font-weight:400}
#tocbtn{display:none;font:inherit;font-size:13px;border:1px solid var(--line);background:var(--panel);color:var(--fg);border-radius:6px;padding:5px 10px;cursor:pointer}
.layout{display:grid;grid-template-columns:270px minmax(0,1fr);max-width:1440px;margin:0 auto}
aside.toc{position:sticky;top:var(--head);height:calc(100vh - var(--head));overflow:auto;border-right:1px solid var(--line);padding:14px 10px 40px 24px;font-size:13.5px}
aside.toc nav{display:none}aside.toc nav.on{display:block}
.toc .a{font-weight:600;color:var(--fg);margin:14px 0 4px;font-size:12px;text-transform:uppercase;letter-spacing:.04em}
.toc a{display:block;color:var(--muted);padding:2px 0 2px 8px;border-left:2px solid transparent;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.toc a:hover{color:var(--fg);text-decoration:none;border-left-color:var(--line)}
main{padding:10px 32px 120px;min-width:0}
.keyterm{background:var(--panel);border:1px solid var(--line);border-radius:8px;padding:10px 14px;margin:14px 0 4px;font-size:14px}
.panel{display:none}.panel.on{display:block}
section.area>h2{font-size:22px;margin:34px 0 6px;padding-bottom:6px;border-bottom:2px solid var(--line)}
.group{margin:8px 0 24px}
.entry{border-top:1px solid var(--line);padding:14px 0 12px;scroll-margin-top:calc(var(--head) + 14px)}
.entry.card{border-top:0;padding-top:18px}
.entry.card>.head h3{font-size:18px;margin:0}
.entry.member{margin-left:14px;padding-left:14px;border-left:2px solid var(--line);border-top:0;margin-top:2px}
.head{display:flex;align-items:baseline;gap:10px;flex-wrap:wrap}
.head h3{font-size:15px;margin:0;font-weight:600}
.kind{font-size:11px;text-transform:uppercase;letter-spacing:.05em;color:var(--faint);border:1px solid var(--line);border-radius:4px;padding:0 5px}
.anchor{color:var(--faint);font-size:13px;opacity:0;transition:opacity .1s}.entry:hover>.head .anchor{opacity:1}
.sig{display:block;background:var(--code);border-radius:6px;padding:8px 12px;margin:8px 0 6px;white-space:pre-wrap;overflow-wrap:anywhere;line-height:1.5}
.desc p{margin:6px 0}.desc ul,.desc ol{margin:6px 0;padding-left:22px}
.tablewrap{overflow-x:auto;margin:8px 0}
table.params{border-collapse:collapse;width:100%;font-size:14px}
table.params th{text-align:left;font-size:12px;text-transform:uppercase;letter-spacing:.04em;color:var(--muted);border-bottom:1px solid var(--line);padding:5px 8px;font-weight:600}
table.params td{border-bottom:1px solid var(--line);padding:6px 8px;vertical-align:top}
table.params td:first-child{white-space:nowrap}
table.lv td{font-size:13.5px}
.lbl{font-size:12px;text-transform:uppercase;letter-spacing:.04em;color:var(--muted);font-weight:600;margin-top:10px}
.returns,.notes{margin:6px 0;font-size:14px}.notes{color:var(--muted)}
.lvfn{display:grid;grid-template-columns:auto 1fr;gap:3px 14px;font-size:13.5px;margin:8px 0}
.lvfn span{color:var(--muted)}.lvfn code{justify-self:start}
ul.conv{padding-left:20px}ul.conv li{margin:6px 0}
.empty{display:none;background:var(--panel);border:1px solid var(--line);border-radius:8px;padding:12px 16px;margin:20px 0}
.empty button{font:inherit;font-size:13px;margin:4px 6px 0 0;border:1px solid var(--line);background:var(--bg);color:var(--accent);border-radius:6px;padding:3px 9px;cursor:pointer}
kbd{border:1px solid var(--line);border-bottom-width:2px;border-radius:4px;padding:0 5px;font-size:12px;color:var(--muted)}
h4{margin:18px 0 4px;font-size:14px}
footer{color:var(--faint);font-size:12px;margin:40px 0 0}
@media (max-width:1000px){.layout{grid-template-columns:minmax(0,1fr)}aside.toc{display:none;position:fixed;left:0;top:var(--head);width:min(320px,86vw);
background:var(--bg);z-index:25;box-shadow:var(--shadow)}aside.toc.open{display:block}#tocbtn{display:inline-block}}
@media (max-width:640px){.search kbd{display:none}.bar{padding:8px 16px 4px;gap:10px}.tabs{padding:0 10px}main{padding:6px 16px 100px}
.entry.member{margin-left:4px;padding-left:10px}.brand small{display:none}}
@media print{header.top,aside.toc{display:none}.layout{display:block}.panel{display:block!important}.anchor{display:none}}
"""

JS = r"""
(function(){
  var q=document.getElementById('q'), countEl=document.getElementById('count');
  var tabs=[].slice.call(document.querySelectorAll('.tabs button'));
  var panels=[].slice.call(document.querySelectorAll('.panel'));
  var navs=[].slice.call(document.querySelectorAll('aside.toc nav'));
  var entries=[].slice.call(document.querySelectorAll('.entry'));
  var groups=[].slice.call(document.querySelectorAll('.group'));
  var areas=[].slice.call(document.querySelectorAll('section.area'));
  var tocLinks=[].slice.call(document.querySelectorAll('aside.toc a'));
  var names={}; tabs.forEach(function(t){names[t.dataset.lang]=t.dataset.label;});
  var totals={}; entries.forEach(function(e){totals[e.dataset.lang]=(totals[e.dataset.lang]||0)+1;});
  var current='cs';
  function store(k,v){try{localStorage.setItem(k,v);}catch(e){}}
  function load(k){try{return localStorage.getItem(k);}catch(e){return null;}}
  function show(lang){
    current=lang;
    tabs.forEach(function(t){t.setAttribute('aria-selected',t.dataset.lang===lang?'true':'false');});
    panels.forEach(function(p){p.classList.toggle('on',p.dataset.lang===lang);});
    navs.forEach(function(n){n.classList.toggle('on',n.dataset.lang===lang);});
    store('fsref.tab',lang); filter(false);
  }
  function filter(scroll){
    var terms=q.value.toLowerCase().trim().split(/\s+/).filter(Boolean);
    var counts={}, total=0, visible={};
    entries.forEach(function(e){
      var ok=!terms.length||terms.every(function(t){return e.dataset.s.indexOf(t)>=0;});
      e.hidden=!ok; if(ok){counts[e.dataset.lang]=(counts[e.dataset.lang]||0)+1; total++; visible[e.id]=1;}
    });
    if(terms.length){ entries.forEach(function(e){ if(!e.hidden&&e.dataset.parent){var p=document.getElementById(e.dataset.parent); if(p&&p.hidden){p.hidden=false; visible[p.id]=1;}} }); }
    groups.forEach(function(g){g.hidden=!g.querySelector('.entry:not([hidden])');});
    areas.forEach(function(a){a.hidden=!a.querySelector('.group:not([hidden])');});
    tocLinks.forEach(function(a){var id=a.getAttribute('href').slice(1); var el=document.getElementById(id); a.hidden=!!(el&&(el.hidden||(el.closest&&el.closest('[hidden]'))));});
    tabs.forEach(function(t){t.querySelector('.n').textContent=terms.length?(counts[t.dataset.lang]||0):(totals[t.dataset.lang]||0);});
    countEl.textContent=terms.length?(total+' match'+(total===1?'':'es')+' · '+(counts[current]||0)+' in '+names[current]):(entries.length+' entries');
    panels.forEach(function(p){
      var box=p.querySelector('.empty'); if(!box) return;
      if(terms.length&&!(counts[p.dataset.lang])&&total){
        var html='No matches in '+names[p.dataset.lang]+'. Matches in: ';
        tabs.forEach(function(t){var n=counts[t.dataset.lang]; if(n&&t.dataset.lang!==p.dataset.lang) html+='<button data-go="'+t.dataset.lang+'">'+names[t.dataset.lang]+' ('+n+')</button>';});
        box.innerHTML=html; box.style.display='block';
      } else if(terms.length&&!total){ box.textContent='No matches.'; box.style.display='block'; }
      else box.style.display='none';
    });
    if(scroll) window.scrollTo(0,0);
  }
  tabs.forEach(function(t){t.addEventListener('click',function(){show(t.dataset.lang); if(location.hash) history.replaceState(null,'',location.pathname+location.search);});});
  document.addEventListener('click',function(ev){var b=ev.target.closest&&ev.target.closest('[data-go]'); if(b) show(b.dataset.go);});
  var timer=null;
  q.addEventListener('input',function(){clearTimeout(timer); timer=setTimeout(function(){filter(true);},80);});
  document.addEventListener('keydown',function(ev){
    var t=ev.target.tagName;
    if(ev.key==='/'&&t!=='INPUT'&&t!=='TEXTAREA'){ev.preventDefault(); q.focus(); q.select();}
    else if(ev.key==='Escape'&&document.activeElement===q){q.value=''; filter(false); q.blur();}
  });
  var toc=document.querySelector('aside.toc'), tocbtn=document.getElementById('tocbtn');
  tocbtn.addEventListener('click',function(){toc.classList.toggle('open');});
  toc.addEventListener('click',function(ev){if(ev.target.tagName==='A') toc.classList.remove('open');});
  function headHeight(){document.documentElement.style.setProperty('--head',document.querySelector('header.top').offsetHeight+'px');}
  window.addEventListener('resize',headHeight); headHeight();
  function goHash(){
    var id=decodeURIComponent(location.hash.slice(1)); if(!id) return false;
    var el=document.getElementById(id); if(!el) return false;
    var p=el.closest('.panel'); if(p&&p.dataset.lang!==current) show(p.dataset.lang);
    if(el.hidden||el.closest('[hidden]')){q.value=''; filter(false);}
    setTimeout(function(){el.scrollIntoView();},0); return true;
  }
  window.addEventListener('hashchange',goHash);
  var saved=load('fsref.tab'); show(saved&&names[saved]?saved:'cs');
  if(location.hash) window.addEventListener('load',function(){requestAnimationFrame(function(){setTimeout(goHash,0);});});
})();
"""


def render_entry(e: Entry, ids: set) -> str:
    cls = "entry card" if e.is_card else ("entry member" if e.parent else "entry")
    parts = [f'<article class="{cls}" id="{esc(e.id)}" data-lang="{e.lang}"' +
             (f' data-parent="{esc(e.parent)}"' if e.parent else "") + f' data-s="{{S}}">']
    parts.append(f'<div class="head"><h3>{esc(e.name)}</h3>' + (f'<span class="kind">{esc(e.kind)}</span>' if e.kind != "guide" else "")
                 + f'<a class="anchor" href="#{esc(e.id)}" aria-label="Link to {esc(e.name)}">#</a></div>')
    if e.signature:
        parts.append(f'<code class="sig">{esc(e.signature)}</code>')
    if e.summary:
        parts.append(f'<div class="desc">{e.summary}</div>')
    if e.params:
        has_type = any(p.type for p in e.params)
        rows = []
        for p in e.params:
            d = (f' <span class="notes">(default <code>{esc(p.default)}</code>)</span>' if p.default is not None else "")
            rows.append(f"<tr><td><code>{esc(p.name)}</code></td>" + (f"<td><code>{esc(p.type)}</code></td>" if has_type else "")
                        + f"<td>{p.doc}{d}</td></tr>")
        parts.append(f'<div class="lbl">{esc(e.param_head)}</div><div class="tablewrap"><table class="params"><tbody>'
                     + "".join(rows) + "</tbody></table></div>")
    if e.returns:
        parts.append(f'<div class="returns"><b>Returns</b> {e.returns}</div>')
    if e.extra:
        parts.append(e.extra)
    if e.notes:
        parts.append(f'<div class="notes">{e.notes}</div>')
    if e.example:
        parts.append(f'<div class="lbl">Example</div><pre><code>{esc(e.example)}</code></pre>')
    parts.append("</article>")
    out = "".join(parts)
    search = " ".join([e.name, e.signature, e.kind, plain(e.summary), plain(e.returns), plain(e.notes),
                       " ".join(p.name for p in e.params), e.search_extra])
    search = re.sub(r"\s+", " ", search.lower()).strip()
    return out.replace("{S}", esc(search, quote=True), 1)


def render(entries: list[Entry]) -> str:
    ids = {e.id for e in entries}
    cs_names = {}
    for e in entries:
        if e.lang == "cs":
            short = e.id[3:].split(".")[-1]
            cs_names.setdefault(short, e.id)
    by_lang = {lang: [e for e in entries if e.lang == lang] for lang, _ in LANGS}
    panels, navs = [], []
    for lang, label in LANGS:
        es = by_lang[lang]
        body, toc = [], []
        for area in AREAS:
            ae = [e for e in es if e.area == area]
            if not ae:
                continue
            aid = f"{lang}-area-{slug(area)}"
            toc.append(f'<div class="a">{esc(area)}</div>')
            body.append(f'<section class="area" id="{aid}"><h2>{esc(area)}</h2>')
            order = []
            for e in ae:
                if e.group not in order:
                    order.append(e.group)
            for g in order:
                ge = [e for e in ae if e.group == g]
                cards = [e for e in ge if e.is_card]
                ge = cards + [e for e in ge if not e.is_card]
                body.append('<div class="group">' + "".join(render_entry(e, ids) for e in ge) + "</div>")
                if cards:
                    toc.append(f'<a href="#{esc(cards[0].id)}">{esc(cards[0].name)}</a>')
                else:
                    for e in ge:
                        toc.append(f'<a href="#{esc(e.id)}">{esc(e.name)}</a>')
            body.append("</section>")
        panels.append(f'<div class="panel" id="panel-{lang}" data-lang="{lang}" role="tabpanel" aria-label="{esc(label)}">'
                      f'<div class="empty"></div>' + "".join(body) + "</div>")
        navs.append(f'<nav data-lang="{lang}" aria-label="{esc(label)} contents">' + "".join(toc) + "</nav>")
    tabs = "".join(f'<button role="tab" data-lang="{lang}" data-label="{esc(label)}" aria-selected="false">{esc(label)}'
                   f'<span class="n"></span></button>' for lang, label in LANGS)
    page = f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>FilmSense SDK Reference</title>
<meta name="description" content="Every command of the FilmSense SDK {esc(version())}: C#, C / C++, Python and LabVIEW.">
<style>{CSS}</style>
</head>
<body>
<header class="top">
<div class="bar">
<div class="brand">FilmSense SDK <small>{esc(version())} · command reference</small></div>
<div class="search"><input id="q" type="search" placeholder="Search all commands" aria-label="Search all commands" autocomplete="off" spellcheck="false"><kbd>/</kbd><span id="count"></span></div>
<button id="tocbtn" type="button">Contents</button>
</div>
<div class="tabs" role="tablist">{tabs}</div>
</header>
<div class="layout">
<aside class="toc">{''.join(navs)}</aside>
<main>
<div class="keyterm">{RMSE_NOTE}</div>
{''.join(panels)}
<footer>Generated from the SDK's source code. FilmSense SDK {esc(version())}.</footer>
</main>
</div>
<script>{JS}</script>
</body>
</html>
"""
    return resolve_crefs(page, ids, cs_names)


# ======================================================================================================================
# Checks
# ======================================================================================================================

class Checker(HTMLParser):
    VOID = {"br", "img", "input", "meta", "link", "hr", "col", "wbr", "area", "base", "source"}

    def __init__(self):
        super().__init__()
        self.stack, self.errors, self.ids, self.entries = [], [], [], []

    def handle_starttag(self, tag, attrs):
        a = dict(attrs)
        if "id" in a:
            self.ids.append(a["id"])
        if tag == "article" and "data-s" in a:
            self.entries.append((a["id"], a.get("data-lang"), a["data-s"]))
        if tag not in self.VOID:
            self.stack.append(tag)

    def handle_endtag(self, tag):
        if tag in self.VOID:
            return
        if not self.stack or self.stack[-1] != tag:
            self.errors.append(f"unexpected </{tag}> (open: {self.stack[-3:]})")
            if tag in self.stack:
                while self.stack and self.stack.pop() != tag:
                    pass
            return
        self.stack.pop()


def check(page: str, entries, report, sources) -> bool:
    files, types, funcs, typedefs, cpp, py = sources
    ok = True
    c = Checker()
    c.feed(page)
    if c.errors or c.stack:
        ok = False
        print("HTML NOT WELL-FORMED:", c.errors[:10], "unclosed:", c.stack[:10])
    dup = {i for i in c.ids if c.ids.count(i) > 1}
    if dup:
        ok = False
        print("DUPLICATE IDS:", sorted(dup)[:20])
    ids = set(c.ids)
    missing_c = [f.name for f in funcs if f"c-{f.name}" not in ids]
    missing_lv = [f.name for f in funcs if f"lv-{f.name}" not in ids]
    if missing_c or missing_lv:
        ok = False
        print("MISSING C functions:", missing_c, "LabVIEW:", missing_lv)
    missing_py = []
    for it in py:
        pid = f"py-{it.name}" if not it.cls else f"py-{it.cls}.{it.name}"
        if pid not in ids:
            missing_py.append(pid)
    if missing_py:
        ok = False
        print("MISSING Python:", missing_py)
    missing_cpp = [f"cpp-{it.cls + '.' if it.cls else ''}{it.name}" for it in cpp
                   if f"cpp-{it.cls + '.' if it.cls else ''}{it.name}" not in ids]
    if missing_cpp:
        ok = False
        print("MISSING C++:", missing_cpp)
    # C#: every public source declaration
    missing_cs = []
    pub = [t for t in types if t.is_public]
    for t in pub:
        if f"cs-{t.name}" not in ids:
            missing_cs.append(t.name)
        for m in t.members:
            if not m.is_public or m.kind in ("class", "record", "struct", "interface", "enum") or m.name in SKIP_MEMBERS:
                continue
            if m.kind == "ctor":
                if not any(i.startswith(f"cs-{t.name}.ctor") for i in ids):
                    missing_cs.append(f"{t.name}.ctor")
                continue
            if (m.name == "ToString" or "override" in m.mods) and m.doc is None:
                continue
            if f"cs-{t.name}.{m.name}" not in ids:
                missing_cs.append(f"{t.name}.{m.name}")
        for p in t.record_params if t.kind == "record" else []:
            if f"cs-{t.name}.{p.name}" not in ids:
                missing_cs.append(f"{t.name}.{p.name}")
    if missing_cs:
        ok = False
        print("MISSING C#:", missing_cs)
    # XML cross-check: members of public types that are public in the source must be on the page
    pub_types = {t.name: t for t in pub}
    all_types = {t.name: t for t in types}
    xml_missing, xml_nonpublic, xml_unknown, xml_total = [], 0, [], 0
    for xp in CS_XML:
        if not xp.exists():
            report["warnings"].append(f"{xp.name} not built: XML cross-check skipped for it")
            continue
        for m in ET.parse(xp).getroot().find("members"):
            xml_total += 1
            nm = m.get("name")
            kind, full = nm[0], re.sub(r"\(.*$", "", nm[2:])
            parts = full.split(".")
            if kind == "T":
                tname, member = parts[-1], None
            else:
                tname, member = parts[-2], parts[-1]
            if tname not in all_types:
                xml_unknown.append(nm)
                continue
            t = all_types[tname]
            if tname not in pub_types:
                xml_nonpublic += 1
                continue
            if member is None:
                if f"cs-{tname}" not in ids:
                    xml_missing.append(nm)
                continue
            if member == "#ctor":
                if t.kind == "record" or t.record_params or any(i.startswith(f"cs-{tname}.ctor") for i in ids):
                    continue
                if any(x.kind == "ctor" and x.is_public for x in t.members):
                    xml_missing.append(nm)
                else:
                    xml_nonpublic += 1
                continue
            if member in SKIP_MEMBERS:
                continue
            src_members = [x for x in t.members if x.name == member]
            in_record = any(p.name == member for p in t.record_params)
            if not src_members and not in_record:
                xml_unknown.append(nm)
                continue
            if in_record or any(x.is_public for x in src_members):
                if f"cs-{tname}.{member}" not in ids:
                    xml_missing.append(nm)
            else:
                xml_nonpublic += 1
    if xml_missing:
        ok = False
        print("XML members of the public API missing from the page:", xml_missing)
    report["xml"] = (xml_total, xml_nonpublic, xml_unknown)
    # search index
    report["search"] = {}
    for query in ["simulate", "covariance", "fs_fit", "calibrat", "ai fit", "thickness", "smooth"]:
        terms = query.split()
        hits = {}
        for _, lang, s in c.entries:
            if all(t in s for t in terms):
                hits[lang] = hits.get(lang, 0) + 1
        report["search"][query] = hits
        if not hits:
            ok = False
            print(f"SEARCH: no hits for {query!r}")
    report["counts"] = {lang: sum(1 for _, l, _ in c.entries if l == lang) for lang, _ in LANGS}
    leftover = re.findall(r"<cref\b", page)
    if leftover:
        ok = False
        print("UNRESOLVED cref placeholders:", len(leftover))
    return ok


def main():
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    entries, report, sources = build()
    page = render(entries)
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(page, encoding="utf-8", newline="\n")
    ok = check(page, entries, report, sources)
    files, types, funcs, typedefs, cpp, py = sources
    print(f"Wrote {OUT} ({len(page) // 1024} KB)")
    print("Entries per tab:", report["counts"])
    print(f"Sources: {sum(1 for t in types if t.is_public)} public C# types, {len(funcs)} C functions, "
          f"{len(typedefs)} C types, {len(cpp)} C++ items, {len(py)} Python items")
    xml_total, xml_nonpublic, xml_unknown = report.get("xml", (0, 0, []))
    print(f"XML cross-check: {xml_total} members, {xml_nonpublic} not public API, {len(xml_unknown)} not in the source "
          f"(generated or stale): {xml_unknown[:8]}")
    print("Search check:", report["search"])
    for k in ("undocumented_cs", "undocumented_py", "undocumented_cpp"):
        print(f"{k} ({len(report[k])}):", ", ".join(report[k]) or "-")
    for w in report["warnings"]:
        print("warning:", w)
    print("CHECKS PASSED" if ok else "CHECKS FAILED")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
