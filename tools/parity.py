#!/usr/bin/env python3
"""Parity check: how close the native renderer comes to Crystal on a folder of reports.

Every report is exported to PDF twice from its saved data: by SAP's engine through
RptWorker.exe, and by the native renderer through rpt-inspect. The two PDFs are compared
word by word, page by page, and each report gets a status:

  match     same page count, at least 99% of the words agree
  close     at least 90% of the words agree
  differs   less than that
  no reference  Crystal cannot export it here: it needs parameter values the report does
                not store, or its database
  crystal failed / native failed   one side could not render it

Crystal's PDFs are kept and reused until the report file changes, so a rerun only renders
the native side. Results go to OUT/results.json and OUT/parity.md. With --accept they
become the baseline; later runs list what got worse or better than the baseline and exit
with 1 when anything got worse.

The PDFs and the report hold the reports' data: keep OUT out of version control (the
default, .parity, is ignored).

Needs Python 3.9+ and PyMuPDF (pip install pymupdf); Crystal's side needs Windows and the
SAP Crystal Reports runtime.

Usage:
  python tools/parity.py "D:\\Reports" [more folders or .rpt files]
         [--out .parity] [--only TEXT] [--jobs 4] [--refresh-crystal] [--accept]
"""

import argparse
import concurrent.futures
import datetime
import hashlib
import json
import os
import re
import subprocess
import sys
import time
from collections import Counter

import fitz  # PyMuPDF

ROOT = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
WORKER = os.path.join(ROOT, "src", "WebReportViewer.Worker", "bin", "Debug", "x64", "RptWorker.exe")
INSPECTOR_PROJECT = os.path.join(ROOT, "tools", "RptInspector")
INSPECTOR = os.path.join(INSPECTOR_PROJECT, "bin", "Debug", "net10.0", "rpt-inspect.dll")

DATE = re.compile(r"\b(\d{1,2})/(\d{1,2})/(\d{4})\b")
RANK = {"match": 0, "close": 1, "differs": 2, "native failed": 3, "no reference": 4, "crystal failed": 5}

# Crystal errors that mean "cannot export this from saved data on this machine", not a fault:
# parameters with no stored value, or a refresh that needs the database.
NO_REFERENCE = {"missing_parameters", "data_source_error", "logon_failed"}


# ---------- the reports ----------

def find_reports(paths, only):
    """(key, path) for every .rpt under the given folders and files; the key is its path
    relative to the folder it was found in (with the folder's name when there are several)."""
    found = []
    for given in paths:
        given = os.path.abspath(given)
        if os.path.isfile(given):
            found.append((os.path.basename(given), given))
            continue
        for folder, _, files in os.walk(given):
            for name in files:
                if name.lower().endswith(".rpt"):
                    path = os.path.join(folder, name)
                    key = os.path.relpath(path, given).replace(os.sep, "/")
                    if len(paths) > 1:
                        key = os.path.basename(given) + "/" + key
                    found.append((key, path))
    found = [(k, p) for k, p in found if only.lower() in k.lower()]
    return sorted(found, key=lambda kp: kp[0].lower())


def safe_name(key):
    return re.sub(r"[^A-Za-z0-9_.-]+", "_", key[:-4] if key.lower().endswith(".rpt") else key)


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


# ---------- rendering ----------

def worker_request(request, timeout):
    """One request over the worker's JSON-lines protocol: the response, or an error string."""
    try:
        proc = subprocess.run([WORKER], input=json.dumps(request) + "\n", capture_output=True,
                              text=True, timeout=timeout, cwd=os.path.dirname(WORKER))
    except subprocess.TimeoutExpired:
        return "timeout"
    lines = proc.stdout.strip().splitlines()
    if not lines:
        return f"exit {proc.returncode}"
    try:
        return json.loads(lines[-1])
    except ValueError:
        return "bad response"


def render_crystal(path, pdf, timeout):
    """Exports with the saved data. When Crystal insists on parameters, retries with the
    values the report stores."""
    if os.path.exists(pdf):
        os.remove(pdf)
    request = {"Id": "1", "Op": "export", "ReportPath": path, "OutputPath": pdf, "Format": "pdf"}
    response = worker_request(request, timeout)
    if isinstance(response, dict) and not response.get("Ok") and (response.get("Error") or {}).get("Code") == "missing_parameters":
        info = worker_request({"Id": "0", "Op": "info", "ReportPath": path}, timeout)
        values = {}
        if isinstance(info, dict) and info.get("Ok"):
            for parameter in (info.get("Info") or {}).get("Parameters") or []:
                stored = parameter.get("CurrentValues") or parameter.get("DefaultValues") or []
                if stored and parameter.get("InUse", True):
                    items = [v.get("Value") for v in stored]
                    values[parameter["Key"]] = items[0] if len(items) == 1 else items
        response = worker_request(dict(request, Parameters=values), timeout)
    if isinstance(response, str):
        return response
    if not response.get("Ok"):
        error = response.get("Error") or {}
        return error.get("Code") or "error"
    return "ok" if os.path.exists(pdf) else "no output"


def render_native(path, pdf, timeout, print_time=None):
    """Renders with rpt-inspect. print_time (seconds since the epoch) is the moment Print Date
    and Print Time show, so a cached Crystal PDF from another day still compares."""
    if os.path.exists(pdf):
        os.remove(pdf)
    env = dict(os.environ)
    if print_time is not None:
        env["RPT_PRINT_TIME"] = time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime(print_time))
    try:
        proc = subprocess.run(["dotnet", INSPECTOR, path, "--pdf", pdf, "saved"],
                              capture_output=True, text=True, timeout=timeout, env=env)
    except subprocess.TimeoutExpired:
        return "timeout"
    if proc.returncode == 0 and os.path.exists(pdf):
        return "ok"
    message = (proc.stderr.strip() or proc.stdout.strip()).splitlines()
    return ("failed: " + message[0][:160]) if message else "failed"


# ---------- comparing ----------

def words(page):
    """(text, x, y) of every word, dates written M/D/YYYY turned into YYYY-MM-DD so that
    a date format choice does not hide real differences."""
    result = []
    for x0, y0, _, _, text, *_ in page.get_text("words"):
        text = DATE.sub(lambda m: f"{m.group(3)}-{int(m.group(1)):02d}-{int(m.group(2)):02d}", text)
        result.append((text, x0, y0))
    return result


def match_page(expected, actual, tolerance):
    """Pairs words with the same text, nearest first: in place (within tolerance), moved,
    missing (Crystal only) and extra (native only)."""
    pool = {}
    for item in actual:
        pool.setdefault(item[0], []).append(item)
    in_place, moved, missing = 0, [], []
    for text, x, y in expected:
        candidates = pool.get(text)
        if not candidates:
            missing.append((text, x, y))
            continue
        best = min(candidates, key=lambda a: abs(a[1] - x) + abs(a[2] - y))
        candidates.remove(best)
        if abs(best[1] - x) <= tolerance and abs(best[2] - y) <= tolerance:
            in_place += 1
        else:
            moved.append((text, x, y, best[1], best[2]))
    extra = [item for items in pool.values() for item in items]
    return in_place, moved, missing, extra


def compare(native_pdf, crystal_pdf, tolerance):
    ours, theirs = fitz.open(native_pdf), fitz.open(crystal_pdf)
    total = {"in_place": 0, "moved": 0, "missing": 0, "extra": 0}
    strict_pages = 0
    moved_examples, all_missing, all_extra = [], Counter(), Counter()
    placeholders = 0
    for number in range(max(ours.page_count, theirs.page_count)):
        expected = words(theirs[number]) if number < theirs.page_count else []
        actual = words(ours[number]) if number < ours.page_count else []
        placeholders += sum(1 for w in actual if w[0].startswith("[") and w[0].endswith("]"))
        in_place, moved, missing, extra = match_page(expected, actual, tolerance)
        total["in_place"] += in_place
        total["moved"] += len(moved)
        total["missing"] += len(missing)
        total["extra"] += len(extra)
        if expected and not moved and not missing and not extra:
            strict_pages += 1
        for text, x, y, ax, ay in moved[:3]:
            if len(moved_examples) < 8:
                moved_examples.append(f"p{number + 1} {text!r}: Crystal ({x:.0f},{y:.0f}), native ({ax:.0f},{ay:.0f})")
        all_missing.update(w[0] for w in missing)
        all_extra.update(w[0] for w in extra)

    # Words that are only missing on one page and extra on another moved between pages:
    # they count as moved, not as both missing and extra.
    shifted = all_missing & all_extra
    across = sum(shifted.values())
    total["moved"] += across
    total["missing"] -= across
    total["extra"] -= across
    all_missing -= shifted
    all_extra -= shifted

    crystal_words = total["in_place"] + total["moved"] + total["missing"]
    matched = total["in_place"] + total["moved"]
    considered = matched + total["missing"] + total["extra"]
    return {
        "pages_crystal": theirs.page_count,
        "pages_native": ours.page_count,
        "words_crystal": crystal_words,
        **total,
        "moved_across_pages": across,
        "text_score": round(100.0 * matched / considered, 2) if considered else 100.0,
        "position_score": round(100.0 * total["in_place"] / crystal_words, 2) if crystal_words else 100.0,
        "strict_pages": strict_pages,
        "placeholders": placeholders,
        "top_missing": [f"{t!r} x{n}" if n > 1 else repr(t) for t, n in all_missing.most_common(8)],
        "top_extra": [f"{t!r} x{n}" if n > 1 else repr(t) for t, n in all_extra.most_common(8)],
        "moved_examples": moved_examples,
    }


def status_of(result):
    if result["crystal"] in NO_REFERENCE:
        return "no reference"
    if result["crystal"] != "ok":
        return "crystal failed"
    if result["native"] != "ok":
        return "native failed"
    if result["pages_crystal"] == result["pages_native"] and result["text_score"] >= 99.0:
        return "match"
    return "close" if result["text_score"] >= 90.0 else "differs"


# ---------- one report ----------

def check(key, path, out, args):
    name = safe_name(key)
    crystal_pdf = os.path.join(out, "crystal", name + ".pdf")
    crystal_meta = os.path.join(out, "crystal", name + ".json")
    native_pdf = os.path.join(out, "native", name + ".pdf")
    digest = sha256(path)

    meta = None
    if not args.refresh_crystal and os.path.exists(crystal_meta):
        with open(crystal_meta, encoding="utf-8") as stream:
            meta = json.load(stream)
        if meta.get("sha256") != digest or (meta.get("status") == "ok" and not os.path.exists(crystal_pdf)):
            meta = None
    if meta is None:
        started = time.time()
        status = render_crystal(path, crystal_pdf, args.timeout)
        meta = {"sha256": digest, "status": status, "seconds": round(time.time() - started, 1)}
        with open(crystal_meta, "w", encoding="utf-8") as stream:
            json.dump(meta, stream)

    started = time.time()
    exported = os.path.getmtime(crystal_pdf) if os.path.exists(crystal_pdf) else None
    native = render_native(path, native_pdf, args.timeout, exported)
    result = {"report": key, "crystal": meta["status"], "native": native,
              "native_seconds": round(time.time() - started, 1)}
    if meta["status"] == "ok" and native == "ok":
        try:
            result.update(compare(native_pdf, crystal_pdf, args.tolerance))
        except Exception as error:  # a PDF PyMuPDF cannot read
            result["native"] = f"unreadable PDF: {error}"
    result["status"] = status_of(result)
    return result


# ---------- output ----------

def regressions(results, baseline):
    """What got worse and what got better than the baseline, report by report."""
    worse, better = [], []
    for key, now in results.items():
        before = baseline.get(key)
        if before is None:
            continue
        notes_worse, notes_better = [], []
        if RANK[now["status"]] > RANK[before["status"]]:
            notes_worse.append(f"{before['status']} -> {now['status']}")
        elif RANK[now["status"]] < RANK[before["status"]]:
            notes_better.append(f"{before['status']} -> {now['status']}")
        if "text_score" in now and "text_score" in before:
            delta = now["text_score"] - before["text_score"]
            if delta <= -0.5:
                notes_worse.append(f"text {before['text_score']:.1f}% -> {now['text_score']:.1f}%")
            elif delta >= 0.5:
                notes_better.append(f"text {before['text_score']:.1f}% -> {now['text_score']:.1f}%")
            pages_before = before["pages_crystal"] == before["pages_native"]
            pages_now = now["pages_crystal"] == now["pages_native"]
            if pages_before and not pages_now:
                notes_worse.append(f"pages {now['pages_native']} instead of {now['pages_crystal']}")
            elif pages_now and not pages_before:
                notes_better.append("page count now matches")
            if now["strict_pages"] < before["strict_pages"]:
                notes_worse.append(f"exact pages {before['strict_pages']} -> {now['strict_pages']}")
            elif now["strict_pages"] > before["strict_pages"]:
                notes_better.append(f"exact pages {before['strict_pages']} -> {now['strict_pages']}")
        if notes_worse:
            worse.append((key, "; ".join(notes_worse)))
        if notes_better:
            better.append((key, "; ".join(notes_better)))
    return worse, better


def write_markdown(path, results, args, worse, better, has_baseline):
    ordered = sorted(results.values(), key=lambda r: (RANK[r["status"]] * -1, r.get("text_score", -1), r["report"].lower()))
    counts = Counter(r["status"] for r in results.values())
    scored = [r for r in results.values() if "text_score" in r]
    lines = [
        "# Parity with Crystal",
        "",
        f"{datetime.datetime.now():%Y-%m-%d %H:%M}, {len(results)} reports, position tolerance {args.tolerance} pt.",
        "",
        "| Status | Reports |",
        "| --- | ---: |",
    ]
    for status in sorted(RANK, key=RANK.get):
        lines.append(f"| {status} | {counts.get(status, 0)} |")
    if scored:
        pages = sum(r["pages_crystal"] for r in scored)
        strict = sum(r["strict_pages"] for r in scored)
        lines += [
            "",
            f"Average text score {sum(r['text_score'] for r in scored) / len(scored):.1f}%, "
            f"words in place {sum(r['position_score'] for r in scored) / len(scored):.1f}%, "
            f"pages where every word matches {strict} of {pages} ({100.0 * strict / pages if pages else 0:.1f}%).",
        ]
    if has_baseline:
        lines += ["", "## Against the baseline", ""]
        lines += [f"- **worse** {k}: {n}" for k, n in worse] or ["- nothing got worse"]
        lines += [f"- better {k}: {n}" for k, n in better]

    lines += [
        "",
        "## Reports",
        "",
        "Text score: share of words found on both sides. In place: share of Crystal's words at the same position. "
        "Missing: in Crystal only. Extra: in the native PDF only. Placeholders: `[field]` text the native renderer could not fill.",
        "",
        "| Report | Status | Pages (Crystal / native) | Text | In place | Missing | Extra | Placeholders |",
        "| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |",
    ]
    for r in ordered:
        if "text_score" in r:
            lines.append(
                f"| {r['report']} | {r['status']} | {r['pages_crystal']} / {r['pages_native']} | {r['text_score']:.1f}% | "
                f"{r['position_score']:.1f}% | {r['missing']} | {r['extra']} | {r['placeholders']} |")
        else:
            reason = r["crystal"] if r["crystal"] != "ok" else r["native"]
            lines.append(f"| {r['report']} | {r['status']} | | | | | | {reason.replace('|', '/')} |")

    details = [r for r in ordered if r["status"] in ("close", "differs") or r.get("placeholders")]
    if details:
        lines += ["", "## Differences", ""]
    for r in details:
        lines += [f"### {r['report']}", ""]
        if r["pages_crystal"] != r["pages_native"]:
            lines.append(f"- Pages: Crystal {r['pages_crystal']}, native {r['pages_native']}")
        if r["top_missing"]:
            lines.append("- Missing: " + ", ".join(r["top_missing"]))
        if r["top_extra"]:
            lines.append("- Extra: " + ", ".join(r["top_extra"]))
        if r["moved_examples"]:
            lines.append("- Moved: " + "; ".join(r["moved_examples"][:4]))
        lines.append("")
    with open(path, "w", encoding="utf-8") as stream:
        stream.write("\n".join(lines) + "\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("reports", nargs="+", help="folders (searched recursively) or .rpt files")
    parser.add_argument("--out", default=os.path.join(ROOT, ".parity"), help="where PDFs and results go (default .parity)")
    parser.add_argument("--only", default="", help="only reports whose path contains this text")
    parser.add_argument("--jobs", type=int, default=4, help="reports rendered at the same time")
    parser.add_argument("--tolerance", type=float, default=1.0, help="points a word may be off and still be in place")
    parser.add_argument("--timeout", type=int, default=600, help="seconds one render may take")
    parser.add_argument("--refresh-crystal", action="store_true", help="export Crystal's PDFs again even if cached")
    parser.add_argument("--accept", action="store_true", help="save this run as the baseline")
    parser.add_argument("--no-build", action="store_true", help="do not build rpt-inspect first")
    args = parser.parse_args()

    if not os.path.exists(WORKER):
        sys.exit(f"RptWorker.exe not found at {WORKER}: build src/WebReportViewer.Worker first.")
    if not args.no_build:
        build = subprocess.run(["dotnet", "build", INSPECTOR_PROJECT, "-v", "q", "-nologo"], capture_output=True, text=True)
        if build.returncode != 0:
            sys.exit("Building rpt-inspect failed:\n" + build.stdout[-2000:])

    reports = find_reports(args.reports, args.only)
    if not reports:
        sys.exit("No .rpt files found.")
    out = os.path.abspath(args.out)
    for folder in ("crystal", "native"):
        os.makedirs(os.path.join(out, folder), exist_ok=True)

    results = {}
    started = time.time()
    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, args.jobs)) as pool:
        futures = {pool.submit(check, key, path, out, args): key for key, path in reports}
        for done, future in enumerate(concurrent.futures.as_completed(futures), 1):
            r = future.result()
            results[r["report"]] = r
            score = f"{r['text_score']:5.1f}%" if "text_score" in r else "    - "
            pages = f"{r['pages_crystal']}/{r['pages_native']}" if "pages_crystal" in r else ""
            print(f"[{done:3}/{len(reports)}] {r['status']:14} {score} {pages:>9}  {r['report']}", flush=True)

    baseline_path = os.path.join(out, "baseline.json")
    baseline = {}
    if os.path.exists(baseline_path):
        with open(baseline_path, encoding="utf-8") as stream:
            baseline = json.load(stream).get("reports", {})
    worse, better = regressions(results, baseline)

    document = {"generated": datetime.datetime.now().isoformat(timespec="seconds"), "tolerance": args.tolerance, "reports": results}
    with open(os.path.join(out, "results.json"), "w", encoding="utf-8") as stream:
        json.dump(document, stream, indent=1)
    write_markdown(os.path.join(out, "parity.md"), results, args, worse, better, bool(baseline))

    counts = Counter(r["status"] for r in results.values())
    print(f"\n{len(results)} reports in {time.time() - started:.0f} s: " +
          ", ".join(f"{counts[s]} {s}" for s in sorted(RANK, key=RANK.get) if counts.get(s)))
    if baseline:
        for key, note in worse:
            print(f"  WORSE   {key}: {note}")
        for key, note in better:
            print(f"  better  {key}: {note}")
        if not worse:
            print("  nothing got worse than the baseline")
    print(f"Report: {os.path.join(out, 'parity.md')}")

    if args.accept:
        # Merge, so a run with --only updates just those reports in the baseline.
        merged = dict(baseline)
        merged.update(results)
        with open(baseline_path, "w", encoding="utf-8") as stream:
            json.dump({"generated": document["generated"], "tolerance": args.tolerance, "reports": merged}, stream, indent=1)
        print(f"Saved as the baseline: {baseline_path}")
    return 1 if worse else 0


if __name__ == "__main__":
    sys.exit(main())
