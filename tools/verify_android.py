#!/usr/bin/env python3
"""Host-side verification of Android PoC outputs (pulled by
android/scripts/run-poc.sh). Same checks as the macOS readerdeck-poc:

  Q1  PDFium PNGs vs poppler and mupdf at the same size (4x4 block diff,
      'visible' only if it differs from BOTH references)
  Q2  qpdf --check; values visible in pdftoppm and mutool renders
  Q3  original bytes are a prefix; pyHanko validation of pruned vs
      unpruned incremental and full rewrite
  Q4  qpdf --show-encryption / --requires-password match the source

usage: verify_android.py POC_DIR CORPUS_DIR
Prints greppable lines and '<TAG> RESULT: PASS|FAIL|PARTIAL'.
"""
from __future__ import annotations

import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

import pikepdf
from PIL import Image, ImageChops, ImageStat

ROOT = Path(__file__).resolve().parent.parent
PY = ROOT / "tools/.venv/bin/python"


def run(cmd: list[str]) -> subprocess.CompletedProcess:
    return subprocess.run(cmd, capture_output=True, text=True)


def blocks_pct(a: Image.Image, b: Image.Image) -> float:
    """% of 4x4 blocks whose mean colour differs by > 24 (ignores AA noise)."""
    w, h = a.size
    sa = a.resize((w // 4, h // 4), Image.BOX)
    sb = b.resize((w // 4, h // 4), Image.BOX)
    diff = ImageChops.difference(sa, sb).convert("L")
    hist = diff.histogram()
    return 100.0 * sum(hist[25:]) / max(1, sum(hist))


class Report:
    def __init__(self, tag: str):
        self.tag, self.verdict = tag, "PASS"

    def log(self, s: str):
        print(f"{self.tag} {s}")

    def fail(self, s: str):
        self.log("FAIL: " + s); self.verdict = "FAIL"

    def partial(self, s: str):
        self.log("PARTIAL: " + s)
        if self.verdict == "PASS":
            self.verdict = "PARTIAL"

    def done(self):
        print(f"{self.tag} RESULT: {self.verdict}")
        return self.verdict


def q1(poc: Path, corpus: Path, tmp: Path) -> str:
    r = Report("Q1")
    pngs = sorted((poc / "q1").glob("*.pdfium.png"))
    visible = []
    passwords = json.loads((corpus / "passwords.json").read_text())
    for png in pngs:
        name, page = png.name.split(".pdf-p")
        page = int(page.split(".")[0])
        pdf = corpus / f"{name}.pdf"
        img = Image.open(png).convert("RGB")
        w, h = img.size
        pw = (passwords.get(pdf.name) or {}).get("user") or None
        args = ["pdftoppm", "-f", str(page), "-l", str(page), "-scale-to-x", str(w), "-scale-to-y", str(h), "-png", "-singlefile"]
        if pw:
            args += ["-upw", pw]
        run(args + [str(pdf), str(tmp / "pop")])
        margs = ["mutool", "draw", "-q", "-w", str(w), "-h", str(h), "-o", str(tmp / "mu.png")]
        if pw:
            margs += ["-p", pw]
        run(margs + [str(pdf), str(page)])
        try:
            dp = blocks_pct(img, Image.open(tmp / "pop.png").convert("RGB"))
            dm = blocks_pct(img, Image.open(tmp / "mu.png").convert("RGB")) if shutil.which("mutool") else None
        except Exception as e:  # noqa: BLE001
            r.fail(f"{png.name}: reference render failed: {e}"); continue
        vis = dp > 1.0 and (dm is None or dm > 1.0)
        if vis:
            visible.append(png.name)
        r.log(f"file={pdf.name} page={page} size={w}x{h} vs_poppler_blocks={dp:.2f}% vs_mupdf_blocks={dm if dm is None else round(dm, 2)}% visible_diff={'YES' if vis else 'no'}")
    r.log(f"compared={len(pngs)} visibly_differing={len(visible)}")
    if not pngs:
        r.fail("no renders pulled")
    if visible:
        r.partial("visibly differs: " + ", ".join(visible))
    return r.done()


FILLS = ["name", "notes", "agree", "size", "country", "colours", "date"]


def q2(poc: Path, corpus: Path, tmp: Path) -> str:
    r = Report("Q2")
    src = corpus / "form_all_types.pdf"
    with pikepdf.open(src) as pdf:
        page = pdf.pages[0]
        H = float(page.mediabox[3])
        rects = {}
        for a in page.Annots:
            t = str(a.get("/T", a.get("/Parent", {}).get("/T", "")))
            if t == "size" or str(a.get("/Parent", {}).get("/T", "")) == "size":
                ap = a.get("/AP", {}).get("/N", {})
                if "/medium" in ap:
                    rects["size"] = [float(x) for x in a.Rect]
                continue
            rects.setdefault(t, [float(x) for x in a.Rect])
    for label in ["full", "incremental"]:
        out = poc / f"q2_filled_{label}.pdf"
        c = run(["qpdf", "--check", str(out)])
        r.log(f"{label}: qpdf --check exit {c.returncode}")
        if c.returncode != 0:
            r.fail(f"qpdf --check {label}: {c.stdout[-200:]}")
        for tool in ["pdftoppm", "mutool"]:
            if not shutil.which(tool):
                r.partial(f"{tool} missing"); continue
            imgs = []
            for i, pdf in enumerate([src, out]):
                p = tmp / f"{tool}{i}.png"
                if tool == "pdftoppm":
                    run(["pdftoppm", "-f", "1", "-l", "1", "-r", "144", "-png", "-singlefile", str(pdf), str(p.with_suffix(""))])
                else:
                    run(["mutool", "draw", "-q", "-r", "144", "-o", str(p), str(pdf), "1"])
                imgs.append(Image.open(p).convert("RGB"))
            s = 2.0
            shown = []
            for f in FILLS:
                x0, y0, x1, y1 = rects[f]
                box = (int(x0 * s), int((H - y1) * s), int(x1 * s), int((H - y0) * s))
                d = ImageChops.difference(imgs[0].crop(box), imgs[1].crop(box)).convert("L")
                if sum(d.histogram()[65:]) > 0.005 * d.size[0] * d.size[1]:
                    shown.append(f)
            r.log(f"{label}: {tool} values visible {len(shown)}/{len(FILLS)}")
            if len(shown) != len(FILLS):
                r.fail(f"{label}: {tool} missing {set(FILLS) - set(shown)}")
    return r.done()


def validate(path: Path, root: Path) -> dict:
    out = run([str(PY), "-I", str(ROOT / "tools/validate_signature.py"), str(path), str(root)]).stdout
    line = [l for l in out.splitlines() if l.startswith("{")]
    sigs = json.loads(line[-1]).get("signatures", []) if line else []
    return sigs[0] if sigs else {}


def q3(poc: Path, corpus: Path) -> str:
    r = Report("Q3")
    orig = (corpus / "signed.pdf").read_bytes()
    root = corpus / "signer.cert.pem"
    for name in ["q3_incremental.pdf", "q3_incremental_unpruned.pdf", "q3_full_rewrite.pdf"]:
        data = (poc / name).read_bytes()
        prefix = data[: len(orig)] == orig
        v = validate(poc / name, root)
        r.log(f"{name}: size {len(orig)} -> {len(data)} prefix={prefix} intact={v.get('intact')} valid={v.get('valid')} "
              f"level={v.get('modification_level')} docmdp_ok={v.get('docmdp_ok')} bottom_line={v.get('bottom_line')}")
        if name == "q3_incremental.pdf" and not (prefix and v.get("bottom_line")):
            r.fail("pruned incremental save does not keep the signature fully valid")
        if name == "q3_full_rewrite.pdf" and v.get("intact"):
            r.partial("full rewrite did not break the signature")
    return r.done()


def enc(path: Path, pw: str | None) -> tuple:
    args = ["qpdf", "--show-encryption", str(path)]
    if pw:
        args.insert(1, f"--password={pw}")
    out = run(args).stdout
    keys = ("R = ", "P = ", "stream encryption method:", "string encryption method:")
    return tuple(next((l[len(k):].strip() for l in out.splitlines() if l.startswith(k)), "?") for k in keys)


def q4(poc: Path, corpus: Path) -> str:
    r = Report("Q4")
    pws = json.loads((corpus / "passwords.json").read_text())
    for out in sorted(poc.glob("q4_*.pdf")):
        name = out.name.split("_", 2)[2]
        src = corpus / name
        pw = pws[name]["user"] or pws[name]["owner"]
        a, b = enc(src, pw), enc(out, pw)
        ra = run(["qpdf", "--requires-password", str(src)]).returncode
        rb = run(["qpdf", "--requires-password", str(out)]).returncode
        ok = a == b and ra == rb
        r.log(f"{out.name}: before={a} after={b} requires_password {ra}->{rb} => {'OK' if ok else 'FAIL'}")
        if not ok:
            r.fail(out.name)
    return r.done()


def variant(poc: Path) -> str:
    """JS format script evidence: is the AFNumber_Format output in the saved
    appearance stream? (macOS V8: yes; see report for Android)."""
    r = Report("VARIANT")
    f = poc / "variant_form_js.pdf"
    if not f.exists():
        r.log("variant_form_js.pdf missing"); return r.done()
    qdf = subprocess.run(["qpdf", "--qdf", "--object-streams=disable", str(f), "-"], capture_output=True).stdout
    formatted = b"R 1,234.50" in qdf
    r.log(f"js_format(amount=1234.5) appearance={'R 1,234.50 (format script ran)' if formatted else 'raw 1234.5 (format script had no effect)'}")
    return r.done()


def main() -> int:
    poc, corpus = Path(sys.argv[1]), Path(sys.argv[2])
    with tempfile.TemporaryDirectory() as t:
        tmp = Path(t)
        results = {"Q1": q1(poc, corpus, tmp), "Q2": q2(poc, corpus, tmp), "Q3": q3(poc, corpus), "Q4": q4(poc, corpus)}
        variant(poc)
    print("SUMMARY host-verified " + " ".join(f"{k}={v}" for k, v in results.items()))
    return 1 if "FAIL" in results.values() else 0


if __name__ == "__main__":
    sys.exit(main())
