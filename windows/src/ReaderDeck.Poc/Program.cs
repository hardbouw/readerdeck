// readerdeck-poc: Phase 0 (open table, Q1..Q4, V8 probe) and Phase 1 engine
// checks on Windows. Same checks and report lines as android PocTests.kt and
// the macOS readerdeck-poc. Every line is tagged (OPEN, Q1..Q4, VARIANT, P1);
// sections end with "<TAG> RESULT: PASS|FAIL". Outputs: windows/.poc-out/<variant>/.
//
//   readerdeck-poc [all|open|q1|q2|q3|q4|variant|p1] [--variant v8|plain]
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ReaderDeck.Engine;
using ReaderDeck.Engine.Native;
using ReaderDeck.Poc;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string variant = "v8", command = "all";
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--variant" && i + 1 < args.Length) variant = args[++i];
    else command = args[i];
}
if (variant is not ("v8" or "plain")) { Console.Error.WriteLine("variant must be v8 or plain"); return 2; }
PdfiumLibrary.Path = Path.Combine(AppContext.BaseDirectory, $"pdfium-{variant}", "pdfium.dll");

var poc = new Poc(variant);
var sections = new (string Name, Func<Task> Run)[]
{
    ("open", poc.OpenTable), ("q1", poc.Q1Render), ("q2", poc.Q2Forms), ("q3", poc.Q3Signature),
    ("q4", poc.Q4Encryption), ("variant", poc.VariantProbe), ("p1", poc.Phase1),
};
var selected = command == "all" ? sections : sections.Where(s => s.Name == command).ToArray();
if (selected.Length == 0) { Console.Error.WriteLine($"unknown command {command}"); return 2; }
foreach (var s in selected) await s.Run();
poc.Log($"SUMMARY variant={variant} " + string.Join(" ", poc.Results.Select(r => $"{r.Key}={r.Value}")));
return poc.Results.Values.All(v => v == "PASS") ? 0 : 1;

namespace ReaderDeck.Poc
{
    internal sealed class CheckFailed(string message) : Exception(message);

    internal sealed class Poc
    {
        public readonly string Variant;
        public readonly string Corpus;
        public readonly string Out;
        public readonly Dictionary<string, string> Results = new();
        private readonly JsonElement _passwords;
        private readonly string _reportPath;

        public Poc(string variant)
        {
            Variant = variant;
            var root = FindRoot();
            Corpus = Path.Combine(root, "testpdfs", "generated");
            Out = Path.Combine(root, "windows", ".poc-out", variant);
            if (Directory.Exists(Out)) Directory.Delete(Out, recursive: true);
            Directory.CreateDirectory(Out);
            _reportPath = Path.Combine(Out, "report.txt");
            if (!File.Exists(Path.Combine(Corpus, "passwords.json")))
                throw new InvalidOperationException("corpus missing: run tools\\make_corpus.ps1");
            _passwords = JsonDocument.Parse(File.ReadAllText(Path.Combine(Corpus, "passwords.json"))).RootElement;
        }

        private static string FindRoot()
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, "testpdfs")) && Directory.Exists(Path.Combine(d.FullName, "windows")))
                    return d.FullName;
            throw new InvalidOperationException("repo root (with testpdfs/ and windows/) not found");
        }

        public void Log(string line)
        {
            Console.WriteLine(line);
            File.AppendAllText(_reportPath, line + "\n");
        }

        private static void Check(bool ok, string what) { if (!ok) throw new CheckFailed(what); }
        private static void Equal<T>(T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new CheckFailed($"{what}: expected <{expected}> got <{actual}>");
        }

        private async Task Section(string tag, Func<Task> body)
        {
            string verdict = "PASS";
            try { await body(); }
            catch (Exception e)
            {
                verdict = "FAIL";
                Log($"{tag} FAIL: {(e is CheckFailed ? e.Message : e.ToString())}");
            }
            Results[tag] = verdict;
            Log($"{tag} RESULT: {verdict}");
        }

        private byte[] Asset(string name) => File.ReadAllBytes(Path.Combine(Corpus, name));
        private bool AssetExists(string name) => File.Exists(Path.Combine(Corpus, name));

        private string? UserPw(string name) =>
            _passwords.TryGetProperty(name, out var e) && e.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.String
            && u.GetString() is { Length: > 0 } s ? s : null;

        private async Task<PdfEngine> Open(string name, string? pw = null)
        {
            var e = new PdfEngine();
            var r = await e.OpenAsync(Asset(name), pw);
            Equal("ok", r.Label, $"open {name}");
            return e;
        }

        private async Task<PdfEngine> OpenData(byte[] data, string? pw = null)
        {
            var e = new PdfEngine();
            Equal("ok", (await e.OpenAsync(data, pw)).Label, "reopen saved data");
            return e;
        }

        private IEnumerable<string> CorpusPdfs() =>
            Directory.GetFiles(Corpus, "*.pdf").Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal);

        private void Write(string name, byte[] data) => File.WriteAllBytes(Path.Combine(Out, name), data);

        // ---------------------------------------------------------------- open table

        public Task OpenTable() => Section("OPEN", async () =>
        {
            Log($"OPEN variant={Variant} isV8={PdfiumThread.IsV8} dll={PdfiumLibrary.LoadedPath}");
            foreach (var f in CorpusPdfs())
            {
                var e = new PdfEngine();
                var r0 = await e.OpenAsync(Asset(f));
                OpenResult? r1 = null;
                if (!r0.IsOk && UserPw(f) is { } pw) r1 = await e.OpenAsync(Asset(f), pw);
                bool opened = r0.IsOk || (r1?.IsOk ?? false);
                var sec = opened ? await e.SecurityInfoAsync() : EncryptDictionary.Parse(Asset(f));
                var form = opened ? (await e.FormTypeAsync()).ToString() : "-";
                Log($"OPEN file={f} nopw={r0.Label} pw={r1?.Label ?? "-"} pages={await e.PageCountAsync()} form={form} " +
                    $"security=[{(sec is null ? "?" : $"{sec.FilterName} {sec.CipherDescription} R={sec.R} pdfiumR={sec.PdfiumRevision}")}]");
                await e.CloseAsync();
            }
            // the same expectations as the macOS OpenTests and Android openTable
            var x = new PdfEngine();
            Equal("passwordRequired", (await x.OpenAsync(Asset("enc_rc4_40.pdf"))).Label, "enc_rc4_40 no password");
            Equal("wrongPassword", (await x.OpenAsync(Asset("enc_rc4_40.pdf"), "nope")).Label, "enc_rc4_40 wrong password");
            Equal("ok", (await x.OpenAsync(Asset("enc_aes_256_r6.pdf"), "owner-pw-456")).Label, "enc_aes_256_r6 owner password");
            Equal("ok", (await x.OpenAsync(Asset("enc_owner_only.pdf"))).Label, "enc_owner_only");
            Equal("unsupportedSecurity(Adobe.PubSec)", (await x.OpenAsync(Asset("enc_pubsec.pdf"))).Label, "enc_pubsec");
            Equal("unsupportedSecurity(Adobe.APS)", (await x.OpenAsync(Asset("synthetic_adobe_aps.pdf"), "user-pw-123")).Label, "synthetic_adobe_aps");
            Equal("corrupt", (await x.OpenAsync(Asset("truncated.pdf"))).Label, "truncated");
            Equal("corrupt", (await x.OpenAsync(Asset("garbage.pdf"))).Label, "garbage");
            await x.CloseAsync();
        });

        // ---------------------------------------------------------------- Q1

        public Task Q1Render() => Section("Q1", async () =>
        {
            var dir = Path.Combine(Out, "q1");
            Directory.CreateDirectory(dir);
            int rendered = 0;
            foreach (var f in CorpusPdfs().Where(f => f != "large_500p.pdf"))
            {
                var e = new PdfEngine();
                var r = await e.OpenAsync(Asset(f));
                if (r is OpenResult.PasswordRequired) r = await e.OpenAsync(Asset(f), UserPw(f));
                if (!r.IsOk) { Log($"Q1 file={f} open={r.Label} render=n/a"); continue; }
                int n = await e.PageCountAsync();
                foreach (int i in new SortedSet<int> { 0, n / 2 })
                {
                    var s = await e.PageSizeAsync(i);
                    int w = (int)Math.Round(s.Width * 100 / 72), h = (int)Math.Round(s.Height * 100 / 72);
                    var bmp = await e.RenderPageAsync(i, w, h);
                    Png.Write(Path.Combine(dir, $"{f}-p{i + 1}.pdfium.png"), bmp);
                    Check(HasInk(bmp), $"{f} page {i + 1} blank");
                    rendered++;
                }
                await e.CloseAsync();
            }
            Log($"Q1 rendered={rendered} (PNG in .poc-out/{Variant}/q1)");

            var large = Asset("large_500p.pdf");
            async Task<(double Open, double Render)> Ttfp(double scale = 1)
            {
                var e = new PdfEngine();
                var sw = Stopwatch.StartNew();
                await e.OpenAsync(large);
                var t1 = sw.Elapsed.TotalMilliseconds;
                var s = await e.PageSizeAsync(0);
                await e.RenderPageAsync(0, (int)(s.Width * 100 / 72 * scale), (int)(s.Height * 100 / 72 * scale));
                var t2 = sw.Elapsed.TotalMilliseconds;
                await e.CloseAsync();
                return (t1, t2 - t1);
            }
            var cold = await Ttfp();
            Log($"Q1 large cold(first in process) open_ms={cold.Open:F1} render_ms={cold.Render:F1}");
            var warm = new List<double>();
            for (int i = 0; i < 5; i++) { var t = await Ttfp(); warm.Add(t.Open + t.Render); }
            warm.Sort();
            Log($"Q1 large warm total_ms median={warm[2]:F1} min={warm[0]:F1} max={warm[4]:F1}");
            Log($"Q1 large page1 render_ms 1x={(await Ttfp(1)).Render:F1} 2x={(await Ttfp(2)).Render:F1}");
            var big = new PdfEngine();
            await big.OpenAsync(large);
            var sw2 = Stopwatch.StartNew();
            var thumb = new PageBitmap(52, 74);
            int pages = await big.PageCountAsync();
            for (int i = 0; i < pages; i++) await big.RenderAsync(i, thumb, 52, 74);
            Log($"Q1 large all {pages} pages thumbnails total_ms={sw2.Elapsed.TotalMilliseconds:F0}");
            await big.CloseAsync();
            using var proc = Process.GetCurrentProcess();
            Log($"Q1 managed_heap_mib={GC.GetTotalMemory(false) / 1048576.0:F1} private_bytes_mib={proc.PrivateMemorySize64 / 1048576.0:F1}");
        });

        private static bool HasInk(PageBitmap b)
        {
            for (int i = 0; i < b.Pixels.Length; i += 4) if (b.Pixels[i] < 128) return true;  // blue channel dark
            return false;
        }

        // ---------------------------------------------------------------- Q2

        public Task Q2Forms() => Section("Q2", async () =>
        {
            var e = await Open("form_all_types.pdf");
            await e.SetFieldValueAsync("name", new FieldValue.Text("Jane Doe"));
            await e.SetFieldValueAsync("notes", new FieldValue.Text("Line one\rLine two"));
            await e.SetFieldValueAsync("agree", new FieldValue.Checked(true));
            await e.SetFieldValueAsync("size", new FieldValue.Select("medium"));
            await e.SetFieldValueAsync("country", new FieldValue.Select("Japan"));
            await e.SetFieldValueAsync("colours", new FieldValue.Select("Blue"));
            await e.SetFieldValueAsync("date", new FieldValue.Text("2026-11-12"));
            var full = await e.SaveDataAsync(incremental: false);
            var inc = await e.SaveDataAsync(incremental: true);
            await e.CloseAsync();
            Write("q2_filled_full.pdf", full);
            Write("q2_filled_incremental.pdf", inc);
            foreach (var (label, data) in new[] { ("full", full), ("incremental", inc) })
            {
                var f = await OpenData(data);
                var fields = await f.ListAllFormFieldsAsync();
                await f.CloseAsync();
                string V(string n) => fields.First(x => x.Name == n).Value;
                Equal("Jane Doe", V("name"), $"{label} name");
                Check(V("notes").Contains("Line two"), $"{label} notes");
                Equal(true, fields.First(x => x.Name == "agree").IsChecked, $"{label} agree");
                Equal("medium", V("size"), $"{label} size");
                Equal("Japan", V("country"), $"{label} country");
                Equal("Blue", V("colours"), $"{label} colours");
                Equal("2026-11-12", V("date"), $"{label} date");
                Log($"Q2 {label} readback 7/7 OK ({data.Length} bytes)");
            }
        });

        // ---------------------------------------------------------------- Q3

        public Task Q3Signature() => Section("Q3", async () =>
        {
            var original = Asset("signed.pdf");
            var e = await Open("signed.pdf");
            Check(await e.IsSignedAsync(), "signed.pdf has a signature");
            await e.SetFieldValueAsync("note", new FieldValue.Text("Edited after signing"));
            var pruned = await e.SaveDataAsync(incremental: true);
            var raw = await e.SaveDataAsync(incremental: true, pruneUnchanged: false);
            var full = await e.SaveDataAsync(incremental: false);
            await e.CloseAsync();
            Write("q3_incremental.pdf", pruned);
            Write("q3_incremental_unpruned.pdf", raw);
            Write("q3_full_rewrite.pdf", full);
            Check(pruned.AsSpan(0, original.Length).SequenceEqual(original), "original is an exact prefix of the pruned save");
            Check(pruned.Length < raw.Length, $"pruned ({pruned.Length}) smaller than unpruned ({raw.Length})");
            int rewritten = IncrementalPruner.ParseSection(pruned, original.Length)?.Objects.Count ?? -1;
            int rewrittenRaw = IncrementalPruner.ParseSection(raw, original.Length)?.Objects.Count ?? -1;
            Log($"Q3 incremental: {original.Length} -> pruned {pruned.Length} ({rewritten} objects) (unpruned {raw.Length}, {rewrittenRaw} objects), original_is_exact_prefix=true");
            var f = await OpenData(pruned);
            Equal("Edited after signing", (await f.ListAllFormFieldsAsync()).First(x => x.Name == "note").Value, "note after reopen");
            await f.CloseAsync();
            var u = await Open("signed.pdf");
            var untouched = await u.SaveDataAsync(incremental: true);
            await u.CloseAsync();
            Check(untouched.AsSpan().SequenceEqual(original), "no edit -> original bytes");
            Log("Q3 no edit -> saved bytes identical to the original");
        });

        // ---------------------------------------------------------------- Q4

        public Task Q4Encryption() => Section("Q4", async () =>
        {
            string[] files = ["enc_rc4_40.pdf", "enc_rc4_128.pdf", "enc_aes_128.pdf", "enc_aes_256_r5.pdf", "enc_aes_256_r6.pdf", "enc_owner_only.pdf"];
            bool allOk = true;
            foreach (var name in files)
            {
                var pw = UserPw(name);
                foreach (var incremental in new[] { false, true })
                {
                    var mode = incremental ? "incremental" : "full";
                    var e = await Open(name, pw);
                    var before = await e.SecurityInfoAsync();
                    await e.SetFieldValueAsync("note", new FieldValue.Text($"Q4 edited ({mode})"));
                    var data = await e.SaveDataAsync(incremental);
                    await e.CloseAsync();
                    Write($"q4_{mode}_{name}", data);
                    var after = EncryptDictionary.Parse(data);
                    var f = new PdfEngine();
                    var noPw = await f.OpenAsync(data);
                    var withPw = await f.OpenAsync(data, pw);
                    var back = withPw.IsOk ? (await f.ListAllFormFieldsAsync()).First(x => x.Name == "note").Value : "?";
                    var afterR = withPw.IsOk ? (await f.SecurityInfoAsync()).PdfiumRevision : null;
                    await f.CloseAsync();
                    bool ok = after?.FilterName == before.FilterName && after.V == before.V && after.R == before.R
                        && after.CipherDescription == before.CipherDescription && afterR == before.PdfiumRevision
                        && noPw.Label == (pw is null ? "ok" : "passwordRequired") && withPw.IsOk && back == $"Q4 edited ({mode})";
                    Log($"Q4 file={name} save={mode} before=[{before.CipherDescription} R={before.R}] after=[{after?.CipherDescription} R={after?.R}] " +
                        $"open_nopw={noPw.Label} open_pw={withPw.Label} => {(ok ? "OK" : "FAIL")}");
                    allOk &= ok;
                }
            }
            Check(allOk, "encryption not preserved for every file");
        });

        // ---------------------------------------------------------------- V8 probe

        public Task VariantProbe() => Section("VARIANT", async () =>
        {
            var sw = Stopwatch.StartNew();
            var e = await Open("form_js.pdf");
            var openMs = sw.Elapsed.TotalMilliseconds;
            await e.SetFieldValueAsync("a", new FieldValue.Text("2"));
            await e.SetFieldValueAsync("b", new FieldValue.Text("3"));
            await e.SetFieldValueAsync("amount", new FieldValue.Text("1234.5"));
            var fields = await e.ListAllFormFieldsAsync();
            var total = fields.First(x => x.Name == "total").Value;
            var saved = await e.SaveDataAsync(false);
            await e.CloseAsync();
            Write("variant_form_js.pdf", saved);
            Log($"VARIANT variant={Variant} open_ms={openMs:F1} js_calculation_total=\"{total}\" runs={(total == "5" ? "YES" : "NO")} amount_value=\"{fields.First(x => x.Name == "amount").Value}\"");
            Equal(Variant == "v8" ? "5" : "", total, "JS calculation total");
            foreach (var x in new[] { "xfa_full_synthetic.pdf", "xfa_foreground_synthetic.pdf" })
            {
                var d = await Open(x);
                Log($"VARIANT formType file={x} formType={await d.FormTypeAsync()} xfaLoaded={await d.XfaLoadedAsync()}");
                await d.CloseAsync();
            }
        });

        // ---------------------------------------------------------------- Phase 1 engine features

        public async Task Phase1()
        {
            await Section("P1-TEXT", TextSearchOutline);
            await Section("P1-EDIT", PageToolsMarkupStamps);
            await Section("P1-STAMP", StampAboveFormFields);
            await Section("P1-TYPING", LiveFormTyping);
            await Section("P1-UNIT", () => { PrunerAndParserUnit(); return Task.CompletedTask; });
            await Section("P1-INSERT", PagesInsertedInTheMiddle);
            foreach (var f in new[] { "adobe_aps.pdf", "xfa_dynamic.pdf", "pubsec_real.pdf", "scanned.pdf" })
                if (!File.Exists(Path.Combine(Path.GetDirectoryName(Corpus)!, "manual", f)))
                    Log($"SKIP manual file {f} not supplied (testpdfs/manual)");
        }

        private async Task TextSearchOutline()
        {
            var e = await Open("plain_v1.7.pdf");
            Check((await e.TextAsync(0)).Contains("The quick brown fox"), "page text");
            var hits = await e.SearchAsync("lazy dog");
            Equal(90, hits.Count, "hits for 'lazy dog'");
            Check((await e.SearchAsync("LAZY DOG", matchCase: true)).Count == 0, "match case");
            var h = hits[0];
            var idx = await e.CharIndexAtAsync(0, h.Rects[0].Center);
            Check(idx is not null, "char index at hit");
            await e.CloseAsync();
            var o = await (await Open("outline.pdf")).OutlineAsync();
            Equal("Introduction|Methods detail", $"{o[0].Title}|{o[3].Title}", "outline titles");
            Equal("0,2,3", $"{o[0].PageIndex},{o[2].PageIndex},{o[3].PageIndex}", "outline pages");
            Check((await (await Open("cjk_embedded.pdf")).SearchAsync("日本語")).Count > 0, "CJK search");
            Log($"P1 text/search/outline OK (hits={hits.Count}, outline={o.Count} items)");
        }

        private async Task PageToolsMarkupStamps()
        {
            var e = await Open("outline.pdf");
            await e.RotatePageAsync(0, 1);
            Equal(90, await e.RotationAsync(0), "rotation");
            await e.MovePagesAsync([7], 0);
            Check((await e.TextAsync(0)).StartsWith("Discussion (2)"), "moved page first");
            await e.DeletePageAsync(0);
            Equal(7, await e.PageCountAsync(), "pages after delete");
            Equal(2, await e.ImportPagesAsync(Asset("plain_v1.4.pdf"), pages: [0, 1], at: 0), "imported");
            Equal(9, await e.PageCountAsync(), "pages after import");
            var extracted = await e.ExtractPagesAsync([2, 3]);
            var hit = (await e.SearchAsync("Plain multi-page")).First();
            await e.AddMarkupAsync(MarkupKind.Highlight, hit.Page, hit.Rects);
            await e.AddMarkupAsync(MarkupKind.Underline, hit.Page, hit.Rects);
            await e.AddInkAsync(0, [[new PdfPoint(100, 100), new PdfPoint(200, 150)]]);
            await e.AddNoteAsync(0, new PdfPoint(500, 800), "Check this");
            var rect = await e.AddTextAsync(0, "Filled by ReaderDeck\nÜnïcödé Ωμέγα", new PdfPoint(72, 300), 14);
            Check(rect.Width > 100, $"text stamp width {rect.Width}");
            // 40x20: left half opaque red, right half transparent (straight BGRA)
            var sig = new byte[40 * 20 * 4];
            for (int y = 0; y < 20; y++) for (int x = 0; x < 20; x++) { int i = (y * 40 + x) * 4; sig[i + 2] = 255; sig[i + 3] = 255; }
            await e.AddImageAsync(0, 40, 20, sig, new PdfRect(300, 400, 420, 460));
            var saved = await e.SaveDataAsync(incremental: true);
            await e.CloseAsync();
            Write("p1_edited.pdf", saved);

            var r = await OpenData(saved);
            Equal(9, await r.PageCountAsync(), "pages after reopen");
            var subtypes = string.Join(",", (await r.AnnotationsAsync(0)).Select(a => a.Subtype).Order());
            Equal("1,9,10,13,13,15", subtypes, "annotation subtypes on page 1");
            var s = await r.PageSizeAsync(0);
            var bmp = await r.RenderPageAsync(0, (int)s.Width, (int)s.Height);
            uint red = bmp.GetPixel(330, (int)s.Height - 430), white = bmp.GetPixel(400, (int)s.Height - 430);
            Check((red >> 16 & 0xFF) > 200 && (red >> 8 & 0xFF) < 60, $"image left half red: {red:X8}");
            Check((white & 0xFFFFFF) == 0xFFFFFF, $"image right half transparent: {white:X8}");
            await r.CloseAsync();
            var xr = await OpenData(extracted);
            Equal(2, await xr.PageCountAsync(), "extracted pages");
            await xr.CloseAsync();
            Log("P1 page tools/markup/stamps OK");
        }

        /// <summary>Signatures (image stamps) must render on top of form fields.</summary>
        private async Task StampAboveFormFields()
        {
            var e = await Open("form_all_types.pdf");
            await e.SetFieldHighlightAsync(0xCCD7FF, 255);
            await e.SetFieldValueAsync("name", new FieldValue.Text("Jane Doe"));
            var f = (await e.ListFormFieldsAsync(0)).First(x => x.Name == "name").Bounds;
            var red = new byte[8 * 8 * 4];
            for (int i = 0; i < red.Length; i += 4) { red[i + 2] = 255; red[i + 3] = 255; }
            await e.AddImageAsync(0, 8, 8, red, f);
            var s = await e.PageSizeAsync(0);
            var bmp = await e.RenderPageAsync(0, (int)s.Width, (int)s.Height);
            uint px = bmp.GetPixel((int)f.CenterX, (int)(s.Height - f.CenterY));
            Check((px >> 16 & 0xFF) > 200 && (px >> 8 & 0xFF) < 40, $"stamp under field: {px:X8}");
            await e.CloseAsync();
            Log("P1 stamp renders above form fields OK");
        }

        private async Task LiveFormTyping()
        {
            var e = await Open("form_js.pdf");
            var fields = await e.ListFormFieldsAsync(0);
            PdfPoint C(string n) => fields.First(x => x.Name == n).Bounds.Center;
            Equal<FieldType?>(FieldType.Text, await e.FieldAtAsync(0, C("a")), "field type at a");
            await e.FormMouseAsync(0, FormMouse.Down, C("a"));
            await e.FormMouseAsync(0, FormMouse.Up, C("a"));
            Equal<int?>(0, await e.FocusedPageAsync(), "focused page");
            await e.FormTypeTextAsync(0, "12");
            await e.FormKeyAsync(0, FormKey.Backspace);
            await e.FormTypeTextAsync(0, "5");
            await e.FormKeyAsync(0, FormKey.Tab);
            await e.FormTypeTextAsync(0, "30");
            await e.KillFormFocusAsync();
            var after = await e.ListFormFieldsAsync(0);
            Equal("15", after.First(x => x.Name == "a").Value, "a");
            Equal("30", after.First(x => x.Name == "b").Value, "b");
            var total = after.First(x => x.Name == "total").Value;
            Equal(Variant == "v8" ? "45" : "", total, "total");
            await e.CloseAsync();
            Log($"P1 live typing OK (total={total})");
        }

        private void PrunerAndParserUnit()
        {
            var a = "%PDF-1.7\nhello\n"u8.ToArray();
            Check(IncrementalPruner.Prune(a, [.. a, .. "garbage"u8.ToArray()], a) is null, "pruner rejects garbage");
            var info = EncryptDictionary.Parse("trailer << /Encrypt << /Filter /Adobe.APS /V 2 >> >>"u8.ToArray());
            Equal("Adobe.APS", info?.FilterName, "parser filter");
            Check(EncryptDictionary.Parse("%PDF /EncryptMetadata false"u8.ToArray()) is null, "parser ignores /EncryptMetadata");
            Log("P1 pruner/parser unit OK");
        }

        private static string Head(string s) => s.Length <= 30 ? s : s[..30];

        /// <summary>
        /// Linux finding 6 (same test as linux pages_inserted_in_the_middle_load_correctly):
        /// V8/XFA builds keep a per-index page cache that FPDFPage_New and
        /// FPDF_ImportPagesByIndex do not update, so the page at an inserted index loaded stale.
        /// Plus: after an insert, an incremental save of a signed file keeps the original
        /// bytes as a prefix and still contains the inserted page and the later edit.
        /// </summary>
        private async Task PagesInsertedInTheMiddle()
        {
            var e = await Open("outline.pdf");
            for (int i = 0; i < 3; i++) await e.RenderPageAsync(i, 60, 80);  // populate PDFium's caches
            await e.InsertBlankPageAsync(1);
            Equal("", await e.TextAsync(1), "page 2 must be the new blank page");
            await e.RotatePageAsync(1, 1);
            var t2 = await e.TextAsync(2);
            Check(t2.StartsWith("Introduction (2)"), $"page 3 must be the old page 2, got \"{Head(t2)}\"");
            Equal(1, await e.ImportPagesAsync(Asset("plain_v1.4.pdf"), pages: [0], at: 2), "imported");
            var t2b = await e.TextAsync(2);
            Check(t2b.StartsWith("Plain multi-page"), $"page 3 must be the imported page, got \"{Head(t2b)}\"");
            var full = await e.SaveDataAsync(incremental: false);
            var inc = await e.SaveDataAsync(incremental: true);
            await e.CloseAsync();
            foreach (var (label, data) in new[] { ("full", full), ("incremental", inc) })
            {
                var r = await OpenData(data);
                var rot = new List<int>();
                for (int i = 0; i < 4; i++) rot.Add(await r.RotationAsync(i));
                Equal("0,90,0,0", string.Join(",", rot), $"{label}: rotations of pages 1-4");
                Equal(10, await r.PageCountAsync(), $"{label}: page count");
                Check((await r.TextAsync(2)).StartsWith("Plain multi-page"), $"{label}: page 3 is the imported page");
                Check((await r.TextAsync(3)).StartsWith("Introduction (2)"), $"{label}: page 4 is the old page 2");
                await r.CloseAsync();
            }

            var original = Asset("signed.pdf");
            var s = await Open("signed.pdf");
            await s.InsertBlankPageAsync(0);
            await s.SetFieldValueAsync("note", new FieldValue.Text("After insert"));
            var signedInc = await s.SaveDataAsync(incremental: true);
            await s.CloseAsync();
            Write("p1_signed_insert_incremental.pdf", signedInc);
            Check(signedInc.AsSpan(0, original.Length).SequenceEqual(original), "signed: original bytes are a prefix");
            var sr = await OpenData(signedInc);
            Equal(2, await sr.PageCountAsync(), "signed: page count after insert");
            Equal("", await sr.TextAsync(0), "signed: page 1 is the inserted blank page");
            Equal("After insert", (await sr.ListAllFormFieldsAsync()).First(x => x.Name == "note").Value, "signed: note after insert");
            await sr.CloseAsync();
            Log("P1 pages inserted in the middle load correctly; signed insert keeps the original as prefix");
        }
    }
}
