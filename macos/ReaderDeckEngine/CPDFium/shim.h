// Public PDFium headers. The plain and V8 packages ship identical headers;
// XFA-only entry points (FPDF_LoadXFA) are resolved with dlsym at runtime so
// one Swift source tree works with both dylibs.
#include "../../ThirdParty/pdfium-plain/include/fpdfview.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_formfill.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_annot.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_save.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_doc.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_signature.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_text.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_edit.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_ppo.h"
#include "../../ThirdParty/pdfium-plain/include/fpdf_fwlevent.h"
