using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

// Pure .NET extraction of the embedded text layer from PDF documents (Volvo EWD
// wiring-diagram books, location-of-part books). No external PDF/OCR libraries are
// used, in line with the project's build constraints:
//   - objects are located by scanning "N G obj ... endobj" regions,
//   - Flate-compressed streams are inflated with DeflateStream (zlib or raw),
//   - page content streams are interpreted with a small tokenizer that understands
//     the text operators (Tj, TJ, ', "), positioning (Td, TD, Tm, T*, TL), font
//     selection (Tf) and Form XObjects invoked via Do,
//   - text is decoded through Type0/CID ToUnicode CMaps (bfchar/bfrange/codespace
//     ranges) or simple-font encodings (WinAnsi via cp1252, Differences glyph names).
//
// The result is plain per-page text that VidaOcrIndexer stores as sidecar files and
// VidaMcp exposes through the OCR MCP tools.

static class PdfTextExtractor
{
    public class PageText
    {
        public int Number;
        public string Text = "";
    }

    private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);
    private static readonly Regex ObjectStartRegex = new Regex(@"(?<!\d)(\d{1,9})\s+(\d{1,5})\s+obj\b", RegexOptions.Compiled);
    private static readonly Regex StreamKeywordRegex = new Regex(@"(?<!end)stream(\r\n|\n|\r)", RegexOptions.Compiled);
    private static readonly Regex CatalogRegex = new Regex(@"/Type\s*/Catalog\b", RegexOptions.Compiled);
    private static readonly Regex PagesTypeRegex = new Regex(@"/Type\s*/Pages\b", RegexOptions.Compiled);
    private static readonly Regex PageTypeRegex = new Regex(@"/Type\s*/Page\b", RegexOptions.Compiled);
    private static readonly Regex KidsRegex = new Regex(@"/Kids\s*\[([^\]]*)\]", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RefPairRegex = new Regex(@"(\d{1,9})\s+\d{1,5}\s+R", RegexOptions.Compiled);
    private static readonly Regex ContentsSingleRegex = new Regex(@"/Contents\s+(\d{1,9})\s+\d{1,5}\s+R", RegexOptions.Compiled);
    private static readonly Regex ContentsArrayRegex = new Regex(@"/Contents\s*\[([^\]]*)\]", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex SubtypeImageRegex = new Regex(@"/Subtype\s*/Image\b", RegexOptions.Compiled);
    private static readonly Regex ObjStmTypeRegex = new Regex(@"/Type\s*/ObjStm\b", RegexOptions.Compiled);
    private static readonly Regex ObjStmHeaderRegex = new Regex(@"^\s*(\d+)\s+(\d+)", RegexOptions.Compiled);

    private static string[] _cp1252Chars;

    private static string[] Cp1252CharsTable
    {
        get
        {
            if (_cp1252Chars == null)
            {
                Encoding enc = Encoding.GetEncoding(1252);
                var table = new string[256];
                for (int b = 0; b < 256; b++) table[b] = enc.GetString(new byte[] { (byte)b });
                _cp1252Chars = table;
            }
            return _cp1252Chars;
        }
    }

    // -------------------------------------------------------------
    // PUBLIC API
    // -------------------------------------------------------------

    public static List<PageText> ExtractFromFile(string pdfPath)
    {
        if (string.IsNullOrEmpty(pdfPath) || !File.Exists(pdfPath))
            throw new FileNotFoundException("PDF file not found: " + pdfPath);
        return ExtractFromBytes(File.ReadAllBytes(pdfPath));
    }

    public static List<PageText> ExtractFromBytes(byte[] pdf)
    {
        var result = new List<PageText>();
        if (pdf == null || pdf.Length == 0) return result;

        Dictionary<int, PdfObj> objects = ScanObjects(pdf);
        if (objects.Count == 0) return result;

        ExtractObjectStreams(objects);

        // Locate the page tree through the catalog; fall back to every /Page object.
        var pageOrder = new List<int>();
        var pageResources = new Dictionary<int, string>();

        int catalogNum = -1;
        foreach (KeyValuePair<int, PdfObj> kv in objects)
        {
            if (CatalogRegex.IsMatch(kv.Value.Dict)) { catalogNum = kv.Key; break; }
        }
        if (catalogNum >= 0)
        {
            Match mp = Regex.Match(objects[catalogNum].Dict, @"/Pages\s+(\d{1,9})\s+\d{1,5}\s+R");
            if (mp.Success) WalkPageTree(objects, int.Parse(mp.Groups[1].Value), null, pageOrder, pageResources, 0);
        }
        if (pageOrder.Count == 0)
        {
            foreach (KeyValuePair<int, PdfObj> kv in objects)
            {
                if (PageTypeRegex.IsMatch(kv.Value.Dict)) pageOrder.Add(kv.Key);
            }
            pageOrder.Sort();
        }

        for (int i = 0; i < pageOrder.Count; i++)
        {
            PdfObj page;
            if (!objects.TryGetValue(pageOrder[i], out page)) continue;

            string resources;
            pageResources.TryGetValue(pageOrder[i], out resources);

            var state = new TextRunState();
            try
            {
                string content = CollectPageContent(objects, page.Dict);
                var fontCache = new Dictionary<string, FontInfo>(StringComparer.Ordinal);
                InterpretContent(content, objects, resources, state, fontCache, 0);
                state.FlushLine();
            }
            catch
            {
                // Keep whatever was parsed before the failure.
            }

            result.Add(new PageText
            {
                Number = i + 1,
                Text = OcrStore.FinalizeText(string.Join("\n", state.Lines.ToArray()))
            });
        }
        return result;
    }

    // -------------------------------------------------------------
    // OBJECT SCANNING
    // -------------------------------------------------------------

    private class PdfObj
    {
        public int Number;
        public string Dict = "";
        public byte[] RawStream;
        public byte[] Data;
        public bool HasFlateFilter;
        public bool Decoded;
    }

    private static Dictionary<int, PdfObj> ScanObjects(byte[] pdf)
    {
        string raw = Latin1.GetString(pdf, 0, pdf.Length);
        var objects = new Dictionary<int, PdfObj>();
        int skipUntil = -1;

        foreach (Match m in ObjectStartRegex.Matches(raw))
        {
            // Ignore candidates that live inside the binary stream of a previous object.
            if (m.Index < skipUntil) continue;

            int num;
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out num)) continue;

            int bodyStart = m.Index + m.Length;
            int endObj = raw.IndexOf("endobj", bodyStart, StringComparison.Ordinal);
            if (endObj < 0) endObj = raw.Length;
            string body = raw.Substring(bodyStart, endObj - bodyStart);
            skipUntil = endObj + 6;

            var obj = new PdfObj { Number = num };

            Match sm = StreamKeywordRegex.Match(body, 0, body.Length);
            if (sm.Success)
            {
                obj.Dict = body.Substring(0, sm.Index);
                int dataStart = bodyStart + sm.Index + sm.Length;
                int endStreamRel = body.IndexOf("endstream", StringComparison.Ordinal);
                if (endStreamRel < 0) endStreamRel = body.Length;
                int dataEnd = bodyStart + endStreamRel;
                // The EOL in front of "endstream" is not part of the stream data.
                if (dataEnd - dataStart >= 2 && raw[dataEnd - 2] == '\r' && raw[dataEnd - 1] == '\n') dataEnd -= 2;
                else if (dataEnd > dataStart && (raw[dataEnd - 1] == '\n' || raw[dataEnd - 1] == '\r')) dataEnd -= 1;

                if (dataEnd > dataStart)
                {
                    obj.RawStream = new byte[dataEnd - dataStart];
                    Buffer.BlockCopy(pdf, dataStart, obj.RawStream, 0, dataEnd - dataStart);
                }
                obj.HasFlateFilter = body.IndexOf("/Filter", StringComparison.Ordinal) >= 0 &&
                                        body.IndexOf("FlateDecode", StringComparison.Ordinal) >= 0;
            }
            else
            {
                obj.Dict = body;
            }

            if (!objects.ContainsKey(num)) objects[num] = obj;
        }
        return objects;
    }

    private static byte[] GetStreamData(PdfObj obj)
    {
        if (obj.Decoded) return obj.Data;
        obj.Decoded = true;
        if (obj.RawStream == null) { obj.Data = new byte[0]; return obj.Data; }
        if (!obj.HasFlateFilter) { obj.Data = obj.RawStream; return obj.Data; }

        byte[] inflated = TryInflate(obj.RawStream, true);
        if (inflated == null) inflated = TryInflate(obj.RawStream, false);
        obj.Data = inflated != null ? inflated : obj.RawStream;
        return obj.Data;
    }

    private static byte[] TryInflate(byte[] data, bool skipZlibHeader)
    {
        try
        {
            int offset = 0;
            if (skipZlibHeader && data.Length > 2) offset = 2;
            using (MemoryStream ms = new MemoryStream(data, offset, data.Length - offset))
            using (DeflateStream ds = new DeflateStream(ms, CompressionMode.Decompress))
            using (MemoryStream outMs = new MemoryStream())
            {
                ds.CopyTo(outMs);
                return outMs.ToArray();
            }
        }
        catch
        {
            return null;
        }
    }

    // PDF >= 1.5 may store most objects inside compressed object streams; inflate
    // them so the page tree and fonts remain reachable.
    private static void ExtractObjectStreams(Dictionary<int, PdfObj> objects)
    {
        var objStms = new List<PdfObj>();
        foreach (KeyValuePair<int, PdfObj> kv in objects)
        {
            if (kv.Value.RawStream != null && ObjStmTypeRegex.IsMatch(kv.Value.Dict)) objStms.Add(kv.Value);
        }

        foreach (PdfObj stm in objStms)
        {
            try
            {
                byte[] streamBytes = GetStreamData(stm);
                string data = Latin1.GetString(streamBytes, 0, streamBytes.Length);
                Match hm = ObjStmHeaderRegex.Match(data);
                if (!hm.Success) continue;

                int count = int.Parse(hm.Groups[1].Value, CultureInfo.InvariantCulture);
                int first = int.Parse(hm.Groups[2].Value, CultureInfo.InvariantCulture);
                if (first <= 0 || first > data.Length || count <= 0 || count > 100000) continue;

                string pairRegion = data.Substring(hm.Index + hm.Length, first - (hm.Index + hm.Length));
                var pairs = new List<int[]>();
                foreach (Match pm in Regex.Matches(pairRegion, @"(\d+)\s+(\d+)"))
                {
                    pairs.Add(new int[]
                    {
                        int.Parse(pm.Groups[1].Value, CultureInfo.InvariantCulture),
                        int.Parse(pm.Groups[2].Value, CultureInfo.InvariantCulture)
                    });
                }

                for (int i = 0; i < pairs.Count; i++)
                {
                    int objNum = pairs[i][0];
                    int bodyStart = first + pairs[i][1];
                    int bodyEnd = (i + 1 < pairs.Count) ? first + pairs[i + 1][1] : data.Length;
                    if (bodyStart < 0 || bodyStart > bodyEnd || bodyEnd > data.Length) continue;

                    if (objects.ContainsKey(objNum)) continue;
                    var embedded = new PdfObj { Number = objNum, Dict = data.Substring(bodyStart, bodyEnd - bodyStart).Trim() };
                    objects[objNum] = embedded;
                }
            }
            catch
            {
                // A malformed object stream simply contributes no objects.
            }
        }
    }

    // -------------------------------------------------------------
    // PAGE TREE
    // -------------------------------------------------------------

    private static void WalkPageTree(Dictionary<int, PdfObj> objects, int num, string inheritedResources,
        List<int> pageOrder, Dictionary<int, string> pageResources, int depth)
    {
        if (depth > 64 || num <= 0) return;
        PdfObj o;
        if (!objects.TryGetValue(num, out o)) return;

        bool isPagesNode = PagesTypeRegex.IsMatch(o.Dict) ||
            (KidsRegex.IsMatch(o.Dict) && !PageTypeRegex.IsMatch(o.Dict) && !ContentsSingleRegex.IsMatch(o.Dict));

        if (isPagesNode)
        {
            string res = ResolveDictText(objects, o.Dict, "/Resources", inheritedResources);
            Match mk = KidsRegex.Match(o.Dict);
            if (!mk.Success) return;
            foreach (Match rm in RefPairRegex.Matches(mk.Groups[1].Value))
            {
                WalkPageTree(objects, int.Parse(rm.Groups[1].Value, CultureInfo.InvariantCulture), res, pageOrder, pageResources, depth + 1);
            }
        }
        else if (PageTypeRegex.IsMatch(o.Dict) || ContentsSingleRegex.IsMatch(o.Dict) || ContentsArrayRegex.IsMatch(o.Dict))
        {
            pageOrder.Add(num);
            pageResources[num] = ResolveDictText(objects, o.Dict, "/Resources", inheritedResources);
        }
    }

    private static string CollectPageContent(Dictionary<int, PdfObj> objects, string pageDict)
    {
        Match m = ContentsSingleRegex.Match(pageDict);
        if (m.Success)
        {
            PdfObj o;
            if (objects.TryGetValue(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out o))
            {
                byte[] data = GetStreamData(o);
                return Latin1.GetString(data, 0, data.Length);
            }
            return "";
        }

        Match ma = ContentsArrayRegex.Match(pageDict);
        if (ma.Success)
        {
            var sb = new StringBuilder();
            foreach (Match rm in RefPairRegex.Matches(ma.Groups[1].Value))
            {
                PdfObj o;
                if (objects.TryGetValue(int.Parse(rm.Groups[1].Value, CultureInfo.InvariantCulture), out o))
                {
                    byte[] data = GetStreamData(o);
                    sb.Append(Latin1.GetString(data, 0, data.Length));
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }
        return "";
    }

    // -------------------------------------------------------------
    // RESOURCE / FONT RESOLUTION
    // -------------------------------------------------------------

    private static bool TryFindInlineDict(string text, string key, out string dictBody)
    {
        dictBody = null;
        if (string.IsNullOrEmpty(text)) return false;
        Match km = Regex.Match(text, Regex.Escape(key) + @"(?![A-Za-z0-9_])");
        if (!km.Success) return false;

        int p = km.Index + km.Length;
        while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
        if (p + 1 >= text.Length || text[p] != '<' || text[p + 1] != '<') return false;

        int start = p + 2;
        int depth = 1;
        int q = start;
        while (q < text.Length && depth > 0)
        {
            if (text[q] == '<' && q + 1 < text.Length && text[q + 1] == '<') { depth++; q += 2; continue; }
            if (text[q] == '>' && q + 1 < text.Length && text[q + 1] == '>') { depth--; q += 2; continue; }
            q++;
        }
        if (depth != 0) return false;
        dictBody = q - 2 >= start ? text.Substring(start, q - 2 - start) : "";
        return true;
    }

    private static string ResolveDictText(Dictionary<int, PdfObj> objects, string dict, string key, string inherited)
    {
        string inlineBody;
        if (TryFindInlineDict(dict, key, out inlineBody)) return inlineBody;

        Match m = Regex.Match(dict, Regex.Escape(key) + @"\s+(\d{1,9})\s+\d{1,5}\s+R");
        if (m.Success)
        {
            PdfObj o;
            if (objects.TryGetValue(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out o)) return o.Dict;
        }
        return inherited;
    }

    private static Dictionary<string, int> ParseRefMap(string dictBody)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(dictBody)) return map;
        foreach (Match m in Regex.Matches(dictBody, @"/([^\s/<>\[\](){}]+)\s+(\d{1,9})\s+\d{1,5}\s+R"))
        {
            if (!map.ContainsKey(m.Groups[1].Value)) map[m.Groups[1].Value] = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        return map;
    }

    private class FontInfo
    {
        public string Name = "";
        public string Subtype = "";
        public bool TwoByte;
        public readonly Dictionary<int, string> Map1 = new Dictionary<int, string>();
        public readonly Dictionary<int, string> Map2 = new Dictionary<int, string>();
        public readonly Dictionary<int, string> DiffMap = new Dictionary<int, string>();
    }

    private static FontInfo GetCachedFont(Dictionary<string, FontInfo> cache, Dictionary<int, PdfObj> objects,
        string resourcesDict, string fontName)
    {
        FontInfo cached;
        if (cache.TryGetValue(fontName, out cached)) return cached;
        FontInfo font = ResolveFont(objects, resourcesDict, fontName);
        cache[fontName] = font;
        return font;
    }

    private static FontInfo ResolveFont(Dictionary<int, PdfObj> objects, string resourcesDict, string fontName)
    {
        if (string.IsNullOrEmpty(resourcesDict)) return null;
        string fontDictBody;
        if (!TryFindInlineDict(resourcesDict, "/Font", out fontDictBody)) return null;

        var map = ParseRefMap(fontDictBody);
        int num;
        if (!map.TryGetValue(fontName, out num)) return null;
        PdfObj fo;
        if (!objects.TryGetValue(num, out fo)) return null;

        var font = new FontInfo { Name = fontName };
        Match sm = Regex.Match(fo.Dict, @"/Subtype\s*/([A-Za-z0-9+#_-]+)");
        if (sm.Success) font.Subtype = sm.Groups[1].Value;

        Match tm = Regex.Match(fo.Dict, @"/ToUnicode\s+(\d{1,9})\s+\d{1,5}\s+R");
        if (tm.Success)
        {
            PdfObj tuObj;
            if (objects.TryGetValue(int.Parse(tm.Groups[1].Value, CultureInfo.InvariantCulture), out tuObj))
            {
                byte[] tuData = GetStreamData(tuObj);
                ParseToUnicode(Latin1.GetString(tuData, 0, tuData.Length), font);
            }
        }

        if (font.Subtype == "Type0") font.TwoByte = true;
        if (font.Map1.Count == 0 && font.Map2.Count == 0) ParseDifferences(fo.Dict, font);
        return font;
    }

    private static void ParseToUnicode(string cmap, FontInfo font)
    {
        if (string.IsNullOrEmpty(cmap)) return;

        // Code-space ranges decide whether character codes are 1 or 2 bytes wide.
        Match csr = Regex.Match(cmap, @"begincodespacerange(.*?)endcodespacerange", RegexOptions.Singleline);
        if (csr.Success)
        {
            var codes = new List<string>();
            foreach (Match hm in Regex.Matches(csr.Groups[1].Value, @"<\s*([0-9a-fA-F]+)\s*>"))
                codes.Add(hm.Groups[1].Value);
            if (codes.Count >= 1 && codes[0].Length >= 4) font.TwoByte = true;
        }

        foreach (Match block in Regex.Matches(cmap, @"beginbfchar(.*?)endbfchar", RegexOptions.Singleline))
        {
            foreach (Match pair in Regex.Matches(block.Groups[1].Value, @"<\s*([0-9a-fA-F]+)\s*>\s*<\s*([0-9a-fA-F]+)\s*>"))
            {
                string unicode = DecodeUtf16Hex(pair.Groups[2].Value);
                if (unicode == null) continue;
                AddCodeMapping(font, pair.Groups[1].Value, unicode);
            }
        }

        foreach (Match block in Regex.Matches(cmap, @"beginbfrange(.*?)endbfrange", RegexOptions.Singleline))
        {
            ParseBfRange(block.Groups[1].Value, font);
        }
    }

    private static void AddCodeMapping(FontInfo font, string srcHex, string unicode)
    {
        string h = NormalizeHex(srcHex);
        if (h.Length == 0) return;
        if (h.Length % 2 != 0) h = "0" + h;
        int byteLen = h.Length / 2;
        long code = HexToLong(h);
        if (code < 0) return;
        if (byteLen == 1) font.Map1[(int)code] = unicode;
        else if (byteLen == 2) { font.Map2[(int)code] = unicode; font.TwoByte = true; }
    }

    private static void ParseBfRange(string body, FontInfo font)
    {
        // Tokens: hex strings plus bracket markers, in order.
        var tokens = new List<string>();
        foreach (Match m in Regex.Matches(body, @"<\s*([0-9a-fA-F]+)\s*>|\[|\]"))
        {
            if (m.Groups[1].Success) tokens.Add("hex:" + m.Groups[1].Value);
            else tokens.Add(m.Value);
        }

        int ti = 0;
        while (ti + 2 < tokens.Count)
        {
            if (!tokens[ti].StartsWith("hex:") || !tokens[ti + 1].StartsWith("hex:")) { ti++; continue; }
            string startHex = tokens[ti].Substring(4);
            string endHex = tokens[ti + 1].Substring(4);
            long start = HexToLong(NormalizeHex(startHex));
            long end = HexToLong(NormalizeHex(endHex));
            ti += 2;
            if (start < 0 || end < start || end - start > 100000) continue;

            int codeByteLen = NormalizeHex(startHex).Length / 2;

            if (ti < tokens.Count && tokens[ti] == "[")
            {
                ti++;
                var dsts = new List<string>();
                while (ti < tokens.Count && tokens[ti] != "]")
                {
                    if (tokens[ti].StartsWith("hex:")) dsts.Add(DecodeUtf16Hex(tokens[ti].Substring(4)));
                    ti++;
                }
                if (ti < tokens.Count) ti++; // consume ']'
                for (long code = start; code <= end; code++)
                {
                    int idx = (int)(code - start);
                    if (idx >= dsts.Count) break;
                    string u = dsts[idx];
                    if (u == null) continue;
                    if (codeByteLen == 1) font.Map1[(int)code] = u;
                    else if (codeByteLen == 2) { font.Map2[(int)code] = u; font.TwoByte = true; }
                }
            }
            else if (ti < tokens.Count && tokens[ti].StartsWith("hex:"))
            {
                string dstBaseHex = tokens[ti].Substring(4);
                ti++;
                byte[] baseBytes = HexToBytes(NormalizeHex(dstBaseHex));
                if (baseBytes.Length < 2 || baseBytes.Length % 2 != 0) continue;
                for (long code = start; code <= end; code++)
                {
                    byte[] mapped = (byte[])baseBytes.Clone();
                    int lastUnit = ((mapped[mapped.Length - 2] << 8) | mapped[mapped.Length - 1]) + (int)(code - start);
                    if (lastUnit > 0xFFFF || lastUnit < 0) lastUnit = 0xFFFD;
                    mapped[mapped.Length - 2] = (byte)((lastUnit >> 8) & 0xFF);
                    mapped[mapped.Length - 1] = (byte)(lastUnit & 0xFF);
                    string u = Encoding.BigEndianUnicode.GetString(mapped);
                    if (codeByteLen == 1) font.Map1[(int)code] = u;
                    else if (codeByteLen == 2) { font.Map2[(int)code] = u; font.TwoByte = true; }
                }
            }
            else
            {
                // Unexpected entry shape; skip one token and keep scanning.
                ti++;
            }
        }
    }

    private static void ParseDifferences(string fontDict, FontInfo font)
    {
        Match dm = Regex.Match(fontDict, @"/Differences\s*\[([^\]]*)\]", RegexOptions.Singleline);
        if (!dm.Success) return;

        int currentByte = -1;
        foreach (Match m in Regex.Matches(dm.Groups[1].Value, @"(\d+)|/([^\s/\[\]()<>]+)"))
        {
            if (m.Groups[1].Success)
            {
                currentByte = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            }
            else if (m.Groups[2].Success && currentByte >= 0 && currentByte <= 255)
            {
                string glyph = m.Groups[2].Value;
                string unicode;
                if (glyph.Length == 1) unicode = glyph;
                else if (GlyphNameMap.TryGetValue(glyph, out unicode)) { /* mapped */ }
                else continue;
                font.DiffMap[currentByte] = unicode;
            }
        }
    }

    private static readonly Dictionary<string, string> GlyphNameMap = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { "space", " " }, { "exclam", "!" }, { "quotedbl", "\"" }, { "numbersign", "#" }, { "dollar", "$" },
        { "percent", "%" }, { "ampersand", "&" }, { "quotesingle", "'" }, { "parenleft", "(" }, { "parenright", ")" },
        { "asterisk", "*" }, { "plus", "+" }, { "comma", "," }, { "hyphen", "-" }, { "period", "." }, { "slash", "/" },
        { "colon", ":" }, { "semicolon", ";" }, { "less", "<" }, { "equal", "=" }, { "greater", ">" }, { "question", "?" },
        { "at", "@" }, { "bracketleft", "[" }, { "backslash", "\\" }, { "bracketright", "]" }, { "asciicircum", "^" },
        { "underscore", "_" }, { "grave", "`" }, { "braceleft", "{" }, { "bar", "|" }, { "braceright", "}" },
        { "asciitilde", "~" }, { "quotedblleft", "\u201C" }, { "quotedblright", "\u201D" }, { "quoteleft", "\u2018" },
        { "quoteright", "\u2019" }, { "quotedblbase", "\u201E" }, { "quotesinglbase", "\u201A" },
        { "endash", "\u2013" }, { "emdash", "\u2014" }, { "bullet", "\u2022" }, { "softhyphen", "-" },
        { "minus", "\u2212" }, { "plusminus", "\u00B1" }, { "multiply", "\u00D7" }, { "divide", "\u00F7" },
        { "degree", "\u00B0" }, { "periodcentered", "\u00B7" }, { "currency", "\u00A4" }, { "sterling", "\u00A3" },
        { "yen", "\u00A5" }, { "euro", "\u20AC" }, { "fi", "fi" }, { "fl", "fl" }, { "dotlessi", "i" },
        { "OE", "\u0152" }, { "oe", "\u0153" }, { "guillemotleft", "\u00AB" }, { "guillemotright", "\u00BB" },
        { "guilsinglleft", "\u2039" }, { "guilsinglright", "\u203A" }, { "minute", "\u2032" }, { "second", "\u2033" },
        { "exclamdown", "\u00A1" }, { "questiondown", "\u00BF" }, { "onehalf", "\u00BD" }, { "onequarter", "\u00BC" },
        { "threequarters", "\u00BE" }, { "fraction", "\u00C6" }, { "oneeighth", "\u215B" }, { "threeeighths", "\u215C" },
        { "fiveeighths", "\u215D" }, { "seveneighths", "\u215E" }, { "agger", "\u00AF" }, { "tilde", "\u02DC" },
        { "dieresis", "\u00A8" }, { "cedilla", "\u00B8" }, { "ring", "\u02DA" }, { "acute", "\u00B4" },
        { "uni00A0", "\u00A0" }, { "nbspace", "\u00A0" }
    };

    // -------------------------------------------------------------
    // TEXT DECODING
    // -------------------------------------------------------------

    private static string NormalizeHex(string hex)
    {
        if (string.IsNullOrEmpty(hex)) return "";
        var sb = new StringBuilder(hex.Length);
        foreach (char c in hex)
        {
            if (char.IsWhiteSpace(c)) continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static long HexToLong(string hex)
    {
        hex = NormalizeHex(hex);
        if (hex.Length == 0 || hex.Length > 15) return -1;
        long value = 0;
        foreach (char c in hex)
        {
            int digit;
            if (c >= '0' && c <= '9') digit = c - '0';
            else if (c >= 'a' && c <= 'f') digit = c - 'a' + 10;
            else if (c >= 'A' && c <= 'F') digit = c - 'A' + 10;
            else return -1;
            value = value * 16 + digit;
        }
        return value;
    }

    private static byte[] HexToBytes(string hex)
    {
        hex = NormalizeHex(hex);
        if (hex.Length % 2 != 0) hex = "0" + hex;
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            long v = HexToLong(hex.Substring(i * 2, 2));
            bytes[i] = v >= 0 ? (byte)v : (byte)0;
        }
        return bytes;
    }

    private static string DecodeUtf16Hex(string hex)
    {
        hex = NormalizeHex(hex);
        if (hex.Length == 0) return null;
        if (hex.Length % 2 != 0) hex = "0" + hex;
        try
        {
            return Encoding.BigEndianUnicode.GetString(HexToBytes(hex));
        }
        catch
        {
            return null;
        }
    }

    private static string DecodeText(FontInfo font, string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        if (font == null) return DecodeCp1252(raw);

        if (font.Map2.Count > 0)
        {
            var sb = new StringBuilder(raw.Length);
            int i = 0;
            while (i < raw.Length)
            {
                int b0 = raw[i];
                if (i + 1 < raw.Length)
                {
                    string u2;
                    if (font.Map2.TryGetValue(b0 * 256 + raw[i + 1], out u2))
                    {
                        sb.Append(u2);
                        i += 2;
                        continue;
                    }
                }
                string u1;
                if (font.Map1.TryGetValue(b0, out u1))
                {
                    sb.Append(u1);
                    i += 1;
                    continue;
                }
                // Unknown code: keep printable ASCII, drop everything else.
                if (b0 < 128) sb.Append((char)b0);
                i += 1;
            }
            return sb.ToString();
        }

        if (font.Map1.Count > 0)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                string u;
                if (font.Map1.TryGetValue(c, out u)) sb.Append(u);
                else sb.Append(Cp1252CharsTable[c]);
            }
            return sb.ToString();
        }

        if (font.DiffMap.Count > 0)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                string u;
                if (font.DiffMap.TryGetValue(c, out u)) sb.Append(u);
                else sb.Append(Cp1252CharsTable[c]);
            }
            return sb.ToString();
        }

        return DecodeCp1252(raw);
    }

    private static string DecodeCp1252(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw) sb.Append(Cp1252CharsTable[c]);
        return sb.ToString();
    }

    // -------------------------------------------------------------
    // CONTENT STREAM INTERPRETER
    // -------------------------------------------------------------

    private sealed class OpTok { public readonly string Value; public OpTok(string v) { Value = v; } }
    private sealed class StrTok { public readonly string Value; public StrTok(string v) { Value = v; } }
    private sealed class NameTok { public readonly string Value; public NameTok(string v) { Value = v; } }
    private sealed class RefTok { public readonly int Number; public RefTok(int n) { Number = n; } }
    private sealed class DictTok { }

    private class TextRunState
    {
        public FontInfo Font;
        public readonly StringBuilder Line = new StringBuilder();
        public readonly List<string> Lines = new List<string>();
        public double Tx;
        public double Ty;
        public bool HasY;
        public double LastY;
        public double Leading;

        public void FlushLine()
        {
            string t = Line.ToString().Trim();
            if (t.Length > 0) Lines.Add(t);
            Line.Clear();
        }

        public void MoveY(double newY, bool relative)
        {
            double target = relative ? Ty + newY : newY;
            if (HasY && Math.Abs(target - LastY) > 2.0) FlushLine();
            Ty = target;
            LastY = target;
            HasY = true;
        }
    }

    private class Tokenizer
    {
        private readonly string _s;
        private int _pos;

        public Tokenizer(string s) { _s = s ?? ""; _pos = 0; }

        public object Next()
        {
            while (true)
            {
                SkipWsAndComments();
                if (_pos >= _s.Length) return null;
                char c = _s[_pos];

                if (c == '[') { _pos++; return ParseArray(); }
                if (c == '(') return new StrTok(ParseLiteralString());
                if (c == '<')
                {
                    if (_pos + 1 < _s.Length && _s[_pos + 1] == '<') { SkipBalancedDict(); return new DictTok(); }
                    return new StrTok(ParseHexString());
                }
                if (c == '/') { _pos++; return new NameTok(ParseName()); }
                if (c == ']' || c == ')' || c == '}' || c == '{' || c == '>' || c == '%')
                {
                    _pos++; // stray delimiter
                    continue;
                }

                int start = _pos;
                while (_pos < _s.Length && !IsDelimiter(_s[_pos])) _pos++;
                string tok = _s.Substring(start, _pos - start);
                if (tok.Length == 0) { _pos++; continue; }

                double d;
                if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                {
                    // Indirect-reference lookahead: "<num> <gen> R".
                    int save = _pos;
                    SkipWsAndComments();
                    int genStart = _pos;
                    while (_pos < _s.Length && char.IsDigit(_s[_pos])) _pos++;
                    if (_pos > genStart)
                    {
                        SkipWsAndComments();
                        if (_pos < _s.Length && _s[_pos] == 'R' && (_pos + 1 >= _s.Length || IsDelimiter(_s[_pos + 1])))
                        {
                            _pos++;
                            return new RefTok(d >= int.MaxValue ? int.MaxValue : (int)d);
                        }
                    }
                    _pos = save;
                    return d;
                }
                return new OpTok(tok);
            }
        }

        private void SkipWsAndComments()
        {
            while (_pos < _s.Length)
            {
                char c = _s[_pos];
                if (c == '%')
                {
                    while (_pos < _s.Length && _s[_pos] != '\n') _pos++;
                }
                else if (char.IsWhiteSpace(c)) _pos++;
                else break;
            }
        }

        private static bool IsDelimiter(char c)
        {
            switch (c)
            {
                case '(': case ')': case '<': case '>': case '[': case ']':
                case '{': case '}': case '/': case '%':
                    return true;
            }
            return char.IsWhiteSpace(c);
        }

        private string ParseLiteralString()
        {
            _pos++; // consume '('
            var sb = new StringBuilder();
            int depth = 1;
            while (_pos < _s.Length)
            {
                char c = _s[_pos];
                if (c == '\\')
                {
                    _pos++;
                    if (_pos >= _s.Length) break;
                    char e = _s[_pos];
                    switch (e)
                    {
                        case 'n': sb.Append('\n'); _pos++; break;
                        case 'r': sb.Append('\r'); _pos++; break;
                        case 't': sb.Append('\t'); _pos++; break;
                        case 'b': sb.Append('\b'); _pos++; break;
                        case 'f': sb.Append('\f'); _pos++; break;
                        case '\\': sb.Append('\\'); _pos++; break;
                        case '(': sb.Append('('); _pos++; break;
                        case ')': sb.Append(')'); _pos++; break;
                        case '\r':
                            _pos++;
                            if (_pos < _s.Length && _s[_pos] == '\n') _pos++;
                            break;
                        case '\n': _pos++; break;
                        default:
                            if (e >= '0' && e <= '7')
                            {
                                int oct = e - '0';
                                _pos++;
                                int digits = 1;
                                while (digits < 3 && _pos < _s.Length && _s[_pos] >= '0' && _s[_pos] <= '7')
                                {
                                    oct = oct * 8 + (_s[_pos] - '0');
                                    _pos++;
                                    digits++;
                                }
                                sb.Append((char)(oct & 0xFF));
                            }
                            else { sb.Append(e); _pos++; }
                            break;
                    }
                    continue;
                }
                if (c == '(') { depth++; sb.Append(c); _pos++; continue; }
                if (c == ')')
                {
                    depth--;
                    _pos++;
                    if (depth == 0) break;
                    sb.Append(c);
                    continue;
                }
                sb.Append(c);
                _pos++;
            }
            return sb.ToString();
        }

        private string ParseHexString()
        {
            _pos++; // consume '<'
            var hex = new StringBuilder();
            while (_pos < _s.Length && _s[_pos] != '>')
            {
                if (!char.IsWhiteSpace(_s[_pos])) hex.Append(_s[_pos]);
                _pos++;
            }
            if (_pos < _s.Length) _pos++; // consume '>'

            string h = hex.ToString();
            if (h.Length % 2 != 0) h += "0";
            var sb = new StringBuilder(h.Length / 2);
            for (int i = 0; i < h.Length; i += 2)
            {
                int b;
                if (!int.TryParse(h.Substring(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) b = 0;
                sb.Append((char)b);
            }
            return sb.ToString();
        }

        private string ParseName()
        {
            var sb = new StringBuilder();
            while (_pos < _s.Length && !IsDelimiter(_s[_pos]))
            {
                char c = _s[_pos];
                if (c == '#' && _pos + 2 < _s.Length)
                {
                    int v;
                    if (int.TryParse(_s.Substring(_pos + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v))
                    {
                        sb.Append((char)v);
                        _pos += 3;
                        continue;
                    }
                }
                sb.Append(c);
                _pos++;
            }
            return sb.ToString();
        }

        private List<object> ParseArray()
        {
            var list = new List<object>();
            while (true)
            {
                SkipWsAndComments();
                if (_pos >= _s.Length) break;
                if (_s[_pos] == ']') { _pos++; break; }
                object tok = Next();
                if (tok == null) break;
                list.Add(tok);
                if (list.Count > 4096) break;
            }
            return list;
        }

        private void SkipBalancedDict()
        {
            int depth = 0;
            while (_pos < _s.Length)
            {
                char c = _s[_pos];
                if (c == '<')
                {
                    if (_pos + 1 < _s.Length && _s[_pos + 1] == '<') { depth++; _pos += 2; continue; }
                    while (_pos < _s.Length && _s[_pos] != '>') _pos++;
                    if (_pos < _s.Length) _pos++;
                    continue;
                }
                if (c == '>')
                {
                    if (_pos + 1 < _s.Length && _s[_pos + 1] == '>')
                    {
                        depth--;
                        _pos += 2;
                        if (depth <= 0) return;
                        continue;
                    }
                    _pos++;
                    continue;
                }
                if (c == '(') { SkipLiteralRaw(); continue; }
                _pos++;
            }
        }

        private void SkipLiteralRaw()
        {
            _pos++; // consume '('
            int depth = 1;
            while (_pos < _s.Length && depth > 0)
            {
                char c = _s[_pos];
                if (c == '\\') { _pos += 2; continue; }
                if (c == '(') depth++;
                else if (c == ')') depth--;
                _pos++;
            }
        }
    }

    private static double AsDouble(object operand)
    {
        if (operand is double) return (double)operand;
        string s = operand as string;
        if (s != null)
        {
            double d;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        }
        return 0.0;
    }

    private static void InterpretContent(string content, Dictionary<int, PdfObj> objects, string resourcesDict,
        TextRunState state, Dictionary<string, FontInfo> fontCache, int depth)
    {
        if (string.IsNullOrEmpty(content)) return;
        var tokenizer = new Tokenizer(content);
        var operands = new List<object>();

        while (true)
        {
            object tok = tokenizer.Next();
            if (tok == null) break;

            if (tok is OpTok)
            {
                string op = ((OpTok)tok).Value;
                DispatchOperator(op, operands, objects, resourcesDict, state, fontCache, depth);
                operands.Clear();
                continue;
            }

            operands.Add(tok);
            if (operands.Count > 64) operands.RemoveAt(0);
        }
    }

    private static void DispatchOperator(string op, List<object> operands, Dictionary<int, PdfObj> objects,
        string resourcesDict, TextRunState state, Dictionary<string, FontInfo> fontCache, int depth)
    {
        switch (op)
        {
            case "BT":
                state.Line.Clear();
                state.HasY = false;
                break;

            case "ET":
                state.FlushLine();
                break;

            case "Tf":
                if (operands.Count >= 2)
                {
                    NameTok nt = operands[operands.Count - 2] as NameTok;
                    if (nt != null) state.Font = GetCachedFont(fontCache, objects, resourcesDict, nt.Value);
                }
                break;

            case "Td":
                if (operands.Count >= 2)
                {
                    state.Tx = AsDouble(operands[operands.Count - 2]);
                    state.MoveY(AsDouble(operands[operands.Count - 1]), true);
                }
                break;

            case "TD":
                if (operands.Count >= 2)
                {
                    state.Leading = -AsDouble(operands[operands.Count - 1]);
                    state.Tx = AsDouble(operands[operands.Count - 2]);
                    state.MoveY(AsDouble(operands[operands.Count - 1]), true);
                }
                break;

            case "Tm":
                if (operands.Count >= 6)
                {
                    state.Tx = AsDouble(operands[operands.Count - 2]);
                    state.MoveY(AsDouble(operands[operands.Count - 1]), false);
                }
                break;

            case "T*":
                state.MoveY(-state.Leading, true);
                break;

            case "TL":
                if (operands.Count >= 1) state.Leading = AsDouble(operands[operands.Count - 1]);
                break;

            case "Tj":
                if (operands.Count >= 1)
                {
                    StrTok st = operands[operands.Count - 1] as StrTok;
                    if (st != null) state.Line.Append(DecodeText(state.Font, st.Value));
                }
                break;

            case "'":
                state.FlushLine();
                state.MoveY(-state.Leading, true);
                if (operands.Count >= 1)
                {
                    StrTok st = operands[operands.Count - 1] as StrTok;
                    if (st != null) state.Line.Append(DecodeText(state.Font, st.Value));
                }
                break;

            case "\"":
                state.FlushLine();
                state.MoveY(-state.Leading, true);
                if (operands.Count >= 1)
                {
                    StrTok st = operands[operands.Count - 1] as StrTok;
                    if (st != null) state.Line.Append(DecodeText(state.Font, st.Value));
                }
                break;

            case "TJ":
                if (operands.Count >= 1)
                {
                    List<object> arr = operands[operands.Count - 1] as List<object>;
                    if (arr != null)
                    {
                        foreach (object item in arr)
                        {
                            StrTok st = item as StrTok;
                            if (st != null)
                            {
                                state.Line.Append(DecodeText(state.Font, st.Value));
                                continue;
                            }
                            if (item is double)
                            {
                                double kern = (double)item;
                                // A large negative kerning adjustment reads as a word space.
                                if (kern <= -120.0 && state.Line.Length > 0)
                                {
                                    char last = state.Line[state.Line.Length - 1];
                                    if (last != ' ') state.Line.Append(' ');
                                }
                            }
                        }
                    }
                }
                break;

            case "Do":
                if (depth < 3 && operands.Count >= 1)
                {
                    NameTok nt = operands[operands.Count - 1] as NameTok;
                    if (nt != null && !string.IsNullOrEmpty(resourcesDict))
                    {
                        string xobjBody;
                        if (TryFindInlineDict(resourcesDict, "/XObject", out xobjBody))
                        {
                            var map = ParseRefMap(xobjBody);
                            int xNum;
                            PdfObj xo;
                            if (map.TryGetValue(nt.Value, out xNum) && objects.TryGetValue(xNum, out xo) &&
                                !SubtypeImageRegex.IsMatch(xo.Dict))
                            {
                                byte[] data = GetStreamData(xo);
                                string inner = Latin1.GetString(data, 0, data.Length);
                                string innerRes = ResolveDictText(objects, xo.Dict, "/Resources", resourcesDict);
                                InterpretContent(inner, objects, innerRes, state, fontCache, depth + 1);
                            }
                        }
                    }
                }
                break;

            default:
                // q Q cm W n m l c re h B B* b b* f f* S s etc. carry no extractable text.
                break;
        }
    }
}
