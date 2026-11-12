#!/usr/bin/env python3
"""Validate the signatures in a PDF with pyHanko; print one JSON line.

usage: validate_signature.py FILE TRUST_ROOT_PEM
Output keys per signature: field, intact, valid, trusted, coverage,
modification_level, docmdp_ok, bottom_line. No network (no revocation fetch).
"""
import json
import sys

from pyhanko.keys import load_cert_from_pemder
from pyhanko.pdf_utils.reader import PdfFileReader
from pyhanko.sign.validation import validate_pdf_signature
from pyhanko_certvalidator import ValidationContext


def main() -> int:
    path, root = sys.argv[1], sys.argv[2]
    vc = ValidationContext(trust_roots=[load_cert_from_pemder(root)], allow_fetching=False,
                           revocation_mode="soft-fail")
    out = {"file": path, "signatures": []}
    try:
        with open(path, "rb") as f:
            r = PdfFileReader(f, strict=False)
            for sig in r.embedded_signatures:
                try:
                    st = validate_pdf_signature(sig, vc)
                    out["signatures"].append({
                        "field": sig.field_name, "intact": st.intact, "valid": st.valid,
                        "trusted": st.trusted, "coverage": st.coverage.name if st.coverage else None,
                        "modification_level": st.modification_level.name if st.modification_level else None,
                        "docmdp_ok": st.docmdp_ok, "bottom_line": st.bottom_line})
                except Exception as e:  # noqa: BLE001
                    out["signatures"].append({"field": sig.field_name, "error": repr(e)})
    except Exception as e:  # noqa: BLE001
        out["error"] = repr(e)
    print(json.dumps(out))
    return 0


if __name__ == "__main__":
    sys.exit(main())
