"""Rebuild the condition-only Volume I title catalog from the approved tabular workbook.

Only positions A and B are read. The first B of each contiguous four-character
subcategory block is the formal heading; later rows are inclusions/definitions.
No clinical test cases, mappings, or third-volume index entries are inputs.
"""
import argparse
from collections import defaultdict
from hashlib import sha256
from io import BytesIO
from pathlib import Path
import posixpath
import re
from xml.etree import ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "knowledge" / "ICD第一卷标准诊断 (stuz刘审).xlsx"
OUTPUT = ROOT / "src" / "ICD.Engine.Application" / "VolumeOneTabularTitles.tsv"
SCHEMA = "ICD-10 Volume I tabular titles v1"
SHEET = "ZZZ"
SCOPE = re.compile(r"Z(?:5[6-9]|6[0-2])\.[0-9]", re.ASCII)
NS = "{http://schemas.openxmlformats.org/spreadsheetml/2006/main}"
REL = "{http://schemas.openxmlformats.org/officeDocument/2006/relationships}id"


def all_a_b_rows(z):
    relations = {r.attrib["Id"]: r.attrib["Target"] for r in
                 ET.fromstring(z.read("xl/_rels/workbook.xml.rels"))}
    strings = (
        ["".join(t.text or "" for t in s.iter(NS + "t"))
         for s in ET.fromstring(z.read("xl/sharedStrings.xml"))]
        if "xl/sharedStrings.xml" in z.namelist() else []
    )
    for sheet in ET.fromstring(z.read("xl/workbook.xml")).iter(NS + "sheet"):
        name = sheet.attrib["name"]
        target = relations[sheet.attrib[REL]]
        path = target.lstrip("/") if target.startswith("/") else posixpath.normpath("xl/" + target)
        with z.open(path) as stream:
            for _, row in ET.iterparse(stream, events=["end"]):
                if row.tag != NS + "row":
                    continue
                values = {}
                for cell in row:
                    column = cell.attrib.get("r", "").rstrip("0123456789")
                    if column not in ("A", "B"):
                        continue
                    kind = cell.attrib.get("t")
                    literal = cell.findtext(NS + "v") or ""
                    if kind == "s" and literal:
                        literal = strings[int(literal)]
                    elif kind == "inlineStr":
                        literal = "".join(t.text or "" for t in cell.iter(NS + "t"))
                    values[column] = literal
                yield name, int(row.attrib["r"]), values.get("A", ""), values.get("B", "")
                row.clear()


def formal_headings(rows):
    titles_to_codes = defaultdict(set)
    headings = {}
    prev_code = ""
    for sheet, row, code, title in rows:
        if code and title:
            titles_to_codes[title].add(code)
        if sheet != SHEET:
            continue
        if code != prev_code and SCOPE.fullmatch(code):
            if code in headings or not title or title != title.strip() or any(c in title for c in "\t\n\r"):
                raise ValueError(f"non-contiguous or invalid formal heading at {SHEET}!A{row}:B{row}")
            headings[code] = row, title
        prev_code = code

    if {code[:3] for code in headings} != {f"Z{i:d}" for i in range(56, 63)}:
        raise ValueError("missing a subcategory block in the pilot scope")
    for code, (row, title) in headings.items():
        # Cross-check all first-volume A/B cells, including other sheets and inclusion rows.
        if titles_to_codes[title] != {code}:
            raise ValueError(f"ambiguous heading at {SHEET}!B{row}: {sorted(titles_to_codes[title])}")
    return [(row, code, title) for code, (row, title) in headings.items()]


def build(source):
    raw = source.read_bytes()
    with ZipFile(BytesIO(raw)) as z:
        headings = formal_headings(all_a_b_rows(z))
    lines = [SCHEMA, f"Source\t{source.name}", f"SHA256\t{sha256(raw).hexdigest()}",
             f"Sheet\t{SHEET}", f"Count\t{len(headings)}"]
    lines.extend(f"{row}\t{code}\t{title}" for row, code, title in headings)
    return ("\n".join(lines) + "\n").encode("utf-8"), len(headings)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, default=SOURCE)
    parser.add_argument("--output", type=Path, default=OUTPUT)
    parser.add_argument("--check", action="store_true", help="check byte-for-byte without writing")
    args = parser.parse_args()
    expected, count = build(args.source)
    if args.check:
        if not args.output.is_file() or args.output.read_bytes() != expected:
            raise SystemExit("title resource missing or stale")
    else:
        args.output.write_bytes(expected)
    print(f"{'verified' if args.check else 'generated'}: {count} formal headings")


if __name__ == "__main__":
    main()
