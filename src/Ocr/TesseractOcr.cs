using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

// Optional Tesseract-OCR integration. The EWD wiring-diagram books are vector PDFs
// whose embedded text layer is read by PdfTextExtractor without any external tool.
// Tesseract is only needed for raster content (scanned pages, VIDA manual graphics
// stored in the imagerepository database). When no tesseract binary is present the
// indexer and the MCP server degrade gracefully and say so.

static class TesseractOcr
{
    public const string DefaultLanguage = "eng";
    private const int ProcessTimeoutMs = 180000;

    // Search order: explicit env override, install-root tools folder, the standard
    // Tesseract-OCR install locations, then PATH.
    public static string FindTesseract(string installRoot)
    {
        string env = Environment.GetEnvironmentVariable("VIDA_OCR_TESSERACT");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return Path.GetFullPath(env);

        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(installRoot))
            candidates.Add(Path.Combine(installRoot, @"tools\tesseract\tesseract.exe"));

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(programFiles, @"Tesseract-OCR\tesseract.exe"));
        candidates.Add(Path.Combine(programFilesX86, @"Tesseract-OCR\tesseract.exe"));
        candidates.Add(Path.Combine(localAppData, @"Programs\Tesseract-OCR\tesseract.exe"));
        candidates.Add(Path.Combine(localAppData, @"Tesseract-OCR\tesseract.exe"));

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }

        return FindOnPath();
    }

    private static string FindOnPath()
    {
        try
        {
            var psi = new ProcessStartInfo("where.exe", "tesseract")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (Process p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(5000))
                {
                    try { p.Kill(); } catch { }
                    return null;
                }
                foreach (string line in output.Replace("\r\n", "\n").Split('\n'))
                {
                    string candidate = line.Trim();
                    if (candidate.Length > 0 && candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                        return candidate;
                }
            }
        }
        catch { }
        return null;
    }

    public static string GetVersionInfo(string tesseractPath)
    {
        try
        {
            var psi = new ProcessStartInfo(tesseractPath, "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (Process p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(10000))
                {
                    try { p.Kill(); } catch { }
                    return "";
                }
                foreach (string line in output.Replace("\r\n", "\n").Split('\n'))
                {
                    if (line.Trim().Length > 0) return line.Trim();
                }
            }
        }
        catch { }
        return "";
    }

    // Runs: tesseract <image> stdout --psm 3 -l <lang>
    // Returns the recognized text; throws when the binary fails or times out.
    public static string RecognizeFile(string tesseractPath, string imagePath, string language)
    {
        if (string.IsNullOrEmpty(tesseractPath)) throw new InvalidOperationException("Tesseract executable not configured.");
        if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath)) throw new FileNotFoundException("Image file not found for OCR: " + imagePath);
        if (string.IsNullOrEmpty(language)) language = DefaultLanguage;

        var psi = new ProcessStartInfo(tesseractPath,
            string.Format("\"{0}\" stdout --psm 3 -l {1}", imagePath, language))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };

        var errBuilder = new StringBuilder();
        using (Process p = new Process())
        {
            p.StartInfo = psi;
            p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data != null) errBuilder.AppendLine(e.Data);
            };
            p.Start();
            p.BeginErrorReadLine();

            string text = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(ProcessTimeoutMs))
            {
                try { p.Kill(); } catch { }
                throw new TimeoutException("Tesseract OCR timed out after " + (ProcessTimeoutMs / 1000) + "s for: " + imagePath);
            }
            if (p.ExitCode != 0)
                throw new InvalidOperationException("Tesseract exited with code " + p.ExitCode.ToString() + ": " + errBuilder.ToString().Trim());

            return text ?? "";
        }
    }
}
