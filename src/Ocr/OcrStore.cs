using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

// Shared OCR data-layer storage used by both sides of the feature:
//   - tools\vida-ocr\VidaOcrIndexer.exe (write side): extracts/OCRs the documentation
//     files and persists plain-text sidecars.
//   - mcp\vida-mcp\VidaMcp.exe (read side): searches and returns those sidecars so an
//     AI assistant can read what is printed inside EWD wiring-diagram pages and inside
//     VIDA workshop-manual graphics.
//
// Sidecar layout (relative to the OpenVIDA install root):
//   VIDA\jboss\standalone\deployments\VidaEar.ear\VidaWeb.war\
//       wiring_diagrams\US_Eng\<pubId>\images\ocr\<pdfName>.ocr.txt   (EWD pages)
//       ocr_cache\vida_graphics\<safeName>.txt                        (VIDA graphics)

static class OcrStore
{
    public const string OcrFolderName = "ocr";
    public const string CacheRootFolderName = "ocr_cache";
    public const string GraphicsCacheFolderName = "vida_graphics";

    private static readonly Regex PageMarkerRegex = new Regex(@"^=== PAGE (\d+) ===\s*$", RegexOptions.Compiled);

    // -------------------------------------------------------------
    // PATH RESOLUTION
    // -------------------------------------------------------------

    // Executables live either in the repository checkout (<root>\mcp\vida-mcp,
    // <root>\tools\vida-ocr) or directly in an installed tree; probe the usual
    // ancestors so both layouts resolve to the same install root.
    public static string[] CandidateRoots(string baseDir)
    {
        return new string[]
        {
            Path.GetFullPath(Path.Combine(baseDir, @"..\..")),
            Path.GetFullPath(Path.Combine(baseDir, "..")),
            Path.GetFullPath(baseDir)
        };
    }

    public static string FindInstallRoot(string baseDir)
    {
        foreach (string root in CandidateRoots(baseDir))
        {
            if (Directory.Exists(Path.Combine(root, @"VIDA\jboss\standalone\deployments\VidaEar.ear\VidaWeb.war")))
                return root;
        }
        return null;
    }

    public static string VidaWebWarDir(string installRoot)
    {
        return Path.Combine(installRoot, @"VIDA\jboss\standalone\deployments\VidaEar.ear\VidaWeb.war");
    }

    public static string FindUsEngRoot(string installRoot)
    {
        string candidate = Path.Combine(VidaWebWarDir(installRoot), @"wiring_diagrams\US_Eng");
        return Directory.Exists(candidate) ? candidate : null;
    }

    // -------------------------------------------------------------
    // EWD SIDEcars
    // -------------------------------------------------------------

    public static string EwdImagesDir(string usEngRoot, string publicationId)
    {
        return Path.Combine(usEngRoot, publicationId, "images");
    }

    public static string EwdOcrDir(string usEngRoot, string publicationId)
    {
        return Path.Combine(EwdImagesDir(usEngRoot, publicationId), OcrFolderName);
    }

    // Sidecar name mirrors the source PDF name: 39180202.pdf -> 39180202.ocr.txt,
    // 39180202lop.pdf -> 39180202lop.ocr.txt.
    public static string EwdOcrPathForPdf(string usEngRoot, string publicationId, string pdfFileName)
    {
        string baseName = Path.GetFileNameWithoutExtension(pdfFileName);
        return Path.Combine(EwdOcrDir(usEngRoot, publicationId), baseName + ".ocr.txt");
    }

    public static string SchematicOcrPath(string usEngRoot, string publicationId)
    {
        return Path.Combine(EwdOcrDir(usEngRoot, publicationId), publicationId + ".ocr.txt");
    }

    public static string PlacementOcrPath(string usEngRoot, string publicationId)
    {
        return Path.Combine(EwdOcrDir(usEngRoot, publicationId), publicationId + "lop.ocr.txt");
    }

    // Publication IDs are the sub-directories of US_Eng that carry at least one PDF book.
    public static List<string> ListPublications(string usEngRoot)
    {
        var pubs = new List<string>();
        if (string.IsNullOrEmpty(usEngRoot) || !Directory.Exists(usEngRoot)) return pubs;

        foreach (string dir in Directory.GetDirectories(usEngRoot))
        {
            string pubId = Path.GetFileName(dir);
            string imagesDir = Path.Combine(dir, "images");
            if (!Directory.Exists(imagesDir)) continue;
            try
            {
                if (Directory.GetFiles(imagesDir, "*.pdf").Length > 0) pubs.Add(pubId);
            }
            catch { }
        }
        pubs.Sort(StringComparer.OrdinalIgnoreCase);
        return pubs;
    }

    public static List<string> ListPublicationPdfs(string usEngRoot, string publicationId)
    {
        var pdfs = new List<string>();
        string imagesDir = EwdImagesDir(usEngRoot, publicationId);
        if (!Directory.Exists(imagesDir)) return pdfs;
        try
        {
            foreach (string pdf in Directory.GetFiles(imagesDir, "*.pdf"))
                pdfs.Add(Path.GetFileName(pdf));
        }
        catch { }
        pdfs.Sort(StringComparer.OrdinalIgnoreCase);
        return pdfs;
    }

    // Publications that already carry at least one OCR sidecar, regardless of whether
    // the source PDF is still present. The MCP search uses this so an index survives
    // (and can be served even if) the PDF books are moved or deleted.
    public static List<string> ListIndexedPublications(string usEngRoot)
    {
        var pubs = new List<string>();
        if (string.IsNullOrEmpty(usEngRoot) || !Directory.Exists(usEngRoot)) return pubs;

        foreach (string dir in Directory.GetDirectories(usEngRoot))
        {
            string pubId = Path.GetFileName(dir);
            string ocrDir = Path.Combine(Path.Combine(dir, "images"), OcrFolderName);
            if (!Directory.Exists(ocrDir)) continue;
            try
            {
                if (Directory.GetFiles(ocrDir, "*.ocr.txt").Length > 0) pubs.Add(pubId);
            }
            catch { }
        }
        pubs.Sort(StringComparer.OrdinalIgnoreCase);
        return pubs;
    }

    // Publication IDs are plain directory names under US_Eng (e.g. "39180202"). They are
    // user-supplied in MCP tool arguments, so reject anything that could escape the tree.
    public static bool IsValidPublicationId(string publicationId)
    {
        if (string.IsNullOrEmpty(publicationId) || publicationId.Length > 64) return false;
        foreach (char c in publicationId)
        {
            bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    // -------------------------------------------------------------
    // VIDA GRAPHIC CACHE
    // -------------------------------------------------------------

    public static string GraphicsCacheDir(string installRoot)
    {
        return Path.Combine(Path.Combine(VidaWebWarDir(installRoot), CacheRootFolderName), GraphicsCacheFolderName);
    }

    public static string GraphicCachePath(string installRoot, string graphicPath)
    {
        return Path.Combine(GraphicsCacheDir(installRoot), SafeCacheFileName(graphicPath));
    }

    // Deterministic, collision-safe cache file name for a graphic path as referenced
    // inside the document XML (e.g. "img\8f3a2b.png"). Readable prefix + short hash.
    public static string SafeCacheFileName(string graphicPath)
    {
        string normalized = (graphicPath ?? "").Replace('\\', '/').Trim();
        while (normalized.StartsWith("/")) normalized = normalized.Substring(1);

        string readable = normalized;
        string[] segments = normalized.Split('/');
        if (segments.Length > 2)
            readable = segments[segments.Length - 2] + "_" + segments[segments.Length - 1];

        var sb = new StringBuilder();
        foreach (char c in readable)
        {
            bool invalid = false;
            foreach (char ic in Path.GetInvalidFileNameChars())
            {
                if (c == ic) { invalid = true; break; }
            }
            sb.Append(invalid ? '_' : c);
        }

        string name = sb.ToString();
        if (name.Length > 100) name = name.Substring(0, 100);
        return name + "_" + ShortHash(normalized.ToLowerInvariant()) + ".txt";
    }

    private static string ShortHash(string value)
    {
        using (MD5 md5 = MD5.Create())
        {
            byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(value));
            var sb = new StringBuilder();
            for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }

    // -------------------------------------------------------------
    // SIDECAR FILE FORMAT
    // -------------------------------------------------------------
    //
    //   # OpenVIDA OCR index
    //   # publication: 39180202
    //   # source: 39180202.pdf
    //   # engine: pdf-text-layer
    //   # pages: 412
    //   # generated: 2027-01-02 12:00:00Z
    //   === PAGE 1 ===
    //   <page text>
    //   === PAGE 2 ===
    //   ...

    public class OcrPageData
    {
        public int Number;
        public string Text = "";
    }

    public static void WritePageTextFile(string path, string publication, string sourceName, string engine, List<string> pageTexts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# OpenVIDA OCR index");
        sb.AppendLine("# publication: " + (publication ?? ""));
        sb.AppendLine("# source: " + (sourceName ?? ""));
        sb.AppendLine("# engine: " + (engine ?? ""));
        sb.AppendLine("# pages: " + (pageTexts != null ? pageTexts.Count : 0).ToString());
        sb.AppendLine("# generated: " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + "Z");
        if (pageTexts != null)
        {
            for (int i = 0; i < pageTexts.Count; i++)
            {
                sb.AppendLine("=== PAGE " + (i + 1).ToString() + " ===");
                sb.AppendLine(pageTexts[i] ?? "");
            }
        }

        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    public static List<OcrPageData> ReadPageTextFile(string path)
    {
        var pages = new List<OcrPageData>();
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return pages;

        OcrPageData current = null;
        var currentText = new StringBuilder();

        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            Match m = PageMarkerRegex.Match(line);
            if (m.Success)
            {
                // A marker with an unparseable (e.g. overflowing) page number is corrupt
                // data: skip the line but keep reading, so one bad line cannot take the
                // whole sidecar down.
                int pageNumber;
                if (int.TryParse(m.Groups[1].Value, out pageNumber))
                {
                    if (current != null)
                    {
                        current.Text = FinalizeText(currentText.ToString());
                        pages.Add(current);
                    }
                    current = new OcrPageData();
                    current.Number = pageNumber;
                    currentText = new StringBuilder();
                }
                continue;
            }
            if (current != null) currentText.AppendLine(line);
        }
        if (current != null)
        {
            current.Text = FinalizeText(currentText.ToString());
            pages.Add(current);
        }
        return pages;
    }

    // Reads a single "# field: value" header line (used by status reporting).
    public static string ReadHeaderField(string path, string field)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        string prefix = "# " + field + ":";
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (!line.StartsWith("#", StringComparison.Ordinal)) break; // header ended
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return line.Substring(prefix.Length).Trim();
        }
        return null;
    }

    public static string FinalizeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder();
        int blankRun = 0;
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            // Collapse runs of whitespace-only lines.
            if (line.Length == 0)
            {
                blankRun++;
                if (blankRun > 1) continue;
            }
            else
            {
                blankRun = 0;
            }
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
        }
        return sb.ToString().Trim();
    }
}
