using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

// VidaOcrIndexer - builds the OpenVIDA OCR data layer that VidaMcp.exe exposes to AI
// assistants through the MCP tools search_ewd_page_text / get_ewd_page_text /
// ocr_vida_graphic.
//
//   VidaOcrIndexer.exe index-ewd    [--root <dir>] [--pub <id>] [--force]
//   VidaOcrIndexer.exe index-images [--root <dir>] [--force] [--lang <code>] [--limit <n>] [--pattern <substr>]
//   VidaOcrIndexer.exe status       [--root <dir>]
//
// index-ewd   extracts the embedded text layer of every EWD wiring-diagram PDF
//             (US_Eng\<pub>\images\*.pdf, including the *lop.pdf placement books) and
//             stores it as ocr\<pdfName>.ocr.txt sidecars next to the sources.
// index-images OCRs the raster graphics embedded in VIDA workshop documents
//             (imagerepository.dbo.LocalizedGraphics) with Tesseract-OCR and caches
//             the results under VidaWeb.war\ocr_cache\vida_graphics\.
//
// Tesseract-OCR is optional: EWD books are vector PDFs and need no OCR binary, but
// index-images refuses to run without one (set VIDA_OCR_TESSERACT or install
// Tesseract-OCR, e.g. "winget install UB-Mannheim.TesseractOCR").

static class VidaOcrIndexer
{
    private static readonly string[] ImageConnectionStrings = new string[]
    {
        "Server=127.0.0.1,1433;User Id=ASUser;Password=GunnarS3g3;Database=imagerepository;TrustServerCertificate=True;",
        @"Server=localhost\SQLEXPRESS;Database=imagerepository;Integrated Security=True",
        @"Server=.;Database=imagerepository;Integrated Security=True"
    };

    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);

        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        var options = ParseOptions(args);

        if (command == "--help" || command == "-h" || command == "help")
        {
            PrintUsage();
            return 0;
        }

        string root = ResolveRoot(options);
        if (string.IsNullOrEmpty(root))
        {
            Console.Error.WriteLine("[ERROR] Could not locate the OpenVIDA install root (no VIDA\\jboss\\...\\VidaWeb.war found).");
            Console.Error.WriteLine("        Pass it explicitly:  VidaOcrIndexer.exe " + command + " --root \"C:\\OpenVIDA\"");
            return 2;
        }

        try
        {
            if (command == "index-ewd") return IndexEwd(root, options);
            if (command == "index-images") return IndexImages(root, options);
            if (command == "status") return Status(root, options);

            Console.Error.WriteLine("[ERROR] Unknown command: " + command);
            PrintUsage();
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[ERROR] " + ex.Message);
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("OpenVIDA OCR indexer " + AppVersion.Tag);
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  VidaOcrIndexer.exe index-ewd    [--root <dir>] [--pub <id>] [--force]");
        Console.WriteLine("  VidaOcrIndexer.exe index-images [--root <dir>] [--force] [--lang <code>] [--limit <n>] [--pattern <substr>]");
        Console.WriteLine("  VidaOcrIndexer.exe status       [--root <dir>]");
        Console.WriteLine();
        Console.WriteLine("  index-ewd    Extracts the text layer of every EWD wiring-diagram PDF into");
        Console.WriteLine("               wiring_diagrams\\US_Eng\\<pub>\\images\\ocr\\*.ocr.txt sidecars.");
        Console.WriteLine("  index-images OCRs VIDA manual graphics (imagerepository) with Tesseract-OCR");
        Console.WriteLine("               into VidaWeb.war\\ocr_cache\\vida_graphics\\ (Tesseract required).");
        Console.WriteLine("  status       Shows what is already indexed.");
        Console.WriteLine();
        Console.WriteLine("Root detection order: --root, %VIDA_OCR_ROOT%, then the executable's ancestors.");
        Console.WriteLine("Tesseract detection:   %VIDA_OCR_TESSERACT%, <root>\\tools\\tesseract,");
        Console.WriteLine("               standard install locations, then PATH.");
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--")) continue;
            string key = a.Substring(2);
            string value = "1";
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
            {
                value = args[i + 1];
                i++;
            }
            options[key] = value;
        }
        return options;
    }

    private static string ResolveRoot(Dictionary<string, string> options)
    {
        if (options.ContainsKey("root"))
        {
            string explicitRoot = options["root"];
            if (Directory.Exists(explicitRoot)) return Path.GetFullPath(explicitRoot);
            Console.Error.WriteLine("[WARN] --root path does not exist: " + explicitRoot);
        }

        string env = Environment.GetEnvironmentVariable("VIDA_OCR_ROOT");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return Path.GetFullPath(env);

        return OcrStore.FindInstallRoot(AppDomain.CurrentDomain.BaseDirectory);
    }

    // -------------------------------------------------------------
    // index-ewd
    // -------------------------------------------------------------

    private static int IndexEwd(string root, Dictionary<string, string> options)
    {
        string usEng = OcrStore.FindUsEngRoot(root);
        if (string.IsNullOrEmpty(usEng))
        {
            Console.Error.WriteLine("[ERROR] No wiring_diagrams\\US_Eng tree under: " + root);
            Console.Error.WriteLine("        Install the EWD data (Volvo_EWD_2014D.iso) or pass --root pointing at a tree that has it.");
            return 2;
        }

        bool force = options.ContainsKey("force");
        string pubFilter = options.ContainsKey("pub") ? options["pub"].Trim() : null;

        List<string> pubs = OcrStore.ListPublications(usEng);
        if (!string.IsNullOrEmpty(pubFilter))
        {
            pubs = pubs.FindAll(p => p.IndexOf(pubFilter, StringComparison.OrdinalIgnoreCase) >= 0);
            if (pubs.Count == 0)
            {
                Console.Error.WriteLine("[ERROR] No EWD publication matches '" + pubFilter + "'.");
                return 1;
            }
        }
        if (pubs.Count == 0)
        {
            Console.Error.WriteLine("[ERROR] No publications with PDF books found under " + usEng);
            return 1;
        }

        Console.WriteLine("OpenVIDA OCR indexer " + AppVersion.Tag + " - EWD text-layer extraction");
        Console.WriteLine("Root:   " + root);
        Console.WriteLine("Source: " + usEng);
        Console.WriteLine();

        int publicationsDone = 0, pdfsDone = 0, pdfsSkipped = 0;
        int totalPages = 0, totalEmptyPages = 0;
        var sw = Stopwatch.StartNew();

        foreach (string pub in pubs)
        {
            List<string> pdfs = OcrStore.ListPublicationPdfs(usEng, pub);
            bool pubWorked = false;

            foreach (string pdfName in pdfs)
            {
                string pdfPath = Path.Combine(OcrStore.EwdImagesDir(usEng, pub), pdfName);
                string ocrPath = OcrStore.EwdOcrPathForPdf(usEng, pub, pdfName);

                if (File.Exists(ocrPath) && !force && !NeedsReindex(pdfPath, ocrPath))
                {
                    pdfsSkipped++;
                    continue;
                }

                List<PdfTextExtractor.PageText> pages;
                try
                {
                    pages = PdfTextExtractor.ExtractFromFile(pdfPath);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[WARN] " + pub + "\\" + pdfName + ": extraction failed: " + ex.Message);
                    continue;
                }

                if (pages.Count == 0)
                {
                    Console.WriteLine("[WARN] " + pub + "\\" + pdfName + ": no PDF pages found - the file is corrupted or not a PDF. No sidecar written (will be retried next run).");
                    continue;
                }

                var texts = new List<string>();
                int nonEmpty = 0;
                long totalChars = 0;
                foreach (PdfTextExtractor.PageText page in pages)
                {
                    texts.Add(page.Text);
                    totalChars += page.Text.Length;
                    if (page.Text.Trim().Length > 0) nonEmpty++;
                }

                string engine = "pdf-text-layer";
                if (pages.Count > 0 && totalChars / Math.Max(1, pages.Count) < 10)
                    engine = "pdf-text-layer (sparse - pages may be image-based)";

                OcrStore.WritePageTextFile(ocrPath, pub, pdfName, engine, texts);

                pdfsDone++;
                pubWorked = true;
                totalPages += pages.Count;
                totalEmptyPages += pages.Count - nonEmpty;
                Console.WriteLine(string.Format("[OK]   {0}\\{1}: {2} pages, {3} with text -> {4}",
                    pub, pdfName, pages.Count, nonEmpty, Path.GetFileName(ocrPath)));
            }

            if (pubWorked) publicationsDone++;
        }

        sw.Stop();
        Console.WriteLine();
        Console.WriteLine(string.Format("Done in {0:0.0}s. Publications processed: {1}, PDFs indexed: {2} (skipped up-to-date: {3}).",
            sw.Elapsed.TotalSeconds, publicationsDone, pdfsDone, pdfsSkipped));
        Console.WriteLine(string.Format("Pages extracted: {0}, pages without text layer: {1}.", totalPages, totalEmptyPages));
        if (totalEmptyPages > 0 && totalPages > 0)
        {
            Console.WriteLine("Note: pages without an embedded text layer cannot be OCR'd here because EWD books");
            Console.WriteLine("are vector PDFs; OpenVIDA does not rasterize PDF pages. The nav/component index");
            Console.WriteLine("(*_nav.tsv) remains available for those publications.");
        }
        Console.WriteLine();
        Console.WriteLine("VidaMcp can now serve: search_ewd_page_text, get_ewd_page_text, get_wiring_schematic(include_page_text).");
        return 0;
    }

    // True when the source PDF changed after the sidecar was written, so the
    // sidecar is stale and must be re-extracted.
    private static bool NeedsReindex(string pdfPath, string ocrPath)
    {
        try
        {
            return File.GetLastWriteTime(pdfPath) > File.GetLastWriteTime(ocrPath);
        }
        catch
        {
            return false;
        }
    }

    // -------------------------------------------------------------
    // index-images
    // -------------------------------------------------------------

    private static int IndexImages(string root, Dictionary<string, string> options)
    {
        string tesseract = TesseractOcr.FindTesseract(root);
        if (string.IsNullOrEmpty(tesseract))
        {
            Console.Error.WriteLine("[ERROR] Tesseract-OCR was not found. image OCR requires it.");
            Console.Error.WriteLine("        Install it (e.g. 'winget install UB-Mannheim.TesseractOCR'), place it under");
            Console.Error.WriteLine("        <root>\\tools\\tesseract\\tesseract.exe, or set VIDA_OCR_TESSERACT=<path>.");
            return 3;
        }

        bool force = options.ContainsKey("force");
        string lang = options.ContainsKey("lang") ? options["lang"].Trim() : TesseractOcr.DefaultLanguage;
        int limit = 0;
        if (options.ContainsKey("limit")) int.TryParse(options["limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out limit);
        string pattern = options.ContainsKey("pattern") ? options["pattern"].Trim() : null;

        SqlConnection conn = TryOpenImageRepository();
        if (conn == null)
        {
            Console.Error.WriteLine("[ERROR] Could not connect to the imagerepository database.");
            Console.Error.WriteLine("        Tried: " + string.Join(" | ", ImageConnectionStrings));
            return 1;
        }

        Console.WriteLine("OpenVIDA OCR indexer " + AppVersion.Tag + " - VIDA graphic OCR");
        Console.WriteLine("Root:      " + root);
        Console.WriteLine("Tesseract: " + tesseract);
        string version = TesseractOcr.GetVersionInfo(tesseract);
        if (!string.IsNullOrEmpty(version)) Console.WriteLine("Version:     " + version);
        Console.WriteLine("Language:  " + lang);
        Console.WriteLine();

        string cacheDir = OcrStore.GraphicsCacheDir(root);
        if (!Directory.Exists(cacheDir)) Directory.CreateDirectory(cacheDir);

        int processed = 0, skipped = 0, failed = 0, empty = 0;
        var sw = Stopwatch.StartNew();

        using (conn)
        {
            var cmd = conn.CreateCommand();
            var sql = new StringBuilder("SELECT ");
            if (limit > 0) sql.Append("TOP ").Append(limit).Append(' ');
            sql.Append("path, imageData FROM LocalizedGraphics WHERE imageData IS NOT NULL");
            if (!string.IsNullOrEmpty(pattern)) sql.Append(" AND path LIKE @pattern");
            if (limit > 0) sql.Append(" ORDER BY path");
            if (!string.IsNullOrEmpty(pattern)) cmd.Parameters.AddWithValue("@pattern", "%" + pattern + "%");
            cmd.CommandText = sql.ToString();
            cmd.CommandTimeout = 300;

            string tempImage = Path.Combine(Path.GetTempPath(), "vida_ocr_" + Process.GetCurrentProcess().Id + ".img");
            try
            {
                using (SqlDataReader reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (limit > 0 && processed + skipped + failed >= limit) break;

                        string graphicPath = reader.IsDBNull(0) ? "" : reader.GetString(0).Trim();
                        if (string.IsNullOrEmpty(graphicPath)) continue;

                        string cachePath = OcrStore.GraphicCachePath(root, graphicPath);
                        if (File.Exists(cachePath) && !force)
                        {
                            skipped++;
                            continue;
                        }

                        byte[] bytes = reader.IsDBNull(1) ? null : (byte[])reader[1];
                        if (bytes == null || bytes.Length == 0) continue;

                        try
                        {
                            string ext = Path.GetExtension(graphicPath).ToLowerInvariant();
                            if (string.IsNullOrEmpty(ext)) ext = ".png";
                            File.WriteAllBytes(tempImage + ext, bytes);

                            string text = TesseractOcr.RecognizeFile(tesseract, tempImage + ext, lang);
                            File.Delete(tempImage + ext);

                            text = OcrStore.FinalizeText(text ?? "");
                            if (text.Trim().Length == 0) empty++;

                            var sb = new StringBuilder();
                            sb.AppendLine("# OpenVIDA graphic OCR");
                            sb.AppendLine("# source: " + graphicPath);
                            sb.AppendLine("# engine: " + (string.IsNullOrEmpty(version) ? "tesseract" : version) + " (" + lang + ")");
                            sb.AppendLine("# generated: " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + "Z");
                            sb.AppendLine(text);
                            File.WriteAllText(cachePath, sb.ToString(), new UTF8Encoding(false));
                            processed++;

                            if (processed % 25 == 0)
                                Console.WriteLine(string.Format("... {0} graphics OCR'd ({1}s)", processed, sw.Elapsed.TotalSeconds.ToString("0")));
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            try { if (File.Exists(tempImage + Path.GetExtension(graphicPath))) File.Delete(tempImage + Path.GetExtension(graphicPath)); } catch { }
                            if (failed <= 5)
                                Console.WriteLine("[WARN] " + graphicPath + ": " + ex.Message);
                        }
                    }
                }
            }
            finally
            {
                try { foreach (string f in Directory.GetFiles(Path.GetTempPath(), "vida_ocr_" + Process.GetCurrentProcess().Id + ".img*")) File.Delete(f); } catch { }
            }
        }

        sw.Stop();
        Console.WriteLine();
        Console.WriteLine(string.Format("Done in {0:0.0}s. OCR'd: {1}, skipped (cached): {2}, empty results: {3}, failed: {4}.",
            sw.Elapsed.TotalSeconds, processed, skipped, empty, failed));
        if (failed > 5) Console.WriteLine("(" + (failed - 5) + " further failures suppressed.)");
        Console.WriteLine("Cache: " + cacheDir);
        return failed > 0 && processed == 0 ? 1 : 0;
    }

    private static SqlConnection TryOpenImageRepository()
    {
        foreach (string cs in ImageConnectionStrings)
        {
            try
            {
                // Append a short timeout so unreachable servers fail fast instead of
                // hanging the indexer for the default 30 s per candidate.
                string csWithTimeout = cs.TrimEnd(';') + ";Connection Timeout=5;";
                var conn = new SqlConnection(csWithTimeout);
                conn.Open();
                return conn;
            }
            catch
            {
                // Try the next candidate connection string.
            }
        }
        return null;
    }

    // -------------------------------------------------------------
    // status
    // -------------------------------------------------------------

    private static int Status(string root, Dictionary<string, string> options)
    {
        Console.WriteLine("OpenVIDA OCR status - " + AppVersion.Tag);
        Console.WriteLine("Root: " + root);

        string usEng = OcrStore.FindUsEngRoot(root);
        if (string.IsNullOrEmpty(usEng))
        {
            Console.WriteLine("EWD:  wiring_diagrams\\US_Eng not found (EWD data not installed).");
        }
        else
        {
            List<string> pubs = OcrStore.ListPublications(usEng);
            int indexed = 0, totalSidecars = 0, totalPages = 0;
            foreach (string pub in pubs)
            {
                foreach (string pdfName in OcrStore.ListPublicationPdfs(usEng, pub))
                {
                    string ocrPath = OcrStore.EwdOcrPathForPdf(usEng, pub, pdfName);
                    if (!File.Exists(ocrPath)) continue;
                    totalSidecars++;
                    indexed++;
                    List<OcrStore.OcrPageData> pages = OcrStore.ReadPageTextFile(ocrPath);
                    totalPages += pages.Count;
                    string engine = OcrStore.ReadHeaderField(ocrPath, "engine");
                    Console.WriteLine(string.Format("  [x] {0}\\{1}: {2} pages ({3})", pub, pdfName, pages.Count,
                        string.IsNullOrEmpty(engine) ? "unknown engine" : engine));
                }
            }
            Console.WriteLine(string.Format("EWD:  {0} publications, {1} sidecar files indexed, {2} pages of text.", pubs.Count, totalSidecars, totalPages));
            if (indexed == 0)
                Console.WriteLine("      Run:  VidaOcrIndexer.exe index-ewd --root \"" + root + "\"");
        }

        string cacheDir = OcrStore.GraphicsCacheDir(root);
        int cacheCount = 0;
        try { if (Directory.Exists(cacheDir)) cacheCount = Directory.GetFiles(cacheDir, "*.txt").Length; } catch { }
        Console.WriteLine("VIDA graphics OCR cache: " + cacheCount + " files in " + cacheDir);

        string tesseract = TesseractOcr.FindTesseract(root);
        if (!string.IsNullOrEmpty(tesseract))
        {
            string version = TesseractOcr.GetVersionInfo(tesseract);
            Console.WriteLine("Tesseract: " + tesseract + (string.IsNullOrEmpty(version) ? "" : " (" + version + ")"));
        }
        else
        {
            Console.WriteLine("Tesseract: not found (graphic OCR unavailable; EWD text extraction still works).");
        }

        using (SqlConnection conn = TryOpenImageRepository())
        {
            if (conn != null)
            {
                try
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT COUNT(*) FROM LocalizedGraphics";
                        cmd.CommandTimeout = 10;
                        object count = cmd.ExecuteScalar();
                        Console.WriteLine("imagerepository: reachable, " + (count ?? "?") + " graphics records.");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("imagerepository: reachable but query failed: " + ex.Message);
                }
            }
            else
            {
                Console.WriteLine("imagerepository: not reachable (graphic indexing unavailable).");
            }
        }
        return 0;
    }
}
