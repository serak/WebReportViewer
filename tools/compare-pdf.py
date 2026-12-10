#!/usr/bin/env python
"""Compares a native render with a Crystal Reports export of the same report.

Both inputs are PDFs: the first from WebReportViewer's native renderer, the second
exported from Crystal Reports (designer or runtime). It matches text spans by their
text and reports how many agree on position, moved, are missing, or are extra, then
does the same for the drawn horizontal and vertical rules.

Needs Python 3 and PyMuPDF (`pip install pymupdf`).

Usage:
    python tools/compare-pdf.py <native.pdf> <crystal.pdf> [--tolerance 3] [--examples 12]
"""

import argparse
import re
import sys

import fitz  # PyMuPDF

DATE = re.compile(r"\b(\d{1,2})/(\d{1,2})/(\d{4})\b")


def canonical(text):
    """Rewrites M/D/YYYY dates to YYYY-MM-DD so format choices don't hide real diffs."""
    return DATE.sub(lambda m: f"{m.group(3)}-{int(m.group(1)):02d}-{int(m.group(2)):02d}", text)


def spans(page, normalize_dates):
    result = []
    for block in page.get_text("dict")["blocks"]:
        for line in block.get("lines", []):
            for span in line["spans"]:
                text = span["text"].strip()
                if text:
                    if normalize_dates:
                        text = canonical(text)
                    x, y = span["bbox"][0], span["bbox"][1]
                    result.append((text, x, y))
    return result


def rules(page):
    horizontal, vertical = [], []
    for drawing in page.get_drawings():
        for item in drawing["items"]:
            if item[0] != "l":
                continue
            a, b = item[1], item[2]
            if abs(a.y - b.y) < 0.01 and abs(a.x - b.x) > 1:
                horizontal.append((round(min(a.x, b.x), 1), round(a.y, 1), round(max(a.x, b.x), 1)))
            elif abs(a.x - b.x) < 0.01 and abs(a.y - b.y) > 1:
                vertical.append((round(a.x, 1), round(min(a.y, b.y), 1), round(max(a.y, b.y), 1)))
    return horizontal, vertical


def match(expected, actual, tolerance):
    """Greedily pairs entries with the same text whose positions agree."""
    remaining = list(actual)
    paired, moved, missing = [], [], []
    for text, x, y in expected:
        candidates = [a for a in remaining if a[0] == text]
        if not candidates:
            missing.append((text, x, y))
            continue
        best = min(candidates, key=lambda a: abs(a[1] - x) + abs(a[2] - y))
        remaining.remove(best)
        if abs(best[1] - x) <= tolerance and abs(best[2] - y) <= tolerance:
            paired.append((text, x, y, best[1], best[2]))
        else:
            moved.append((text, x, y, best[1], best[2]))
    return paired, moved, missing, remaining


def line_match(expected, actual, tolerance):
    remaining = list(actual)
    ok, off, missing = 0, [], []
    for line in expected:
        if not remaining:
            missing.append(line)
            continue
        best = min(remaining, key=lambda a: sum(abs(p - q) for p, q in zip(a, line)))
        remaining.remove(best)
        if all(abs(p - q) <= tolerance for p, q in zip(best, line)):
            ok += 1
        else:
            off.append((line, best))
    return ok, off, missing, remaining


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("native")
    parser.add_argument("crystal")
    parser.add_argument("--tolerance", type=float, default=3.0, help="points a position may differ")
    parser.add_argument("--examples", type=int, default=12)
    parser.add_argument("--ignore-date-format", action="store_true", help="treat M/D/YYYY and YYYY-MM-DD as equal")
    args = parser.parse_args()

    ours = fitz.open(args.native)
    theirs = fitz.open(args.crystal)
    print(f"pages: native {ours.page_count}, crystal {theirs.page_count}")

    total = {"same": 0, "moved": 0, "missing": 0, "extra": 0}
    for number in range(min(ours.page_count, theirs.page_count)):
        page = ours[number]
        reference = theirs[number]
        paired, moved, missing, extra = match(spans(reference, args.ignore_date_format), spans(page, args.ignore_date_format), args.tolerance)
        horizontal_ref, vertical_ref = rules(reference)
        horizontal_ours, vertical_ours = rules(page)
        h_ok, h_off, h_missing, h_extra = line_match(horizontal_ref, horizontal_ours, args.tolerance)
        v_ok, v_off, v_missing, v_extra = line_match(vertical_ref, vertical_ours, args.tolerance)
        for key, value in (("same", len(paired)), ("moved", len(moved)), ("missing", len(missing)), ("extra", len(extra))):
            total[key] += value
        print(
            f"page {number + 1}: text same {len(paired)}, moved {len(moved)}, "
            f"missing {len(missing)}, extra {len(extra)} | "
            f"rules H {h_ok}/{len(horizontal_ref)} V {v_ok}/{len(vertical_ref)}")
        for text, x, y, ax, ay in moved[: args.examples]:
            print(f"    moved   {text[:40]!r}: crystal ({x:.0f},{y:.0f}) native ({ax:.0f},{ay:.0f})")
        for text, x, y in missing[: args.examples]:
            print(f"    missing {text[:40]!r} at ({x:.0f},{y:.0f})")
        for text, x, y in extra[: args.examples]:
            print(f"    extra   {text[:40]!r} at ({x:.0f},{y:.0f})")
        if h_missing[:3]:
            print(f"    missing horizontal rules: {h_missing[:3]}")
        if v_missing[:3]:
            print(f"    missing vertical rules: {v_missing[:3]}")

    matched = total["same"] + total["moved"]
    score = matched / (matched + total["missing"] + total["extra"]) if matched else 0
    print(f"text score: {score:.1%}  ({total['same']} exact, {total['moved']} moved, {total['missing']} missing, {total['extra']} extra)")
    return 0 if score > 0.9 else 1


if __name__ == "__main__":
    sys.exit(main())
