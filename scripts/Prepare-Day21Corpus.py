"""Rebuild the day 21 text fixture from the supplied 2011 Russian manual (pdfplumber)."""
import argparse
import hashlib
import json
import re
from pathlib import Path

import pdfplumber


CHAPTERS = [("walls", "Стены", 259, 303), ("doors", "Двери", 305, 312),
            ("windows", "Окна", 313, 318)]


def join_lines(left, right):
    if left.endswith("-") and right[:1].islower():
        return left[:-1] + right
    return left + " " + right if left else right


def blocks_on_page(page):
    # Running footers lie below the body on both odd and even pages.
    lines = [line for line in page.extract_text_lines() if line["top"] < 760]
    rules = sorted({round(e["top"]) for e in page.horizontal_edges if e["width"] > 400})
    words = page.extract_words()
    table_column = None
    rows = []
    previous_bottom = 0
    for line in lines:
        text = line["text"].strip()
        top = line["top"]
        first = line["chars"][0]
        heading = "KievitPro-Bold" in first["fontname"] and first["size"] >= 9.5
        if text.isdecimal() and first["size"] > 18:
            continue
        if heading:
            table_column = None
        if text == "Имя Описание":
            table_column = next(w["x0"] for w in words
                                if abs(w["top"] - top) < 3 and w["text"] == "Описание")
        if table_column is not None:
            # pdfplumber inserts inferred spaces in line["text"], not in the char array.
            parts = []
            for right in (False, True):
                parts.append(" ".join(w["text"] for w in words
                                      if top - 2 <= w["top"] < line["bottom"] - 2
                                      and (w["x0"] >= table_column - 1) == right))
            new_row = any(previous_bottom - 1 < y <= top + 1 for y in rules)
            if new_row or not rows or rows[-1]["kind"] != "table":
                rows.append(dict(kind="table", cells=parts))
            else:
                rows[-1]["cells"] = [join_lines(a, b) if b else a for a, b in zip(rows[-1]["cells"], parts)]
        else:
            numbered = re.match(r"^(\d+)(?=[А-ЯЁA-Z ])", text)
            item = text.startswith("■") or (numbered and "Semibold" in first["fontname"])
            if item and numbered:
                text = numbered[1] + ". " + text[numbered.end():].lstrip()
            if heading or item or not rows or rows[-1]["kind"] in ("heading", "table") or top - previous_bottom > 5:
                rows.append(dict(kind="heading" if heading else "list" if item else "paragraph", text=text))
            else:
                rows[-1]["text"] = join_lines(rows[-1]["text"], text)
        previous_bottom = line["bottom"]
    for row in rows:
        if row["kind"] == "table":
            row["text"] = " | ".join(row.pop("cells"))
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pdf", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    data = dict(source=args.pdf.name, sha256=hashlib.sha256(args.pdf.read_bytes()).hexdigest(), documents=[])
    with pdfplumber.open(args.pdf) as pdf:
        for key, title, first, last in CHAPTERS:
            blocks = []
            for number in range(first, last + 1):
                page = pdf.pages[number - 1]
                for block in blocks_on_page(page):
                    blocks.append(dict(page=number, **block))
                page.close()
            if not any(b["kind"] == "heading" and b["text"] == title for b in blocks):
                raise ValueError(f"Expected chapter {title} on PDF page {first}")
            data["documents"].append(dict(id=key, title=title, blocks=blocks))
    args.output.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
