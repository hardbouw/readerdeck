import CPDFium
import Dispatch
import Foundation

/// Every PDFium call in ReaderDeck runs on this global actor. Its executor is
/// ONE serial dispatch queue shared by all `PdfEngine` instances, because
/// PDFium keeps process-wide state and is not safe for concurrent use.
@globalActor
public actor PDFiumActor {
    public static let shared = PDFiumActor()
    static let queue = DispatchSerialQueue(label: "readerdeck.pdfium", qos: .userInitiated)
    public nonisolated var unownedExecutor: UnownedSerialExecutor {
        Self.queue.asUnownedSerialExecutor()
    }
}

/// RTLD_DEFAULT ((void *)-2 on Darwin) is a macro Swift cannot import.
nonisolated(unsafe) let rtldDefault = UnsafeMutableRawPointer(bitPattern: -2)

/// Which PDFium build is loaded into this process.
public enum PDFiumVariant: String, Sendable {
    case plain
    case v8  // V8 JavaScript + XFA

    /// Detected from the loaded dylib. Note: the plain build ALSO exports
    /// FPDF_LoadXFA (as a stub), so we key on V8/XFA-only symbols instead.
    public static var current: PDFiumVariant {
        dlsym(rtldDefault, "FPDF_GetRecommendedV8Flags") != nil ? .v8 : .plain
    }

    /// Path of the libpdfium.dylib actually loaded (for reporting).
    public static var loadedLibraryPath: String {
        var info = Dl_info()
        guard let sym = dlsym(rtldDefault, "FPDF_InitLibrary"),
              dladdr(sym, &info) != 0, let name = info.dli_fname else { return "?" }
        return String(cString: name)
    }
}

@PDFiumActor
enum PDFiumLibrary {
    private static var initialized = false

    /// Initialise PDFium once per process. PDFium has no matching re-init
    /// after FPDF_DestroyLibrary, so we never destroy it.
    ///
    /// Note on V8: the pinned bblanchon build (chromium/8138) exports no
    /// `FPDF_InitEmbeddedLibraries`; with `m_pIsolate`/`m_pPlatform` NULL,
    /// FPDF_InitLibraryWithConfig sets up V8 itself (snapshot and ICU are
    /// compiled in: v8_use_external_startup_data=false,
    /// v8_enable_i18n_support=false), so no extra runtime files are needed.
    static func ensureInitialized() {
        dispatchPrecondition(condition: .onQueue(PDFiumActor.queue))
        guard !initialized else { return }
        var config = FPDF_LIBRARY_CONFIG()
        config.version = 2
        config.m_pUserFontPaths = nil
        config.m_pIsolate = nil
        config.m_v8EmbedderSlot = 0
        FPDF_InitLibraryWithConfig(&config)
        initialized = true
    }

    /// FPDF_LoadXFA exists only in XFA builds; resolve it dynamically.
    typealias LoadXFAFn = @convention(c) (FPDF_DOCUMENT?) -> FPDF_BOOL
    static let loadXFA: LoadXFAFn? = {
        guard dlsym(rtldDefault, "FPDF_BStr_Init") != nil,  // XFA build only
              let sym = dlsym(rtldDefault, "FPDF_LoadXFA") else { return nil }
        return unsafeBitCast(sym, to: LoadXFAFn.self)
    }()
}
