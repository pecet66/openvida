using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

// Headless regression tests for the OCR data layer (OcrStore + PdfTextExtractor).
// Run with tests\run_ocr_tests.bat. No VIDA data, database or Tesseract required:
// a synthetic 3-page PDF is generated in memory and verified end to end.
//   page 1: simple WinAnsi font, literal strings with escapes, multi-line Td moves
//   page 2: Flate-compressed content stream, TJ arrays with kerning-as-space
//   page 3: Type0/Identity-H font decoded through a ToUnicode CMap (bfchar+bfrange)
static class OcrIndexTests
{
    private static int _failures;
    private static int _checks;

    static int Main()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "OpenVIDA_OcrTests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            Directory.CreateDirectory(tempRoot);
            TestSyntheticPdfExtraction(tempRoot);
            TestNonPdfInput();
            TestSidecarRoundTrip(tempRoot);
            TestSidecarResilience(tempRoot);
            TestCacheFileName();
            TestPublicationTree(tempRoot);
            TestListIndexedPublications(tempRoot);
            TestPublicationIdValidation();
            TestFinalizeText();
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine("{0} checks, {1} failures", _checks, _failures);
        return _failures == 0 ? 0 : 1;
    }

    // -------------------------------------------------------------
    // PDF extraction
    // -------------------------------------------------------------

    private static void TestSyntheticPdfExtraction(string tempRoot)
    {
        byte[] pdf = BuildSyntheticPdf();
        string pdfPath = Path.Combine(tempRoot, "synthetic.pdf");
        File.WriteAllBytes(pdfPath, pdf);

        List<PdfTextExtractor.PageText> pages = PdfTextExtractor.ExtractFromFile(pdfPath);

        Equal(pages.Count.ToString(), "synthetic pdf page count", "3");
        if (pages.Count < 3) return;

        Has(pages[0].Text, "page 1 winansi text", "Alternator removal - tightening torque 80 Nm");
        Has(pages[0].Text, "page 1 escaped parentheses", "Torque (M10 bolts): 25 Nm");
        Has(pages[1].Text, "page 2 flate stream", "Ground point G101");
        Has(pages[1].Text, "page 2 second line", "Behind left headlamp");
        Has(pages[2].Text, "page 3 ToUnicode CID decode", "AB012");

        // Page numbers must be 1-based and ordered.
        Equal(pages[0].Number.ToString(), "first page number", "1");
        Equal(pages[2].Number.ToString(), "third page number", "3");
    }

    private static void TestNonPdfInput()
    {
        List<PdfTextExtractor.PageText> pages =
            PdfTextExtractor.ExtractFromBytes(Encoding.ASCII.GetBytes("this is not a pdf at all, just plain text."));
        Equal(pages.Count.ToString(), "non-pdf input yields no pages", "0");
    }

    // -------------------------------------------------------------
    // OcrStore sidecar format
    // -------------------------------------------------------------

    private static void TestSidecarRoundTrip(string tempRoot)
    {
        string path = Path.Combine(tempRoot, "39180202.ocr.txt");
        var pageTexts = new List<string>
        {
            "Schematic page one\nground point G101",
            "",
            "Third page with | pipe | characters"
        };
        OcrStore.WritePageTextFile(path, "39180202", "39180202.pdf", "pdf-text-layer", pageTexts);

        List<OcrStore.OcrPageData> pages = OcrStore.ReadPageTextFile(path);
        Equal(pages.Count.ToString(), "sidecar page count", "3");
        if (pages.Count < 3) return;

        Equal(pages[0].Number.ToString(), "sidecar page 1 number", "1");
        Equal(pages[1].Number.ToString(), "sidecar page 2 number", "2");
        Equal(pages[2].Number.ToString(), "sidecar page 3 number", "3");
        Equal(pages[0].Text, "sidecar page 1 text", "Schematic page one\nground point G101");
        Equal(pages[1].Text, "sidecar empty page text", "");
        Equal(pages[2].Text, "sidecar page 3 text", "Third page with | pipe | characters");

        Equal(OcrStore.ReadHeaderField(path, "publication"), "sidecar publication header", "39180202");
        Equal(OcrStore.ReadHeaderField(path, "source"), "sidecar source header", "39180202.pdf");
        Equal(OcrStore.ReadHeaderField(path, "engine"), "sidecar engine header", "pdf-text-layer");
        Check(OcrStore.ReadHeaderField(path, "missing") == null, "sidecar missing header field", "expected null", "(null)");
    }

    // Regression: a corrupt page marker (overflowing page number) must not take
    // the whole sidecar down, and CRLF + non-ASCII content must round-trip.
    private static void TestSidecarResilience(string tempRoot)
    {
        string path = Path.Combine(tempRoot, "overflow.ocr.txt");
        var sb = new StringBuilder();
        sb.AppendLine("# OpenVIDA OCR index");
        sb.AppendLine("# publication: 99999999");
        sb.AppendLine("=== PAGE 1 ===");
        sb.AppendLine("first page");
        sb.AppendLine("=== PAGE 99999999999999 ===");
        sb.AppendLine("garbage after broken marker");
        sb.AppendLine("=== PAGE 3 ===");
        sb.AppendLine("third page");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));

        List<OcrStore.OcrPageData> pages = OcrStore.ReadPageTextFile(path);
        Equal(pages.Count.ToString(), "overflow marker skipped, valid pages kept", "2");
        if (pages.Count >= 2)
        {
            Equal(pages[0].Number.ToString(), "first valid page number", "1");
            Equal(pages[1].Number.ToString(), "third valid page number", "3");
            Has(pages[1].Text, "page after broken marker keeps its content", "third page");
        }

        string crlfPath = Path.Combine(tempRoot, "crlf.ocr.txt");
        string content = "# OpenVIDA OCR index\r\n# publication: 11111111\r\n=== PAGE 1 ===\r\nzałącznik A, przewód BU-BN\r\n=== PAGE 2 ===\r\nostrzeżenie SRS\r\n";
        File.WriteAllText(crlfPath, content, new UTF8Encoding(false));
        List<OcrStore.OcrPageData> crlfPages = OcrStore.ReadPageTextFile(crlfPath);
        Equal(crlfPages.Count.ToString(), "crlf sidecar page count", "2");
        if (crlfPages.Count >= 2)
        {
            Equal(crlfPages[0].Text, "crlf sidecar polish text", "załącznik A, przewód BU-BN");
            Equal(crlfPages[1].Text, "crlf sidecar second page", "ostrzeżenie SRS");
        }
    }

    private static void TestCacheFileName()
    {
        string a = OcrStore.SafeCacheFileName(@"img\8f3a2b.png");
        string b = OcrStore.SafeCacheFileName("img/8f3a2b.png");
        string c = OcrStore.SafeCacheFileName(@"img\9f4c1d.png");

        Equal(a, "cache name normalizes slashes", b);
        Check(a != c, "cache names differ per graphic", "expected different names", a + " vs " + c);
        Check(a.EndsWith(".txt", StringComparison.OrdinalIgnoreCase), "cache name extension", "expected .txt suffix", a);
        foreach (char ic in Path.GetInvalidFileNameChars())
            Check(a.IndexOf(ic) < 0, "cache name has no invalid char '" + ic + "'", "character must not appear", a);

        string trav = OcrStore.SafeCacheFileName(@"..\..\evil.png");
        Check(trav.IndexOf('\\') < 0 && trav.IndexOf('/') < 0, "cache name blocks path traversal", "no separators allowed", trav);
    }

    // Regression: MCP search enumerates indexed sidecars even when the source PDF
    // is gone, while the indexer keeps using the PDF-based publication list.
    private static void TestListIndexedPublications(string tempRoot)
    {
        string usEng = Path.Combine(tempRoot, "US_Indexed");
        string pubA = Path.Combine(usEng, "12121212", "images", "ocr");
        Directory.CreateDirectory(pubA);
        File.WriteAllText(Path.Combine(pubA, "12121212.ocr.txt"), "# x\n=== PAGE 1 ===\ntext\n");

        string pubB = Path.Combine(usEng, "34343434", "images"); // PDF but no sidecars
        Directory.CreateDirectory(pubB);
        File.WriteAllText(Path.Combine(pubB, "34343434.pdf"), "dummy");

        Directory.CreateDirectory(Path.Combine(usEng, "56565656")); // nothing at all

        List<string> indexed = OcrStore.ListIndexedPublications(usEng);
        Equal(indexed.Count.ToString(), "indexed publications count (sidecar present, PDF optional)", "1");
        if (indexed.Count > 0) Equal(indexed[0], "indexed publication entry", "12121212");

        List<string> withPdfs = OcrStore.ListPublications(usEng);
        Equal(withPdfs.Count.ToString(), "pdf-based list unchanged", "1");
        if (withPdfs.Count > 0) Equal(withPdfs[0], "pdf-based entry", "34343434");
    }

    private static void TestPublicationIdValidation()
    {
        Check(OcrStore.IsValidPublicationId("39180202"), "numeric pub id valid", "expected true", "true");
        Check(OcrStore.IsValidPublicationId("3974202"), "7-digit pub id valid", "expected true", "true");
        Check(OcrStore.IsValidPublicationId("ABC-12_x"), "alnum with dash/underscore valid", "expected true", "true");
        Check(!OcrStore.IsValidPublicationId(""), "empty pub id rejected", "expected false", "false");
        Check(!OcrStore.IsValidPublicationId("../../evil"), "dot-dot traversal rejected", "expected false", "false");
        Check(!OcrStore.IsValidPublicationId(@"..\..\x"), "backslash traversal rejected", "expected false", "false");
        Check(!OcrStore.IsValidPublicationId("a b"), "space rejected", "expected false", "false");
        Check(!OcrStore.IsValidPublicationId("39.18"), "dot rejected", "expected false", "false");
        Check(!OcrStore.IsValidPublicationId(new string('9', 65)), "overlong id rejected", "expected false", "false");
    }

    private static void TestPublicationTree(string tempRoot)
    {
        string usEng = Path.Combine(tempRoot, "US_Eng");
        string pubImages = Path.Combine(usEng, "39180202", "images");
        Directory.CreateDirectory(pubImages);
        File.WriteAllText(Path.Combine(pubImages, "39180202.pdf"), "dummy");
        File.WriteAllText(Path.Combine(pubImages, "39180202lop.pdf"), "dummy");
        Directory.CreateDirectory(Path.Combine(usEng, "99999999")); // no images dir -> not a publication

        List<string> pubs = OcrStore.ListPublications(usEng);
        Equal(pubs.Count.ToString(), "publication list count", "1");
        if (pubs.Count > 0) Equal(pubs[0], "publication list entry", "39180202");

        string schemOcr = OcrStore.EwdOcrPathForPdf(usEng, "39180202", "39180202.pdf");
        Equal(Path.GetFileName(schemOcr), "schematic sidecar name", "39180202.ocr.txt");
        Check(schemOcr.Contains(Path.Combine("images", "ocr")), "schematic sidecar lives under images\\ocr", "path: " + schemOcr, schemOcr);

        string lopOcr = OcrStore.PlacementOcrPath(usEng, "39180202");
        Equal(Path.GetFileName(lopOcr), "placement sidecar name", "39180202lop.ocr.txt");

        List<string> pdfs = OcrStore.ListPublicationPdfs(usEng, "39180202");
        Equal(pdfs.Count.ToString(), "publication pdf count", "2");
    }

    private static void TestFinalizeText()
    {
        Equal(OcrStore.FinalizeText("a\n\n\n\nb\n"), "finalize collapses blank runs", "a\n\nb");
        Equal(OcrStore.FinalizeText("  spaced  \nline\n"), "finalize trims lines", "spaced\nline");
        Equal(OcrStore.FinalizeText(""), "finalize empty", "");
    }

    // -------------------------------------------------------------
    // Synthetic PDF builder
    // -------------------------------------------------------------

    private static byte[] BuildSyntheticPdf()
    {
        var ms = new MemoryStream();
        Encoding latin1 = Encoding.GetEncoding(28591);

        Write(ms, latin1, "%PDF-1.4\n");
        Write(ms, latin1, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Write(ms, latin1, "2 0 obj\n<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>\nendobj\n");
        Write(ms, latin1, "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 6 0 R >> >> /Contents 7 0 R >>\nendobj\n");
        Write(ms, latin1, "4 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 6 0 R >> >> /Contents 8 0 R >>\nendobj\n");
        Write(ms, latin1, "5 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F2 9 0 R >> >> /Contents 10 0 R >>\nendobj\n");
        Write(ms, latin1, "6 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");

        // Page 1: uncompressed content, literal strings with escapes.
        string content1 = "BT /F1 12 Tf 72 720 Td (Alternator removal - tightening torque 80 Nm) Tj 0 -14 Td (Torque \\(M10 bolts\\): 25 Nm) Tj ET";
        Write(ms, latin1, "7 0 obj\n<< /Length " + content1.Length + " >>\nstream\n");
        Write(ms, latin1, content1);
        Write(ms, latin1, "\nendstream\nendobj\n");

        // Page 2: Flate-compressed content (zlib header), TJ kerning arrays.
        string content2 = "BT /F1 10 Tf 72 700 Td [(Ground) -250 (point) -250 (G101)] TJ 0 -12 Td [(Behind) -250 (left) -250 (headlamp)] TJ ET";
        byte[] flate = FlateCompress(content2, true);
        Write(ms, latin1, "8 0 obj\n<< /Filter /FlateDecode /Length " + flate.Length + " >>\nstream\n");
        ms.Write(flate, 0, flate.Length);
        Write(ms, latin1, "\nendstream\nendobj\n");

        // Page 3: Type0 / Identity-H font with a ToUnicode CMap.
        Write(ms, latin1, "9 0 obj\n<< /Type /Font /Subtype /Type0 /BaseFont /TestCID /Encoding /Identity-H /DescendantFonts [11 0 R] /ToUnicode 12 0 R >>\nendobj\n");

        string content3 = "BT /F2 12 Tf 72 720 Td <00010002001000110012> Tj ET";
        Write(ms, latin1, "10 0 obj\n<< /Length " + content3.Length + " >>\nstream\n");
        Write(ms, latin1, content3);
        Write(ms, latin1, "\nendstream\nendobj\n");

        Write(ms, latin1, "11 0 obj\n<< /Type /Font /Subtype /CIDFontType0 /BaseFont /TestCID /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 1000 >>\nendobj\n");

        string cmap =
            "/CIDInit /ProcSet findresource begin\n" +
            "12 dict begin\n" +
            "begincmap\n" +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> def\n" +
            "/CMapName /Adobe-Identity-UCS def\n" +
            "/CMapType 2 def\n" +
            "1 begincodespacerange\n" +
            "<0000> <FFFF>\n" +
            "endcodespacerange\n" +
            "2 beginbfchar\n" +
            "<0001> <0041>\n" +
            "<0002> <0042>\n" +
            "endbfchar\n" +
            "1 beginbfrange\n" +
            "<0010> <0012> <0030>\n" +
            "endbfrange\n" +
            "endcmap\n" +
            "CMapName currentdict /CMap defineresource pop\n" +
            "end\n" +
            "end\n";
        Write(ms, latin1, "12 0 obj\n<< /Length " + cmap.Length + " >>\nstream\n");
        Write(ms, latin1, cmap);
        Write(ms, latin1, "\nendstream\nendobj\n");

        Write(ms, latin1, "trailer\n<< /Root 1 0 R /Size 13 >>\nstartxref\n0\n%%EOF\n");
        return ms.ToArray();
    }

    private static void Write(MemoryStream ms, Encoding enc, string s)
    {
        byte[] bytes = enc.GetBytes(s);
        ms.Write(bytes, 0, bytes.Length);
    }

    private static byte[] FlateCompress(string text, bool withZlibHeader)
    {
        byte[] raw = Encoding.GetEncoding(28591).GetBytes(text);
        using (var ms = new MemoryStream())
        {
            if (withZlibHeader)
            {
                ms.WriteByte(0x78);
                ms.WriteByte(0x9C);
            }
            using (var ds = new DeflateStream(ms, CompressionMode.Compress, true))
            {
                ds.Write(raw, 0, raw.Length);
            }
            return ms.ToArray();
        }
    }

    // -------------------------------------------------------------
    // Assertions
    // -------------------------------------------------------------

    private static void Has(string actual, string name, string expected)
    {
        Check(actual != null && actual.Contains(expected), name, "expected to contain: " + expected, actual);
    }

    private static void Equal(string actual, string name, string expected)
    {
        Check(actual == expected, name, "expected: [" + expected.Replace("\n", "\\n") + "]", "[" + (actual ?? "").Replace("\n", "\\n") + "]");
    }

    private static void Check(bool ok, string name, string expectation, string actual)
    {
        _checks++;
        if (ok)
        {
            Console.WriteLine("PASS " + name);
            return;
        }
        _failures++;
        Console.WriteLine("FAIL " + name + " - " + expectation);
        Console.WriteLine("     actual: " + actual);
    }
}
