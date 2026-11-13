#!/usr/bin/env python3
"""Generate the ReaderDeck test corpus into testpdfs/generated/.

Run via tools/make_corpus.sh (creates the venv). Existing files are skipped
unless --force is given, so files coming from another machine are kept.
Every file here is generated from scratch; no third-party PDFs.
"""
from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
from pathlib import Path

import pikepdf
from pikepdf import Array, Dictionary, Name, String
from reportlab.lib.colors import Color, black, blue, red
from reportlab.lib.pagesizes import A4
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen import canvas

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "testpdfs" / "generated"
WORK = OUT / "_work"  # intermediate files (keys, unencrypted bases)

USER_PW = "user-pw-123"
OWNER_PW = "owner-pw-456"

FORCE = False
made: list[str] = []
skipped: list[str] = []
failed: list[tuple[str, str]] = []


def target(name: str) -> Path | None:
    p = OUT / name
    if p.exists() and not FORCE:
        skipped.append(name)
        return None
    return p


def run(cmd: list[str]) -> subprocess.CompletedProcess:
    r = subprocess.run(cmd, capture_output=True, text=True)
    # qpdf exits 3 for "succeeded with warnings"
    if r.returncode not in (0, 3):
        raise RuntimeError(f"{' '.join(cmd)} -> {r.returncode}\n{r.stderr}")
    return r


# ---------------------------------------------------------------- content

def draw_content_page(c: canvas.Canvas, n: int, total: int, title: str) -> None:
    w, h = A4
    c.setFont("Helvetica-Bold", 20)
    c.drawString(60, h - 80, title)
    c.setFont("Helvetica", 12)
    c.drawString(60, h - 110, f"Page {n} of {total}")
    c.setFont("Times-Roman", 11)
    y = h - 150
    for i in range(18):
        c.drawString(60, y, f"Line {i + 1}: The quick brown fox jumps over the lazy dog. 0123456789")
        y -= 16
    # vector graphics: filled shapes, strokes, a gradient-ish band
    c.setStrokeColor(blue)
    c.setLineWidth(2)
    c.rect(60, 200, 200, 120, stroke=1, fill=0)
    c.setFillColor(red)
    c.circle(380, 260, 60, stroke=0, fill=1)
    for k in range(20):
        c.setFillColor(Color(k / 20, 0.4, 1 - k / 20))
        c.rect(60 + k * 22, 120, 22, 40, stroke=0, fill=1)
    c.setFillColor(black)
    c.setFont("Courier", 9)
    c.drawString(60, 90, f"ReaderDeck generated corpus / {title} / p{n}")


def make_plain(path: Path, pages: int, title: str) -> None:
    c = canvas.Canvas(str(path), pagesize=A4)
    c.setTitle(title)
    for n in range(1, pages + 1):
        draw_content_page(c, n, pages, title)
        c.showPage()
    c.save()


def make_versions() -> None:
    base = WORK / "plain_base.pdf"
    make_plain(base, 5, "Plain multi-page")
    for ver, extra in [("1.3", {}), ("1.4", {}), ("1.7", {"object_stream_mode": pikepdf.ObjectStreamMode.generate}),
                       ("2.0", {"object_stream_mode": pikepdf.ObjectStreamMode.generate})]:
        p = target(f"plain_v{ver}.pdf")
        if not p:
            continue
        with pikepdf.open(base) as pdf:
            kw = dict(extra)
            if ver in ("1.3", "1.4"):
                kw["object_stream_mode"] = pikepdf.ObjectStreamMode.disable
            pdf.save(p, force_version=ver, **kw)
        made.append(p.name)
    p = target("formless.pdf")
    if p:
        make_plain(p, 2, "Form-less document (text goes on top)")
        made.append(p.name)


def make_outline() -> None:
    p = target("outline.pdf")
    if not p:
        return
    c = canvas.Canvas(str(p), pagesize=A4)
    chapters = ["Introduction", "Methods", "Results", "Discussion"]
    for n, title in enumerate(chapters):
        for k in range(2):
            page_no = n * 2 + k + 1
            draw_content_page(c, page_no, 8, f"{title} ({k + 1})")
            if k == 0:
                c.bookmarkPage(f"ch{n}")
                c.addOutlineEntry(title, f"ch{n}", level=0)
            else:
                c.bookmarkPage(f"ch{n}s")
                c.addOutlineEntry(f"{title} detail", f"ch{n}s", level=1)
            c.showPage()
    c.showOutline()
    c.save()
    made.append(p.name)


def make_large() -> None:
    p = target("large_500p.pdf")
    if p:
        make_plain(p, 500, "Large 500-page document")
        made.append(p.name)


def make_corrupt() -> None:
    src = OUT / "plain_v1.7.pdf"
    p = target("truncated.pdf")
    if p:
        data = src.read_bytes()
        p.write_bytes(data[: int(len(data) * 0.6)])
        made.append(p.name)
    p = target("garbage.pdf")
    if p:
        p.write_bytes(b"%PDF-1.7\n" + bytes((i * 37 + 11) % 256 for i in range(4096)))
        made.append(p.name)


# TrueType fonts with CJK glyphs (reportlab cannot embed CFF/OTF, which rules
# out Noto CJK), as (path, subfont index). Each character is drawn with the
# first font that has it. Arial Unicode (macOS) and WenQuanYi Zen Hei (Linux;
# Fedora: wqy-zenhei-fonts) cover everything on their own; Windows has no such
# font, so YaHei draws Han + kana and Malgun Gothic draws Hangul.
CJK_FONTS = [
    ("/System/Library/Fonts/Supplemental/Arial Unicode.ttf", 0),
    ("/Library/Fonts/Arial Unicode.ttf", 0),
    ("/usr/share/fonts/wqy-zenhei-fonts/wqy-zenhei.ttc", 0),
    ("/usr/share/fonts/wqy-zenhei/wqy-zenhei.ttc", 0),
    ("/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc", 0),
    ("C:/Windows/Fonts/msyh.ttc", 0),
    ("C:/Windows/Fonts/malgun.ttf", 0),
]


def draw_runs(c: canvas.Canvas, fonts: list, x: float, y: float, text: str, size: float) -> list[str]:
    """Draws text in runs of one font each; returns the characters no font has."""
    runs: list[list] = []
    missing = []
    for ch in text:
        name = next((n for n, cmap in fonts if ord(ch) in cmap), None)
        if name is None:
            if not ch.isspace():
                missing.append(ch)
            name = runs[-1][0] if runs else fonts[0][0]
        if runs and runs[-1][0] == name:
            runs[-1][1] += ch
        else:
            runs.append([name, ch])
    for name, run in runs:
        c.setFont(name, size)
        c.drawString(x, y, run)
        x += pdfmetrics.stringWidth(run, name, size)
    return missing


def make_cjk() -> None:
    p = target("cjk_embedded.pdf")
    if not p:
        return
    # The subsets are embedded; the file stays local (gitignored).
    fonts = []
    for i, (path, index) in enumerate(CJK_FONTS):
        if Path(path).exists():
            font = TTFont(f"CJK{i}", path, subfontIndex=index)
            pdfmetrics.registerFont(font)
            fonts.append((f"CJK{i}", font.face.charToGlyph))
    if not fonts:
        failed.append((p.name, "no TrueType CJK font found (macOS: Arial Unicode.ttf; "
                               "Fedora: sudo dnf install wqy-zenhei-fonts; Windows: msyh.ttc + malgun.ttf)"))
        return
    c = canvas.Canvas(str(p), pagesize=A4)
    w, h = A4
    missing = draw_runs(c, fonts, 60, h - 100, "中文测试 日本語のテスト 한국어 테스트", 24)
    lines = ["这是一个嵌入字体的中文文档。", "これは埋め込みフォントの日本語文書です。",
             "이것은 임베디드 글꼴이 있는 한국어 문서입니다.", "Mixed: ReaderDeck 阅读器 リーダー 리더"]
    for i, line in enumerate(lines):
        missing += draw_runs(c, fonts, 60, h - 160 - i * 30, line, 14)
    if missing:
        failed.append((p.name, f"no font has: {''.join(sorted(set(missing)))}"))
        return
    c.save()
    made.append(p.name)


# ---------------------------------------------------------------- forms

def make_acroform(path: Path, with_js: bool) -> None:
    c = canvas.Canvas(str(path), pagesize=A4)
    w, h = A4
    f = c.acroForm
    c.setFont("Helvetica-Bold", 16)
    c.drawString(60, h - 60, "AcroForm test" + (" (JavaScript)" if with_js else ""))
    c.setFont("Helvetica", 11)
    y = h - 110
    def label(t):
        c.drawString(60, y + 6, t)
    label("Name (text)")
    f.textfield(name="name", x=200, y=y, width=250, height=20, borderStyle="inset", forceBorder=True)
    y -= 70
    label("Notes (multi-line)")
    f.textfield(name="notes", x=200, y=y, width=250, height=55, fieldFlags="multiline", forceBorder=True)
    y -= 40
    label("Agree (checkbox)")
    f.checkbox(name="agree", x=200, y=y, size=16, checked=False, buttonStyle="check", forceBorder=True)
    y -= 35
    label("Size (radio)")
    for i, v in enumerate(["small", "medium", "large"]):
        f.radio(name="size", value=v, x=200 + i * 70, y=y, size=16, selected=False, buttonStyle="circle", forceBorder=True)
        c.drawString(220 + i * 70, y + 4, v)
    y -= 40
    label("Country (dropdown)")
    f.choice(name="country", x=200, y=y, width=150, height=20, options=["South Africa", "Netherlands", "Japan"], value="South Africa", forceBorder=True)
    y -= 75
    label("Colours (list)")
    f.listbox(name="colours", x=200, y=y, width=150, height=60, options=["Red", "Green", "Blue", "Yellow"], value=["Red"], forceBorder=True)
    y -= 40
    label("Date (yyyy-mm-dd)")
    f.textfield(name="date", x=200, y=y, width=120, height=20, forceBorder=True)
    if with_js:
        y -= 40
        label("A + B = Total")
        f.textfield(name="a", x=200, y=y, width=60, height=20, forceBorder=True)
        f.textfield(name="b", x=270, y=y, width=60, height=20, forceBorder=True)
        f.textfield(name="total", x=340, y=y, width=80, height=20, forceBorder=True)
        y -= 40
        label("Amount (formatted)")
        f.textfield(name="amount", x=200, y=y, width=120, height=20, forceBorder=True)
    c.save()

    # Post-process with pikepdf: add JS actions reportlab cannot express.
    with pikepdf.open(path, allow_overwriting_input=True) as pdf:
        acro = pdf.Root.AcroForm
        by_name = {str(fl.get("/T")): fl for fl in acro.Fields}
        def js(code: str):
            return pdf.make_indirect(Dictionary(Type=Name.Action, S=Name.JavaScript, JS=String(code)))
        by_name["date"].AA = Dictionary(
            F=js('AFDate_FormatEx("yyyy-mm-dd");'), K=js('AFDate_KeystrokeEx("yyyy-mm-dd");'))
        if with_js:
            for n in ("a", "b"):
                by_name[n].AA = Dictionary(F=js("AFNumber_Format(0, 0, 0, 0, \"\", false);"),
                                           K=js("AFNumber_Keystroke(0, 0, 0, 0, \"\", false);"))
            by_name["total"].AA = Dictionary(C=js('AFSimple_Calculate("SUM", new Array("a", "b"));'))
            by_name["total"].Ff = 1  # read-only
            acro.CO = Array([by_name["total"]])
            by_name["amount"].AA = Dictionary(
                F=js('AFNumber_Format(2, 0, 0, 0, "R ", true);'),
                K=js('AFNumber_Keystroke(2, 0, 0, 0, "R ", true);'))
        pdf.save(path)


def make_forms() -> None:
    p = target("form_all_types.pdf")
    if p:
        make_acroform(p, with_js=False); made.append(p.name)
    p = target("form_js.pdf")
    if p:
        make_acroform(p, with_js=True); made.append(p.name)


def make_xfa(path: Path, full: bool) -> None:
    """Minimal synthetic XFA: enough for formType() detection, not a real
    dynamic form. A real one must be supplied by hand (testpdfs/manual)."""
    base = WORK / "xfa_base.pdf"
    make_acroform(base, with_js=False)
    template = b"""<?xml version="1.0" encoding="UTF-8"?>
<template xmlns="http://www.xfa.org/schema/xfa-template/3.3/">
 <subform name="form1" layout="tb" locale="en_US">
  <pageSet><pageArea name="Page1"><contentArea x="0.25in" y="0.25in" w="8in" h="10.5in"/>
   <medium stock="a4" short="210mm" long="297mm"/></pageArea></pageSet>
  <subform w="8in" h="10in">
   <field name="name" w="3in" h="0.3in"><ui><textEdit/></ui><caption><value><text>Name</text></value></caption></field>
  </subform>
 </subform>
</template>"""
    datasets = b"""<xfa:datasets xmlns:xfa="http://www.xfa.org/schema/xfa-data/1.0/"><xfa:data><form1><name>XFA value</name></form1></xfa:data></xfa:datasets>"""
    with pikepdf.open(base) as pdf:
        pre = pdf.make_stream(b'<xdp:xdp xmlns:xdp="http://ns.adobe.com/xdp/">')
        post = pdf.make_stream(b"</xdp:xdp>")
        pdf.Root.AcroForm.XFA = Array([
            String("xdp:xdp"), pre, String("template"), pdf.make_stream(template),
            String("datasets"), pdf.make_stream(datasets), String("</xdp:xdp>"), post])
        if full:
            pdf.Root.NeedsRendering = True
        pdf.save(path)


def make_xfa_files() -> None:
    p = target("xfa_full_synthetic.pdf")
    if p:
        make_xfa(p, full=True); made.append(p.name)
    p = target("xfa_foreground_synthetic.pdf")
    if p:
        make_xfa(p, full=False); made.append(p.name)


# ---------------------------------------------------------------- encryption

ENCRYPTED = {
    # name: (qpdf key length, extra qpdf args, expected /Filter, V, R, cipher)
    "enc_rc4_40.pdf": ("40", [], {"V": 1, "R": 2, "cipher": "RC4-40"}),
    "enc_rc4_128.pdf": ("128", ["--use-aes=n"], {"V": 2, "R": 3, "cipher": "RC4-128"}),
    "enc_aes_128.pdf": ("128", ["--use-aes=y"], {"V": 4, "R": 4, "cipher": "AES-128"}),
    "enc_aes_256_r5.pdf": ("256", ["--force-R5"], {"V": 5, "R": 5, "cipher": "AES-256"}),
    "enc_aes_256_r6.pdf": ("256", [], {"V": 5, "R": 6, "cipher": "AES-256"}),
}


def make_simple_form(path: Path, title: str) -> None:
    """Small one-field form: the thing we edit in Q3/Q4."""
    c = canvas.Canvas(str(path), pagesize=A4)
    w, h = A4
    c.setFont("Helvetica-Bold", 16)
    c.drawString(60, h - 60, title)
    c.setFont("Helvetica", 11)
    c.drawString(60, h - 106, "Note:")
    c.acroForm.textfield(name="note", x=120, y=h - 112, width=300, height=20, forceBorder=True)
    c.save()


def encrypt(src: Path, dst: Path, user: str, owner: str, bits: str, extra: list[str]) -> None:
    """`qpdf --encrypt`. Without the qpdf CLI (e.g. Windows) the same libqpdf
    is driven through pikepdf with the equivalent settings."""
    if shutil.which("qpdf"):
        # --allow-weak-crypto is a global option (needed for RC4 and R5)
        run(["qpdf", "--allow-weak-crypto", "--encrypt", user, owner, bits, *extra, "--", str(src), str(dst)])
        return
    R = {"40": 2, "128": 4 if "--use-aes=y" in extra else 3, "256": 5 if "--force-R5" in extra else 6}[bits]
    off = {a.split("=")[0].lstrip("-") for a in extra if a.endswith(("=n", "=none"))}
    allow = pikepdf.Permissions(
        accessibility=True, extract="extract" not in off,
        modify_annotation=not off & {"modify", "annotate"}, modify_assembly="modify" not in off,
        modify_form=not off & {"modify", "form"}, modify_other="modify" not in off,
        print_lowres="print" not in off, print_highres="print" not in off)
    with pikepdf.open(src) as pdf:
        # metadata: R2/R3 always encrypt it (the /EncryptMetadata switch is V4+ only)
        pdf.save(dst, encryption=pikepdf.Encryption(user=user, owner=owner, R=R, aes=R >= 4,
                                                    metadata=R >= 4, allow=allow))


def make_encrypted(passwords: dict) -> None:
    base = WORK / "enc_base.pdf"
    make_simple_form(base, "Encrypted test document")
    for name, (bits, extra, info) in ENCRYPTED.items():
        passwords[name] = {"user": USER_PW, "owner": OWNER_PW, "filter": "Standard", **info}
        p = target(name)
        if not p:
            continue
        encrypt(base, p, USER_PW, OWNER_PW, bits, extra)
        made.append(name)
    name = "enc_owner_only.pdf"
    passwords[name] = {"user": "", "owner": OWNER_PW, "filter": "Standard", "V": 5, "R": 6,
                       "cipher": "AES-256", "restrictions": "print=none modify=none"}
    p = target(name)
    if p:
        encrypt(base, p, "", OWNER_PW, "256",
                ["--print=none", "--modify=none", "--extract=n", "--annotate=n", "--form=n"])
        made.append(name)


# ---------------------------------------------------------------- other security handlers

def make_other_security(passwords: dict) -> None:
    """Certificate encryption (Adobe.PubSec) via pyHanko, plus two synthetic
    files whose /Filter name is patched in place (same byte length, so the
    xref stays valid) to exercise the 'unsupported security' reporting path.
    The synthetic ones are NOT real Adobe DRM files."""
    p = target("enc_pubsec.pdf")
    if p:
        key, cert = WORK / "recipient.key.pem", WORK / "recipient.cert.pem"
        if not cert.exists():
            run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "3650",
                 "-keyout", str(key), "-out", str(cert), "-subj", "/CN=ReaderDeck Test Recipient",
                 "-addext", "keyUsage=critical,keyEncipherment,dataEncipherment"])
        from pyhanko.keys import load_cert_from_pemder
        from pyhanko.pdf_utils.reader import PdfFileReader
        from pyhanko.pdf_utils.writer import copy_into_new_writer
        base = WORK / "enc_base.pdf"
        with open(base, "rb") as inf:
            w = copy_into_new_writer(PdfFileReader(inf))
            w.encrypt_pubkey([load_cert_from_pemder(str(cert))])
            with open(p, "wb") as outf:
                w.write(outf)
        made.append(p.name)
    passwords["enc_pubsec.pdf"] = {"user": None, "owner": None, "filter": "Adobe.PubSec",
                                   "note": "certificate-encrypted; key in testpdfs/generated/_work/recipient.key.pem"}
    src = OUT / "enc_aes_128.pdf"
    for name, filt in [("synthetic_adobe_aps.pdf", b"/Filter/Adobe.APS"),
                       ("synthetic_unknown_filter.pdf", b"/Filter /FooBar12")]:
        passwords[name] = {"user": USER_PW, "owner": OWNER_PW, "filter": filt.split(b"/")[-1].decode(),
                           "note": "synthetic: /Filter renamed in an AES-128 file, not a real DRM file"}
        p = target(name)
        if not p:
            continue
        data = src.read_bytes()
        old = b"/Filter /Standard"
        assert len(old) == len(filt) and data.count(old) == 1, "unexpected /Encrypt layout"
        p.write_bytes(data.replace(old, filt))
        made.append(name)


# ---------------------------------------------------------------- signature

def make_signed() -> None:
    p = target("signed.pdf")
    if not p:
        return
    key, cert = WORK / "signer.key.pem", WORK / "signer.cert.pem"
    if not cert.exists():
        run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "3650",
             "-keyout", str(key), "-out", str(cert),
             "-subj", "/CN=ReaderDeck Test Signer/O=ReaderDeck Test",
             "-addext", "keyUsage=critical,digitalSignature,nonRepudiation",
             "-addext", "extendedKeyUsage=emailProtection"])
    # keep the trust root next to the corpus for validation
    shutil.copy(cert, OUT / "signer.cert.pem")
    base = WORK / "sign_base.pdf"
    make_simple_form(base, "Signed test document")
    from pyhanko.sign import signers, fields
    from pyhanko.pdf_utils.incremental_writer import IncrementalPdfFileWriter
    signer = signers.SimpleSigner.load(str(key), str(cert))
    with open(base, "rb") as inf:
        w = IncrementalPdfFileWriter(inf)
        fields.append_signature_field(w, fields.SigFieldSpec("Signature1", box=(60, 600, 260, 660)))
        meta = signers.PdfSignatureMetadata(field_name="Signature1", reason="ReaderDeck test")
        with open(p, "wb") as outf:
            signers.sign_pdf(w, meta, signer=signer, output=outf)
    made.append(p.name)


# ---------------------------------------------------------------- main

def write_manifest() -> None:
    """SHA-256 of each file *as generated*. Entries are only written when a
    file is (re)generated, so a file later saved over (e.g. by the app) is
    detected by the tests instead of producing confusing failures."""
    import hashlib
    mf = OUT / "MANIFEST.sha256"
    entries = {}
    if mf.exists():
        for line in mf.read_text().splitlines():
            h, _, n = line.partition("  ")
            if n:
                entries[n] = h
    for n in made:
        entries[n] = hashlib.sha256((OUT / n).read_bytes()).hexdigest()
    for p in OUT.glob("*.pdf"):
        entries.setdefault(p.name, hashlib.sha256(p.read_bytes()).hexdigest())
    mf.write_text("".join(f"{entries[n]}  {n}\n" for n in sorted(entries)))


def main() -> int:
    global FORCE
    ap = argparse.ArgumentParser()
    ap.add_argument("--force", action="store_true", help="regenerate existing files")
    FORCE = ap.parse_args().force
    OUT.mkdir(parents=True, exist_ok=True)
    WORK.mkdir(parents=True, exist_ok=True)
    passwords: dict = {}
    steps = [make_versions, make_outline, make_large, make_corrupt, make_cjk, make_forms, make_xfa_files,
             lambda: make_encrypted(passwords), lambda: make_other_security(passwords), make_signed]
    for step in steps:
        try:
            step()
        except Exception as e:  # keep going; report at the end
            failed.append((getattr(step, "__name__", "step"), repr(e)))
    write_manifest()
    pw = OUT / "passwords.json"
    pw.write_text(json.dumps(passwords, indent=2, sort_keys=True) + "\n")
    print(f"generated: {len(made)}  skipped(existing): {len(skipped)}  failed: {len(failed)}")
    for n in made:
        print(f"  + {n}")
    for n, why in failed:
        print(f"  ! {n}: {why}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
