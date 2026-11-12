# Hand-supplied test files

Put these files in this folder **with exactly these names**. They are
gitignored: third-party PDFs of unknown licence never go into git. Tests that
need a missing file **skip** with a message naming the file.

| File name | What | Why it cannot be generated |
|---|---|---|
| `adobe_aps.pdf` | A real Adobe rights-managed (LiveCycle / Adobe Experience Manager Document Security, `/Filter /Adobe.APS`) PDF | Needs an Adobe DRM server. The corpus only has `synthetic_adobe_aps.pdf` (filter name patched in), which proves detection, not real-world behaviour |
| `pubsec_real.pdf` | A certificate-encrypted PDF made by Acrobat (`/Filter /Adobe.PubSec`) | The generated `enc_pubsec.pdf` comes from pyHanko; a real Acrobat one checks we report the same thing |
| `xfa_dynamic.pdf` | A real dynamic XFA form (e.g. an old government form made in LiveCycle Designer) | The generated XFA files are minimal synthetic packets, enough for `formType()` detection, not real XFA layout or scripting |
| `scanned.pdf` | A real scanned PDF (image-only pages, ideally JBIG2 or CCITT compressed, from a real scanner) | Real scanner output uses image codecs and quirks we cannot reproduce faithfully |
| `form_*.pdf` | A few real fillable forms you actually use (tax, bank, medical) | Real-world AcroForms have quirks (missing appearances, odd fonts, calculation order) |

Optional: add `passwords.json` here in the same format as
`testpdfs/generated/passwords.json` for any password-protected manual files:

```json
{ "some_file.pdf": { "user": "secret", "owner": null } }
```

All manual files are also picked up by `readerdeck-poc open` and `q1`.
