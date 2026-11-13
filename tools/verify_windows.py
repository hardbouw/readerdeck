#!/usr/bin/env python3
"""Host-side verification of the Windows PoC outputs (windows/.poc-out/<variant>/),
with parsers other than PDFium. Same questions as verify_android.py, but
with libraries from tools/.venv instead of CLI tools (Windows has no
qpdf/poppler/mupdf by default):

  Q2  libqpdf (pikepdf) syntax check; every filled value is in the field's
      /V AND drawn in its widget appearance stream (what other viewers show)
  Q3  original bytes are a prefix; pyHanko validation of pruned vs
      unpruned incremental and full rewrite
  Q4  libqpdf encryption parameters (R, P, stream/string methods) and
      "requires password" match the source file
  VARIANT  is the AFNumber_Format output in the saved appearance stream?

usage: verify_windows.py POC_DIR CORPUS_DIR
Prints greppable lines and '<TAG> RESULT: PASS|FAIL|PARTIAL'.
"""
from __future__ import annotations

import json
import subprocess
import sys
from pathlib import Path

import pikepdf

ROOT = Path(__file__).resolve().parent.parent
PY = Path(sys.executable)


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


def syntax_problems(pdf: pikepdf.Pdf) -> list[str]:
    check = getattr(pdf, "check_pdf_syntax", None) or pdf.check
    return [str(p) for p in check()]


def appearance_text(widget) -> bytes:
    ap = widget.get("/AP")
    if ap is None or "/N" not in ap:
        return b""
    n = ap.N
    streams = [n] if isinstance(n, pikepdf.Stream) else [v for v in n.values() if isinstance(v, pikepdf.Stream)]
    out = b""
    for s in streams:
        try:
            out += s.read_bytes()
        except Exception:  # noqa: BLE001
            pass
    return out


EXPECT = {"name": "Jane Doe", "notes": "Line two", "size": "medium", "country": "Japan",
          "colours": "Blue", "date": "2026-11-12", "agree": None}


def q2(poc: Path) -> str:
    r = Report("Q2")
    for label in ["full", "incremental"]:
        path = poc / f"q2_filled_{label}.pdf"
        with pikepdf.open(path) as pdf:
            problems = syntax_problems(pdf)
            r.log(f"{label}: libqpdf syntax check problems={len(problems)}")
            if problems:
                r.fail(f"{label}: {problems[:3]}")
            fields = {}
            for f in pdf.Root.AcroForm.Fields:
                fields[str(f.get("/T", ""))] = f
            shown = []
            for name, want in EXPECT.items():
                f = fields.get(name)
                if f is None:
                    r.fail(f"{label}: field {name} missing"); continue
                v = f.get("/V")
                if name == "agree":
                    ok_v = v is not None and str(v) not in ("/Off", "")
                    kids = f.get("/Kids") or [f]
                    ok_ap = any(str(k.get("/AS", "/Off")) != "/Off" for k in kids)
                else:
                    vs = [str(x) for x in v] if isinstance(v, pikepdf.Array) else [str(v)] if v is not None else []
                    ok_v = any(want in x for x in vs)
                    kids = f.get("/Kids") or [f]
                    if name == "size":  # radio: the chosen widget's state is ON
                        ok_ap = any(str(k.get("/AS", "/Off")) == "/medium" for k in kids)
                    else:
                        ok_ap = any(want.encode("latin-1") in appearance_text(k) for k in kids)
                if ok_v and ok_ap:
                    shown.append(name)
                else:
                    r.log(f"{label}: {name} value_ok={ok_v} appearance_ok={ok_ap}")
            r.log(f"{label}: values stored and drawn in appearances {len(shown)}/{len(EXPECT)}")
            if len(shown) != len(EXPECT):
                r.fail(f"{label}: missing {set(EXPECT) - set(shown)}")
    return r.done()


def validate(path: Path, root: Path) -> dict:
    out = subprocess.run([str(PY), "-I", str(ROOT / "tools" / "validate_signature.py"), str(path), str(root)],
                         capture_output=True, text=True).stdout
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
    with pikepdf.open(path, password=pw or "") as pdf:
        e = pdf.encryption
        return (e.R, e.P, str(e.stream_method), str(e.string_method), e.bits)


def requires_password(path: Path) -> bool:
    try:
        pikepdf.open(path).close()
        return False
    except pikepdf.PasswordError:
        return True


def q4(poc: Path, corpus: Path) -> str:
    r = Report("Q4")
    pws = json.loads((corpus / "passwords.json").read_text())
    for out in sorted(poc.glob("q4_*.pdf")):
        name = out.name.split("_", 2)[2]
        src = corpus / name
        pw = pws[name]["user"] or pws[name]["owner"]
        a, b = enc(src, pw), enc(out, pw)
        ra, rb = requires_password(src), requires_password(out)
        ok = a == b and ra == rb
        r.log(f"{out.name}: before={a} after={b} requires_password {ra}->{rb} => {'OK' if ok else 'FAIL'}")
        if not ok:
            r.fail(out.name)
    return r.done()


def variant(poc: Path) -> None:
    """JS format script evidence (macOS V8: formatted; Android V8: raw)."""
    r = Report("VARIANT")
    f = poc / "variant_form_js.pdf"
    if not f.exists():
        r.log("variant_form_js.pdf missing"); return
    formatted = False
    with pikepdf.open(f) as pdf:
        for obj in pdf.objects:
            if isinstance(obj, pikepdf.Stream):
                try:
                    if b"R 1,234.50" in obj.read_bytes():
                        formatted = True
                except Exception:  # noqa: BLE001
                    pass
    r.log(f"js_format(amount=1234.5) appearance={'R 1,234.50 (format script ran)' if formatted else 'raw 1234.5 (format script had no effect)'}")


def main() -> int:
    poc, corpus = Path(sys.argv[1]), Path(sys.argv[2])
    results = {"Q2": q2(poc), "Q3": q3(poc, corpus), "Q4": q4(poc, corpus)}
    variant(poc)
    print("SUMMARY host-verified " + " ".join(f"{k}={v}" for k, v in results.items()))
    return 1 if "FAIL" in results.values() else 0


if __name__ == "__main__":
    sys.exit(main())
