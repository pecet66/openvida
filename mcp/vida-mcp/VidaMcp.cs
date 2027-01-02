using System;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Web.Script.Serialization;

class VidaMcpServer
{
    private static readonly JavaScriptSerializer _json = new JavaScriptSerializer();
    private const string ConnStr = "Server=127.0.0.1,1433;User Id=ASUser;Password=GunnarS3g3;Database=master;TrustServerCertificate=True;";
    private const string EpcConnStr = "Server=127.0.0.1,1433;User Id=ASUser;Password=GunnarS3g3;Database=EPC;TrustServerCertificate=True;";
    private const string PipeName = "openvida_rpc";
    private static string _lastIpcError = "";

    static void Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(false);

        string line;
        while ((line = Console.ReadLine()) != null)
        {
            line = line.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            try
            {
                var req = _json.Deserialize<Dictionary<string, object>>(line);
                if (req == null) continue;

                ProcessRequest(req);
            }
            catch (Exception ex)
            {
                SendError(null, -32603, "Internal error: " + ex.Message);
            }
        }
    }

    private static void ProcessRequest(Dictionary<string, object> req)
    {
        object id = req.ContainsKey("id") ? req["id"] : null;
        string method = req.ContainsKey("method") ? req["method"] as string : "";

        if (method == "initialize")
        {
            var result = new Dictionary<string, object>
            {
                { "protocolVersion", "2024-11-05" },
                { "capabilities", new Dictionary<string, object> { { "tools", new Dictionary<string, object>() } } },
                { "serverInfo", new Dictionary<string, object> { { "name", "vida-mcp" }, { "version", AppVersion.Version } } }
            };
            SendResult(id, result);
        }
        else if (method == "notifications/initialized")
        {
        }
        else if (method == "tools/list")
        {
            var tools = GetToolsDefinition();
            var result = new Dictionary<string, object> { { "tools", tools } };
            SendResult(id, result);
        }
        else if (method == "tools/call")
        {
            var paramsObj = req.ContainsKey("params") ? req["params"] as Dictionary<string, object> : null;
            string toolName = paramsObj != null && paramsObj.ContainsKey("name") ? paramsObj["name"] as string : "";
            var arguments = paramsObj != null && paramsObj.ContainsKey("arguments") ? paramsObj["arguments"] as Dictionary<string, object> : new Dictionary<string, object>();

            try
            {
                string textResult = ExecuteTool(toolName, arguments ?? new Dictionary<string, object>());
                var content = new List<object>
                {
                    new Dictionary<string, object> { { "type", "text" }, { "text", textResult } }
                };
                var result = new Dictionary<string, object> { { "content", content } };
                SendResult(id, result);
            }
            catch (Exception ex)
            {
                var content = new List<object>
                {
                    new Dictionary<string, object> { { "type", "text" }, { "text", "Error executing " + toolName + ": " + ex.Message } }
                };
                var result = new Dictionary<string, object> { { "content", content }, { "isError", true } };
                SendResult(id, result);
            }
        }
        else
        {
            if (id != null)
            {
                SendError(id, -32601, "Method not found: " + method);
            }
        }
    }

    private static List<object> GetToolsDefinition()
    {
        var list = new List<object>();

        // 1. dice_status
        list.Add(new Dictionary<string, object>
        {
            { "name", "dice_status" },
            { "description", "Checks Volvo DiCE adapter connection, real-time vehicle battery voltage (mV and V), ignition key position, and profile via OpenVIDA." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>() }
                }
            }
        });

        // 2. scan_network
        list.Add(new Dictionary<string, object>
        {
            { "name", "scan_network" },
            { "description", "Scans high-speed (HS-CAN) and low-speed (LS-CAN) buses for all responding Electronic Control Units (ECM, TCM, BCM, CEM, DIM, CCM, REM, etc.) via OpenVIDA." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>() }
                }
            }
        });

        // 3. read_active_dtcs
        list.Add(new Dictionary<string, object>
        {
            { "name", "read_active_dtcs" },
            { "description", "Reads currently active Diagnostic Trouble Codes (DTCs), fault states (Permanent/Intermittent), and ECU sources directly from the vehicle via OpenVIDA." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>() }
                }
            }
        });

        // 3b. clear_dtcs
        list.Add(new Dictionary<string, object>
        {
            { "name", "clear_dtcs" },
            { "description", "Clears Diagnostic Trouble Codes (DTCs) across all ECUs (or a specified ECU) over Volvo DiCE J2534 CAN, verifies battery voltage, cycles module state, and executes post-clear verification readout." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "ecu", new Dictionary<string, object> { { "type", "string" }, { "description", "Target ECU abbreviation (default: 'ALL', or specific ECU like 'ECM', 'BCM', 'CCM')." } } },
                            { "force", new Dictionary<string, object> { { "type", "boolean" }, { "description", "Bypass interactive confirmation prompt and execute directly (default: true)." } } }
                        }
                    }
                }
            }
        });

        // 4. read_parameters
        list.Add(new Dictionary<string, object>
        {
            { "name", "read_parameters" },
            { "description", "Reads real-time ECU live parameters (Engine RPM, Coolant Temp, Mass Air Flow, Battery Voltage, Damper positions, etc.) via OpenVIDA." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "ecu", new Dictionary<string, object> { { "type", "string" }, { "description", "Target ECU abbreviation (default: 'ECM', or 'CCM', 'BCM', 'CEM')." } } }
                        }
                    }
                }
            }
        });

        // 5. lookup_dtc
        list.Add(new Dictionary<string, object>
        {
            { "name", "lookup_dtc" },
            { "description", "Searches the Volvo VIDA factory knowledge base for Diagnostic Trouble Codes (DTCs), returning ECU name, fault status, conditions, and descriptions (works offline)." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "code", new Dictionary<string, object> { { "type", "string" }, { "description", "DTC code to lookup (e.g. 'ECM-2000', 'ABS-0077', 'CCM-0070', 'CEM-1A53', or keywords like 'battery', 'alternator')." } } },
                            { "language", new Dictionary<string, object> { { "type", "string" }, { "description", "Language code (default: 'en-US', or 'sv-SE')." } } }
                        }
                    },
                    { "required", new string[] { "code" } }
                }
            }
        });

        // 6. search_repair_manual
        list.Add(new Dictionary<string, object>
        {
            { "name", "search_repair_manual" },
            { "description", "Searches the official Volvo workshop service and repair manuals for procedures, diagnostics, component replacement, and overhaul instructions (works offline)." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "query", new Dictionary<string, object> { { "type", "string" }, { "description", "Search keywords (e.g. 'alternator replacing', 'timing belt', 'throttle adaptation', 'battery replacement')." } } },
                            { "limit", new Dictionary<string, object> { { "type", "integer" }, { "description", "Maximum number of document summaries to return (default 5)." } } }
                        }
                    },
                    { "required", new string[] { "query" } }
                }
            }
        });

        // 7. get_repair_document
        list.Add(new Dictionary<string, object>
        {
            { "name", "get_repair_document" },
            { "description", "Retrieves the full text, step-by-step repair instructions, specifications, tightening torques, and warnings of a specific Volvo workshop document by ID (works offline)." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "document_id", new Dictionary<string, object> { { "type", "integer" }, { "description", "The document ID returned by search_repair_manual." } } }
                        }
                    },
                    { "required", new string[] { "document_id" } }
                }
            }
        });

        // 8. get_wiring_schematic
        list.Add(new Dictionary<string, object>
        {
            { "name", "get_wiring_schematic" },
            { "description", "Searches official Volvo Electronic Wiring Diagrams (EWD) by component name or code (e.g. '1/1' Battery, '4/56' CEM, 'alternator', 'throttle module', 'starter relay') returning both electrical schematic and physical car placement page numbers (works offline)." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "component", new Dictionary<string, object> { { "type", "string" }, { "description", "Component code or keyword (e.g. '1/1', '10/1', 'alternator', 'glow plug', 'throttle', 'wiper relay')." } } },
                            { "publication_id", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional EWD publication ID (default '39180202' for 2011 V70/XC70)." } } },
                            { "include_page_text", new Dictionary<string, object> { { "type", "boolean" }, { "description", "Optional: append the OCR/extracted text of the matched schematic pages (default false). Requires the EWD text index (index_ocr_data.bat)." } } }
                        }
                    },
                    { "required", new string[] { "component" } }
                }
            }
        });

        // 9. search_parts_catalog
        list.Add(new Dictionary<string, object>
        {
            { "name", "search_parts_catalog" },
            { "description", "Searches official Volvo Electronic Parts Catalog (EPC) by part number or component keyword, returning factory part numbers, descriptions, unit types, and assembly groups (works offline)." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "query", new Dictionary<string, object> { { "type", "string" }, { "description", "Part number or description keyword (e.g. '30761308', 'spark plug', 'brake disc', 'alternator', 'oil filter')." } } },
                            { "limit", new Dictionary<string, object> { { "type", "integer" }, { "description", "Maximum results to return (default 10)." } } }
                        }
                    },
                    { "required", new string[] { "query" } }
                }
            }
        });

        // 10. decode_vin
        list.Add(new Dictionary<string, object>
        {
            { "name", "decode_vin" },
            { "description", "Decodes a Volvo 17-character Vehicle Identification Number (VIN) to extract manufacturer/origin, model series, model year, assembly plant, and production serial number. Reports ambiguous or unrecognized model codes instead of guessing." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "vin", new Dictionary<string, object> { { "type", "string" }, { "description", "17-character Volvo VIN (e.g. 'YV1...')." } } }
                        }
                    },
                    { "required", new string[] { "vin" } }
                }
            }
        });

        // 11. list_ecus
        list.Add(new Dictionary<string, object>
        {
            { "name", "list_ecus" },
            { "description", "Lists standard Volvo Electronic Control Units (ECUs) with their abbreviations (ECM, TCM, BCM, CEM, DIM, etc.) and system descriptions." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "query", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional search filter for ECU abbreviation or name (e.g. 'ECM', 'engine', 'brake')." } } }
                        }
                    }
                }
            }
        });

        // 12. search_ewd_page_text (OCR data layer)
        list.Add(new Dictionary<string, object>
        {
            { "name", "search_ewd_page_text" },
            { "description", "Full-text search across the OCR/extracted text of every page of the Volvo Electronic Wiring Diagrams (EWD) PDF books (schematic and component placement books). Finds wire colors, connector/pin IDs, splice and ground points, signal names and labels printed inside the diagrams (works offline). Requires the text index built once by VidaOcrIndexer (index_ocr_data.bat)." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "query", new Dictionary<string, object> { { "type", "string" }, { "description", "Search keywords; every word must appear on a page (e.g. 'ground point G101', 'alternator LIN', 'splice S203', 'red/white')." } } },
                            { "publication_id", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional EWD publication ID (e.g. '39180202'). Omit to search all indexed publications." } } },
                            { "kind", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional book filter: 'schematic', 'placement' or 'all' (default 'all')." } } },
                            { "limit", new Dictionary<string, object> { { "type", "integer" }, { "description", "Maximum number of page hits to return (default 8)." } } }
                        }
                    },
                    { "required", new string[] { "query" } }
                }
            }
        });

        // 13. get_ewd_page_text (OCR data layer)
        list.Add(new Dictionary<string, object>
        {
            { "name", "get_ewd_page_text" },
            { "description", "Returns the full OCR/extracted text of one specific page of an EWD wiring-diagram PDF (schematic book or component placement book), e.g. to read every wire, connector and pin label on a circuit page (works offline)." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "page", new Dictionary<string, object> { { "type", "integer" }, { "description", "1-based page number within the book (as reported by search_ewd_page_text or get_wiring_schematic)." } } },
                            { "publication_id", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional EWD publication ID (default '39180202')." } } },
                            { "kind", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional book selector: 'schematic' (default) or 'placement' (LOP book)." } } }
                        }
                    },
                    { "required", new string[] { "page" } }
                }
            }
        });

        // 14. ocr_vida_graphic (OCR data layer)
        list.Add(new Dictionary<string, object>
        {
            { "name", "ocr_vida_graphic" },
            { "description", "Returns the OCR text of a graphic embedded in a VIDA workshop document (torque tables, adjustment illustrations, wiring pictures). Uses the pre-built OCR cache and, when the cache entry is missing and Tesseract-OCR is installed, recognizes the image on demand (works offline)." },
            { "inputSchema", new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>
                        {
                            { "graphic_path", new Dictionary<string, object> { { "type", "string" }, { "description", "Path of the graphic as referenced inside the document XML, e.g. 'img\\8f3a2b.png' or a <graphic><href> value." } } },
                            { "refresh", new Dictionary<string, object> { { "type", "boolean" }, { "description", "Optional: re-run OCR even when a cached result exists (default false)." } } }
                        }
                    },
                    { "required", new string[] { "graphic_path" } }
                }
            }
        });

        return list;
    }

    private static string ExecuteTool(string name, Dictionary<string, object> args)
    {
        switch (name)
        {
            case "dice_status":
                return ToolDiceStatus();
            case "scan_network":
                return ToolScanNetwork();
            case "read_active_dtcs":
                return ToolReadActiveDtcs();
            case "clear_dtcs":
            case "clear_all_dtcs":
            case "erase_dtcs":
                string clrEcu = args.ContainsKey("ecu") ? args["ecu"].ToString() : "ALL";
                bool clrForce = !args.ContainsKey("force") || Convert.ToBoolean(args["force"]);
                return ToolClearDtcs(clrEcu, clrForce);
            case "read_parameters":
                string pEcu = args.ContainsKey("ecu") ? args["ecu"].ToString() : "ECM";
                return ToolReadParameters(pEcu);
            case "lookup_dtc":
                string code = args.ContainsKey("code") ? args["code"].ToString() : "";
                string lang = args.ContainsKey("language") ? args["language"].ToString() : "en-US";
                return ToolLookupDtc(code, lang);
            case "search_repair_manual":
                string query = args.ContainsKey("query") ? args["query"].ToString() : "";
                int limit = args.ContainsKey("limit") ? Convert.ToInt32(args["limit"]) : 5;
                return ToolSearchRepairManual(query, limit);
            case "get_repair_document":
                int docId = args.ContainsKey("document_id") ? Convert.ToInt32(args["document_id"]) : 0;
                return ToolGetRepairDocument(docId);
            case "get_wiring_schematic":
                string comp = args.ContainsKey("component") ? args["component"].ToString() : "";
                string pub = args.ContainsKey("publication_id") ? args["publication_id"].ToString() : "39180202";
                bool includePageText = args.ContainsKey("include_page_text") && Convert.ToBoolean(args["include_page_text"]);
                return ToolGetWiringSchematic(comp, pub, includePageText);
            case "search_ewd_page_text":
                string ocrQuery = args.ContainsKey("query") ? args["query"].ToString() : "";
                string ocrPub = args.ContainsKey("publication_id") ? args["publication_id"].ToString() : null;
                string ocrKind = args.ContainsKey("kind") ? args["kind"].ToString() : "all";
                int ocrLimit = args.ContainsKey("limit") ? Convert.ToInt32(args["limit"]) : 8;
                return ToolSearchEwdPageText(ocrQuery, ocrPub, ocrKind, ocrLimit);
            case "get_ewd_page_text":
                int ewdPage = args.ContainsKey("page") ? Convert.ToInt32(args["page"]) : 0;
                string pagePub = args.ContainsKey("publication_id") ? args["publication_id"].ToString() : "39180202";
                string pageKind = args.ContainsKey("kind") ? args["kind"].ToString() : "schematic";
                return ToolGetEwdPageText(pagePub, ewdPage, pageKind);
            case "ocr_vida_graphic":
                string graphicPath = args.ContainsKey("graphic_path") ? args["graphic_path"].ToString() : "";
                bool graphicRefresh = args.ContainsKey("refresh") && Convert.ToBoolean(args["refresh"]);
                return ToolOcrVidaGraphic(graphicPath, graphicRefresh);
            case "search_parts_catalog":
                string partQ = args.ContainsKey("query") ? args["query"].ToString() : "";
                int partLimit = args.ContainsKey("limit") ? Convert.ToInt32(args["limit"]) : 10;
                return ToolSearchPartsCatalog(partQ, partLimit);
            case "decode_vin":
                string vin = args.ContainsKey("vin") ? args["vin"].ToString() : "";
                return ToolDecodeVin(vin);
            case "list_ecus":
                string ecuQuery = args.ContainsKey("query") ? args["query"].ToString() : "";
                return ToolListEcus(ecuQuery);
            default:
                throw new Exception("Unknown tool: " + name);
        }
    }

    // -------------------------------------------------------------
    // IPC HELPER
    // -------------------------------------------------------------
    private static bool TrySendIpcRequest(string action, Dictionary<string, object> parameters, out Dictionary<string, object> response, int timeoutMs = 2000)
    {
        response = null;
        try
        {
            using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
            {
                pipe.Connect(timeoutMs);
                var writer = new StreamWriter(pipe, new UTF8Encoding(false));
                var reader = new StreamReader(pipe, Encoding.UTF8);

                var req = parameters != null ? new Dictionary<string, object>(parameters) : new Dictionary<string, object>();
                req["action"] = action;
                string jsonReq = _json.Serialize(req);
                writer.WriteLine(jsonReq);
                writer.Flush();

                string line = reader.ReadLine();
                if (!string.IsNullOrEmpty(line))
                {
                    response = _json.Deserialize<Dictionary<string, object>>(line);
                    return response != null;
                }
            }
        }
        catch (Exception ex)
        {
            _lastIpcError = ex.ToString();
            return false;
        }
        return false;
    }

    private static string GetOpenVidaNotRunningPrompt(string requestedOperation)
    {
        var sb = new StringBuilder();
        sb.AppendLine("⚠️ **OpenVIDA (VidaLauncher) is not currently running.**");
        sb.AppendLine();
        sb.AppendLine("To protect hardware stability and avoid J2534 device lock contention (`ERR_DEVICE_IN_USE`), all live car communication is managed exclusively through OpenVIDA.");
        sb.AppendLine();
        sb.AppendLine("👉 **To " + requestedOperation + ":**");
        sb.AppendLine("1. Start **VidaLauncher** (`VidaLauncher.exe`).");
        sb.AppendLine("2. Connect your DiCE hardware via USB and OBD-II port (Ignition in Position II).");
        sb.AppendLine("3. Re-run this tool.");
        sb.AppendLine();
        sb.AppendLine("*(Note: Workshop manuals, DTC lookups, parts catalog, wiring schematics, and VIN decoding continue to work completely offline without running VidaLauncher).*");
        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 1: dice_status
    // -------------------------------------------------------------
    private static string ToolDiceStatus()
    {
        Dictionary<string, object> resp;
        if (!TrySendIpcRequest("dice_status", null, out resp, 2000))
        {
            return GetOpenVidaNotRunningPrompt("check live vehicle voltage and DiCE status");
        }

        var sb = new StringBuilder();
        sb.AppendLine("### 🔌 Volvo DiCE & Vehicle Telemetry Status");
        sb.AppendLine();

        bool diceConn = resp.ContainsKey("dice_connected") && Convert.ToBoolean(resp["dice_connected"]);
        bool mock = resp.ContainsKey("mock_simulation") && Convert.ToBoolean(resp["mock_simulation"]);
        double batteryV = resp.ContainsKey("battery_v") ? Convert.ToDouble(resp["battery_v"]) : 0.0;
        string keyPos = resp.ContainsKey("key_position") ? resp["key_position"].ToString() : "Unknown";
        string connState = resp.ContainsKey("connection_state") ? resp["connection_state"].ToString() : "Unknown";
        string profile = resp.ContainsKey("profile_id") ? resp["profile_id"].ToString() : "";
        string hwOwner = resp.ContainsKey("hardware_owner") ? resp["hardware_owner"].ToString() : "OpenVIDA";

        sb.AppendLine(string.Format("- **DiCE Interface:** {0}", diceConn ? "🟢 Connected & Active" : (mock ? "🧪 Mock Simulation Mode" : "⚪ Disconnected / Not Detected")));
        sb.AppendLine(string.Format("- **Battery Voltage:** {0:F1} V ({1:F0} mV)", batteryV, batteryV * 1000));
        sb.AppendLine(string.Format("- **Ignition Key Position:** {0}", keyPos));
        sb.AppendLine(string.Format("- **Hardware Session:** {0}", hwOwner));
        if (!string.IsNullOrEmpty(profile)) sb.AppendLine(string.Format("- **Vehicle Profile:** `{0}`", profile));

        sb.AppendLine();
        if (batteryV > 0 && batteryV < 11.8)
        {
            sb.AppendLine("⚠️ **Warning:** Battery voltage is low (< 11.8 V). Connect a battery maintainer before programming or extensive diagnostics.");
        }
        else if (batteryV >= 13.5)
        {
            sb.AppendLine("⚡ **Charging Active:** Engine running or external battery charger connected (>= 13.5 V).");
        }
        else if (batteryV >= 12.0)
        {
            sb.AppendLine("✅ **Voltage Healthy:** Battery level is normal for diagnostic scanning.");
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 2: scan_network
    // -------------------------------------------------------------
    private static string ToolScanNetwork()
    {
        Dictionary<string, object> resp;
        if (!TrySendIpcRequest("scan_network", null, out resp, 2500))
        {
            return GetOpenVidaNotRunningPrompt("scan the vehicle CAN network");
        }

        var sb = new StringBuilder();
        sb.AppendLine("### 🛰️ Volvo Controller Area Network (CAN) Status");
        sb.AppendLine();

        if (resp.ContainsKey("ecus") && resp["ecus"] is System.Collections.IEnumerable)
        {
            var ecus = (System.Collections.IEnumerable)resp["ecus"];
            sb.AppendLine("| ECU | System Description | Network Bus | Status |");
            sb.AppendLine("| :--- | :--- | :--- | :--- |");
            int count = 0;
            foreach (object ecuObj in ecus)
            {
                var dict = ecuObj as Dictionary<string, object>;
                if (dict == null) continue;
                count++;
                string name = dict.ContainsKey("ecu") ? dict["ecu"].ToString() : "";
                string bus = dict.ContainsKey("bus") ? dict["bus"].ToString() : "CAN";
                string status = dict.ContainsKey("status") ? dict["status"].ToString() : "Responding";
                string desc = GetEcuDescription(name);
                sb.AppendLine(string.Format("| **{0}** | {1} | {2} | {3} |", name, desc, bus, status == "Responding" ? "🟢 Responding" : "⚪ " + status));
            }
            sb.AppendLine();
            sb.AppendLine(string.Format("Total responsive modules: **{0}**", count));
        }
        else
        {
            sb.AppendLine("No modules responded during network query.");
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 3: read_active_dtcs
    // -------------------------------------------------------------
    private static string ToolReadActiveDtcs()
    {
        Dictionary<string, object> resp;
        if (!TrySendIpcRequest("get_active_dtcs", null, out resp, 2500))
        {
            return GetOpenVidaNotRunningPrompt("read active DTCs from the car");
        }

        var sb = new StringBuilder();
        sb.AppendLine("### ⚠️ Active Diagnostic Trouble Codes (DTCs)");
        sb.AppendLine();

        if (resp.ContainsKey("dtcs") && resp["dtcs"] is System.Collections.IEnumerable)
        {
            var dtcs = (System.Collections.IEnumerable)resp["dtcs"];
            var list = new List<Dictionary<string, object>>();
            foreach (object dtcObj in dtcs)
            {
                var dict = dtcObj as Dictionary<string, object>;
                if (dict != null) list.Add(dict);
            }

            if (list.Count == 0)
            {
                sb.AppendLine("✅ **No active trouble codes stored in vehicle modules.** All systems normal.");
            }
            else
            {
                sb.AppendLine("| DTC Code | ECU | Status | Description |");
                sb.AppendLine("| :--- | :--- | :--- | :--- |");
                foreach (var dict in list)
                {
                    string code = dict.ContainsKey("code") ? dict["code"].ToString() : "";
                    string ecu = dict.ContainsKey("ecu") ? dict["ecu"].ToString() : "";
                    string status = dict.ContainsKey("status") ? dict["status"].ToString() : "Intermittent";
                    string desc = dict.ContainsKey("description") ? dict["description"].ToString() : "";
                    string icon = status.ToLowerInvariant().Contains("perm") ? "🔴 Permanent" : "🟡 Intermittent";
                    sb.AppendLine(string.Format("| **{0}** | {1} | {2} | {3} |", code, ecu, icon, desc));
                }
                sb.AppendLine();
                sb.AppendLine(string.Format("Found **{0}** active fault codes.", list.Count));
                sb.AppendLine("💡 *Tip: Call `lookup_dtc` with any code to see detailed fault conditions, test procedures, and wiring pins.*");
            }
        }
        else
        {
            sb.AppendLine("No DTC data returned from vehicle session.");
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL: clear_dtcs
    // -------------------------------------------------------------
    private static string ToolClearDtcs(string ecu, bool force)
    {
        var parameters = new Dictionary<string, object>
        {
            { "ecu", string.IsNullOrEmpty(ecu) ? "ALL" : ecu },
            { "force", force }
        };

        Dictionary<string, object> resp;
        if (!TrySendIpcRequest("clear_dtcs", parameters, out resp, 12000))
        {
            return GetOpenVidaNotRunningPrompt("broadcast the CAN DTC Erase command to vehicle modules");
        }

        var sb = new StringBuilder();
        sb.AppendLine("### 🗑️ Volvo Diagnostic Trouble Code (DTC) Clear Routine");
        sb.AppendLine();

        bool cleared = resp.ContainsKey("cleared") && Convert.ToBoolean(resp["cleared"]);
        string msg = resp.ContainsKey("message") ? resp["message"].ToString() : "";
        int initial = resp.ContainsKey("initial_dtcs") ? Convert.ToInt32(resp["initial_dtcs"]) : 0;
        int clearedCount = resp.ContainsKey("cleared_dtcs") ? Convert.ToInt32(resp["cleared_dtcs"]) : 0;
        int remaining = resp.ContainsKey("remaining_dtcs") ? Convert.ToInt32(resp["remaining_dtcs"]) : 0;
        double battV = resp.ContainsKey("battery_v") ? Convert.ToDouble(resp["battery_v"]) : 0.0;
        string targetEcu = resp.ContainsKey("target_ecu") ? resp["target_ecu"].ToString() : "ALL";

        sb.AppendLine(string.Format("- **Target Scope:** `{0}`", targetEcu == "ALL" ? "All Online ECUs (HS-CAN & LS-CAN)" : targetEcu));
        sb.AppendLine(string.Format("- **Battery Terminal 30:** {0:F2} V", battV));
        sb.AppendLine(string.Format("- **Initial Stored Faults:** {0}", initial));
        sb.AppendLine(string.Format("- **Faults Cleared:** {0}", clearedCount));
        sb.AppendLine(string.Format("- **Remaining Faults:** {0}", remaining));
        sb.AppendLine();

        if (cleared && remaining == 0)
        {
            sb.AppendLine("✅ **All Diagnostic Trouble Codes successfully cleared across all vehicle control modules.**");
            sb.AppendLine();
            sb.AppendLine("Post-clear verification scan (`ReadAllForDelivery`) confirmed **0 active faults** remaining.");
        }
        else if (cleared && remaining > 0)
        {
            sb.AppendLine(string.Format("⚠️ **DTC clearing executed, but {0} fault(s) remain active:**", remaining));
            sb.AppendLine();

            if (resp.ContainsKey("dtcs") && resp["dtcs"] is System.Collections.IEnumerable)
            {
                var dtcs = (System.Collections.IEnumerable)resp["dtcs"];
                sb.AppendLine("| DTC Code | ECU | Status | Description |");
                sb.AppendLine("| :--- | :--- | :--- | :--- |");
                foreach (object dtcObj in dtcs)
                {
                    var dict = dtcObj as Dictionary<string, object>;
                    if (dict == null) continue;
                    string code = dict.ContainsKey("code") ? dict["code"].ToString() : "";
                    string dEcu = dict.ContainsKey("ecu") ? dict["ecu"].ToString() : "";
                    string st = dict.ContainsKey("status") ? dict["status"].ToString() : "";
                    string desc = dict.ContainsKey("description") ? dict["description"].ToString() : "";
                    sb.AppendLine(string.Format("| **{0}** | {1} | {2} | {3} |", code, dEcu, st, desc));
                }
            }
            sb.AppendLine();
            sb.AppendLine("💡 *Notice: Remaining faults represent permanent hardware faults (e.g. open circuits, failed sensors) that were immediately re-flagged by self-diagnostics.*");
        }
        else
        {
            sb.AppendLine(string.Format("❌ **DTC Clear failed or was cancelled:** {0}", msg));
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 4: read_parameters
    // -------------------------------------------------------------
    private static string ToolReadParameters(string ecu)
    {
        var req = new Dictionary<string, object> { { "ecu", ecu } };
        Dictionary<string, object> resp;
        if (!TrySendIpcRequest("read_parameters", req, out resp, 2500))
        {
            return GetOpenVidaNotRunningPrompt("read live ECU parameters");
        }

        var sb = new StringBuilder();
        sb.AppendLine(string.Format("### 📊 Live Diagnostic Parameters — Module: {0}", ecu.ToUpperInvariant()));
        sb.AppendLine();

        if (resp.ContainsKey("parameters") && resp["parameters"] is Dictionary<string, object>)
        {
            var pars = (Dictionary<string, object>)resp["parameters"];
            sb.AppendLine("| Parameter | Value |");
            sb.AppendLine("| :--- | :--- |");
            foreach (var kvp in pars)
            {
                sb.AppendLine(string.Format("| {0} | **{1}** |", kvp.Key, kvp.Value));
            }
        }
        else
        {
            sb.AppendLine("No live parameters available for this module.");
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 5: lookup_dtc (Offline SQL)
    // -------------------------------------------------------------
    private static string ToolLookupDtc(string code, string language)
    {
        var sb = new StringBuilder();
        int langId = (language != null && language.StartsWith("sv", StringComparison.OrdinalIgnoreCase)) ? 1 : 15;

        using (var conn = new SqlConnection(ConnStr))
        {
            conn.Open();

            var cmd = conn.CreateCommand();
            string[] words = code.Split(new char[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries);
            var sql = new StringBuilder("SELECT TOP 20 iet.fkIE, iet.DisplayText FROM DiagSwdlRepository.dbo.IETitle iet WHERE iet.fkLanguage = @lang");
            cmd.Parameters.AddWithValue("@lang", langId);

            for (int i = 0; i < words.Length; i++)
            {
                sql.Append(" AND iet.DisplayText LIKE @w" + i);
                cmd.Parameters.AddWithValue("@w" + i, "%" + words[i] + "%");
            }
            sql.Append(" ORDER BY iet.DisplayText");
            cmd.CommandText = sql.ToString();

            using (var reader = cmd.ExecuteReader())
            {
                sb.AppendLine("### 🔍 Volvo DTC Knowledge Base: '" + code + "'");
                sb.AppendLine();
                int count = 0;
                while (reader.Read())
                {
                    count++;
                    string ieId = reader.GetString(0);
                    string text = reader.GetString(1);
                    sb.AppendLine(string.Format("{0}. [`{1}`] **{2}**", count, ieId, text));
                }
                if (count == 0)
                {
                    sb.AppendLine("No exact DTC titles found matching '" + code + "'.");
                }
            }

            var cmd2 = conn.CreateCommand();
            int carComLang = (langId == 1) ? 16 : 19;
            var sql2 = new StringBuilder("SELECT TOP 10 s.id, td.data FROM CarCom.dbo.T152_Symptom s JOIN CarCom.dbo.T191_TextData td ON s.fkT190_Text = td.fkT190_Text WHERE td.fkT193_Language = @lang");
            cmd2.Parameters.AddWithValue("@lang", carComLang);
            for (int i = 0; i < words.Length; i++)
            {
                sql2.Append(" AND td.data LIKE @cw" + i);
                cmd2.Parameters.AddWithValue("@cw" + i, "%" + words[i] + "%");
            }
            cmd2.CommandText = sql2.ToString();

            using (var reader = cmd2.ExecuteReader())
            {
                bool headerPrinted = false;
                while (reader.Read())
                {
                    if (!headerPrinted)
                    {
                        sb.AppendLine();
                        sb.AppendLine("#### 🛠️ Associated Fault Symptoms & Root Causes");
                        headerPrinted = true;
                    }
                    sb.AppendLine(string.Format("- **Symptom #{0}:** {1}", reader.GetInt32(0), reader.GetString(1)));
                }
            }
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 6: search_repair_manual (Offline SQL)
    // -------------------------------------------------------------
    private static string ToolSearchRepairManual(string query, int limit)
    {
        var sb = new StringBuilder();
        if (limit <= 0) limit = 5;

        using (var conn = new SqlConnection(ConnStr))
        {
            conn.Open();
            var cmd = conn.CreateCommand();

            string[] words = (query ?? "").Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var sql = new StringBuilder("SELECT TOP (@limit) d.id, d.title, d.path FROM [servicerep_en-US].dbo.Document d WHERE 1=1");
            cmd.Parameters.AddWithValue("@limit", limit);

            for (int i = 0; i < words.Length; i++)
            {
                sql.Append(" AND d.title LIKE @w" + i);
                cmd.Parameters.AddWithValue("@w" + i, "%" + words[i] + "%");
            }
            sql.Append(" ORDER BY d.title");
            cmd.CommandText = sql.ToString();

            using (var reader = cmd.ExecuteReader())
            {
                sb.AppendLine("### 📖 Volvo Service & Repair Manual Search: '" + query + "'");
                sb.AppendLine();
                int count = 0;
                while (reader.Read())
                {
                    count++;
                    int id = reader.GetInt32(0);
                    string title = reader.GetString(1);
                    sb.AppendLine(string.Format("{0}. **[Doc ID: {1}]** {2}", count, id, title.Trim()));
                }
                if (count == 0)
                {
                    sb.AppendLine("No repair manual documents found matching query: " + query);
                }
                else
                {
                    sb.AppendLine();
                    sb.AppendLine("💡 *Call `get_repair_document` with `document_id` to inspect full instructions, torque specs, and diagrams.*");
                }
            }
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 7: get_repair_document (Offline SQL)
    // -------------------------------------------------------------
    private static string ToolGetRepairDocument(int docId)
    {
        using (var conn = new SqlConnection(ConnStr))
        {
            conn.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT title, XmlContent FROM [servicerep_en-US].dbo.Document WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", docId);

            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read())
                {
                    return "Document ID " + docId + " not found.";
                }

                string title = reader.GetString(0);
                if (reader.IsDBNull(1))
                {
                    return "Document [ID: " + docId + "] '" + title + "' has no embedded XML content.";
                }

                byte[] compressedBytes = (byte[])reader[1];
                string xmlContent = "";
                try
                {
                    using (var msIn = new MemoryStream(compressedBytes))
                    using (var zip = new ZipArchive(msIn, ZipArchiveMode.Read))
                    {
                        var entry = zip.Entries.Count > 0 ? zip.Entries[0] : null;
                        if (entry != null)
                        {
                            using (var entryStream = entry.Open())
                            using (var sr = new StreamReader(entryStream, Encoding.UTF8))
                            {
                                xmlContent = sr.ReadToEnd();
                            }
                        }
                    }
                }
                catch
                {
                    try
                    {
                        using (var msIn = new MemoryStream(compressedBytes))
                        using (var gz = new GZipStream(msIn, CompressionMode.Decompress))
                        using (var sr = new StreamReader(gz, Encoding.UTF8))
                        {
                            xmlContent = sr.ReadToEnd();
                        }
                    }
                    catch (Exception exDecomp)
                    {
                        return "Error decompressing document XML: " + exDecomp.Message;
                    }
                }

                return FormatDocumentMarkdown(docId, title, xmlContent);
            }
        }
    }

    private static string FormatDocumentMarkdown(int docId, string title, string xml)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Format("## 🛠️ Volvo Workshop Procedure [ID: {0}]: {1}", docId, title));
        sb.AppendLine();

        string text = Regex.Replace(xml, @"<note[^>]*>(.*?)</note>", "\n> [!NOTE]\n> $1\n", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<warning[^>]*>(.*?)</warning>", "\n> [!WARNING]\n> $1\n", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<step[^>]*>(.*?)</step>", "\n- $1", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<p[^>]*>(.*?)</p>", "\n$1\n", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<title[^>]*>(.*?)</title>", "\n### $1\n", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = System.Web.HttpUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");

        sb.AppendLine(text.Trim());
        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 8: get_wiring_schematic (Offline TSV / EWD Index + OCR layer)
    // -------------------------------------------------------------
    private static string ToolGetWiringSchematic(string component, string publicationId, bool includePageText)
    {
        if (string.IsNullOrEmpty(publicationId)) publicationId = "39180202";
        if (!OcrStore.IsValidPublicationId(publicationId))
            return "Invalid publication_id '" + publicationId + "'. Use a numeric EWD publication ID (e.g. '39180202').";
        if (string.IsNullOrWhiteSpace(component))
            return "Provide a non-empty 'component' to search for (e.g. '1/1', 'alternator', 'glow plug relay').";

        string usEng = GetEwdUsEngRoot();
        string ewdPath = !string.IsNullOrEmpty(usEng)
            ? Path.Combine(OcrStore.EwdImagesDir(usEng, publicationId), publicationId + "_nav.tsv")
            : null;

        if (string.IsNullOrEmpty(ewdPath) || !File.Exists(ewdPath))
        {
            return "Wiring diagram index for publication " + publicationId + " was not found (expected under wiring_diagrams\\US_Eng\\" + publicationId + "\\images\\" + publicationId + "_nav.tsv).";
        }

        var sb = new StringBuilder();
        sb.AppendLine(string.Format("### ⚡ Volvo Wiring Diagrams (EWD Pub {0}): '{1}'", publicationId, component));
        sb.AppendLine();
        sb.AppendLine("| Component Code | Description | ⚡ Schematic Page | 📍 Car Placement Page |");
        sb.AppendLine("| :--- | :--- | :--- | :--- |");

        string compLower = (component ?? "").ToLowerInvariant().Trim();
        string[] lines = File.ReadAllLines(ewdPath, Encoding.UTF8);
        int matchCount = 0;
        var matchedSchematicPages = new List<int>();

        foreach (string line in lines)
        {
            if (string.IsNullOrEmpty(line) || line.StartsWith("Code\t", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = line.Split('\t');
            if (parts.Length < 4) continue;

            string code = parts[0].Trim();
            string desc = parts[1].Trim();
            string schemPage = parts[2].Trim();
            string placePage = parts[3].Trim();

            if (code.ToLowerInvariant().Contains(compLower) || desc.ToLowerInvariant().Contains(compLower))
            {
                matchCount++;
                string schemStr = schemPage != "0" ? "**Page " + schemPage + "**" : "-";
                string placeStr = placePage != "0" ? "**Page " + placePage + "**" : "-";
                sb.AppendLine(string.Format("| `{0}` | {1} | {2} | {3} |", code, desc, schemStr, placeStr));

                int schemNum;
                if (int.TryParse(schemPage, out schemNum) && schemNum > 0 && !matchedSchematicPages.Contains(schemNum))
                    matchedSchematicPages.Add(schemNum);
            }
        }

        if (matchCount == 0)
        {
            sb.AppendLine();
            sb.AppendLine("No electrical components matched '" + component + "'.");
            sb.AppendLine("Common codes: `1/1` Battery, `10/1` Alternator, `2/14` Glow Plug Relay, `4/56` Central Electronic Module (CEM), `6/38` Throttle Module.");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine(string.Format("Found **{0}** matching components. In OpenVIDA Wiring Diagrams tab, clicking either page immediately displays the interactive vector diagram.", matchCount));
        }

        // OCR data layer: page text index built by VidaOcrIndexer (index_ocr_data.bat).
        string schematicOcr = OcrStore.SchematicOcrPath(usEng, publicationId);
        if (File.Exists(schematicOcr))
        {
            if (includePageText && matchedSchematicPages.Count > 0)
                AppendEwdPageTexts(sb, usEng, publicationId, "schematic", matchedSchematicPages, 3, 4000);

            sb.AppendLine();
            sb.AppendLine("💡 *The text printed inside the EWD pages is indexed for full-text search: use `search_ewd_page_text` to find pages by wire/connector/signal keywords, or `get_ewd_page_text` to read a whole page. Pass `include_page_text: true` to this tool to append page text directly.*");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("💡 *Tip: run `index_ocr_data.bat` (or `tools\\vida-ocr\\VidaOcrIndexer.exe index-ewd`) once to build the EWD text index; afterwards `search_ewd_page_text` / `get_ewd_page_text` can search the printed content of every diagram page.*");
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // OCR DATA LAYER HELPERS (shared by tools 8, 12, 13, 14)
    // -------------------------------------------------------------

    private static string GetEwdUsEngRoot()
    {
        foreach (string root in OcrStore.CandidateRoots(AppDomain.CurrentDomain.BaseDirectory))
        {
            string usEng = OcrStore.FindUsEngRoot(root);
            if (!string.IsNullOrEmpty(usEng)) return usEng;
        }
        return null;
    }

    private static string GetInstallRoot()
    {
        foreach (string root in OcrStore.CandidateRoots(AppDomain.CurrentDomain.BaseDirectory))
        {
            if (Directory.Exists(OcrStore.VidaWebWarDir(root))) return root;
        }
        return null;
    }

    private static void AddOcrCandidates(List<KeyValuePair<string, string>> list, string usEng, string publicationId, string kind)
    {
        bool wantSchematic = string.IsNullOrEmpty(kind) || kind == "all" || kind == "schematic";
        bool wantPlacement = string.IsNullOrEmpty(kind) || kind == "all" || kind == "placement";

        if (wantSchematic)
        {
            string path = OcrStore.SchematicOcrPath(usEng, publicationId);
            if (File.Exists(path)) list.Add(new KeyValuePair<string, string>(publicationId + "|schematic", path));
        }
        if (wantPlacement)
        {
            string path = OcrStore.PlacementOcrPath(usEng, publicationId);
            if (File.Exists(path)) list.Add(new KeyValuePair<string, string>(publicationId + "|placement", path));
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    private static string BuildPageSnippet(string text, int matchIndex, int queryLength)
    {
        int start = Math.Max(0, matchIndex - 90);
        int end = Math.Min(text.Length, matchIndex + Math.Max(queryLength, 1) + 90);
        string snippet = text.Substring(start, end - start)
            .Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|");
        snippet = Regex.Replace(snippet, @"\s{2,}", " ").Trim();
        if (start > 0) snippet = "…" + snippet;
        if (end < text.Length) snippet = snippet + "…";
        return snippet;
    }

    private static void AppendEwdPageTexts(StringBuilder sb, string usEng, string publicationId, string kind,
        List<int> pages, int maxPages, int maxCharsPerPage)
    {
        string ocrFile = kind == "placement"
            ? OcrStore.PlacementOcrPath(usEng, publicationId)
            : OcrStore.SchematicOcrPath(usEng, publicationId);
        if (!File.Exists(ocrFile)) return;

        List<OcrStore.OcrPageData> all = OcrStore.ReadPageTextFile(ocrFile);
        int appended = 0;
        sb.AppendLine();
        sb.AppendLine("#### 📄 Extracted page text (" + kind + " book)");

        foreach (int page in pages)
        {
            if (appended >= maxPages) break;
            OcrStore.OcrPageData hit = all.Find(delegate(OcrStore.OcrPageData p) { return p.Number == page; });
            if (hit == null || string.IsNullOrEmpty(hit.Text)) continue;
            appended++;

            string text = hit.Text;
            if (text.Length > maxCharsPerPage) text = text.Substring(0, maxCharsPerPage) + " […]";
            sb.AppendLine();
            sb.AppendLine("**" + (kind == "placement" ? "Placement" : "Schematic") + " page " + page + ":**");
            sb.AppendLine();
            sb.AppendLine(text);
        }
        if (appended == 0) sb.AppendLine("*(No OCR text available for the matched pages.)*");
    }

    // -------------------------------------------------------------
    // TOOL 12: search_ewd_page_text (OCR data layer)
    // -------------------------------------------------------------
    private class EwdTextHit
    {
        public string Publication;
        public string Book;
        public int Page;
        public int Score;
        public string Snippet;
    }

    private static string ToolSearchEwdPageText(string query, string publicationId, string kind, int limit)
    {
        if (limit <= 0) limit = 8;
        string usEng = GetEwdUsEngRoot();
        if (string.IsNullOrEmpty(usEng))
            return "EWD wiring diagrams are not installed (wiring_diagrams\\US_Eng not found), so no page text can be searched.";

        if (!string.IsNullOrEmpty(publicationId) && !OcrStore.IsValidPublicationId(publicationId))
            return "Invalid publication_id '" + publicationId + "'. Use a numeric EWD publication ID (e.g. '39180202').";

        string kindNorm = string.IsNullOrEmpty(kind) ? "all" : kind.Trim().ToLowerInvariant();
        if (kindNorm != "all" && kindNorm != "schematic" && kindNorm != "placement")
            return "Invalid kind '" + kind + "'. Use 'schematic', 'placement' or 'all'.";

        var candidates = new List<KeyValuePair<string, string>>();
        if (!string.IsNullOrEmpty(publicationId))
        {
            AddOcrCandidates(candidates, usEng, publicationId, kindNorm);
            if (candidates.Count == 0)
                return "No OCR index found for publication " + publicationId + ". Build it first: index_ocr_data.bat (or VidaOcrIndexer.exe index-ewd --pub " + publicationId + ").";
        }
        else
        {
            // Enumerate what is actually indexed (sidecar-based), not what has PDFs present.
            foreach (string pub in OcrStore.ListIndexedPublications(usEng)) AddOcrCandidates(candidates, usEng, pub, kindNorm);
            if (candidates.Count == 0)
                return "No OCR index found for any EWD publication. Build it first: index_ocr_data.bat (or VidaOcrIndexer.exe index-ewd).";
        }

        string[] words = (query ?? "").Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
            return "Provide a non-empty query (all words must appear on the same page).";

        // Phrase bonus: pages where the query words appear in order, adjacent or
        // separated only by whitespace, are much more likely to be the intended match
        // than pages that merely contain every word somewhere.
        var phraseParts = new List<string>();
        foreach (string word in words) phraseParts.Add(Regex.Escape(word.ToLowerInvariant()));
        Regex phrase = new Regex(string.Join(@"\s+", phraseParts.ToArray()), RegexOptions.Compiled);

        var hits = new List<EwdTextHit>();
        foreach (KeyValuePair<string, string> candidate in candidates)
        {
            string[] meta = candidate.Key.Split('|');
            List<OcrStore.OcrPageData> pages;
            try
            {
                pages = OcrStore.ReadPageTextFile(candidate.Value);
            }
            catch
            {
                continue;
            }

            foreach (OcrStore.OcrPageData page in pages)
            {
                if (string.IsNullOrEmpty(page.Text)) continue;
                string lower = page.Text.ToLowerInvariant();

                bool allWordsFound = true;
                int score = 0;
                int firstIndex = -1;
                foreach (string word in words)
                {
                    string w = word.ToLowerInvariant();
                    int idx = lower.IndexOf(w, StringComparison.Ordinal);
                    if (idx < 0) { allWordsFound = false; break; }
                    if (firstIndex < 0 || idx < firstIndex) firstIndex = idx;
                    score += CountOccurrences(lower, w);
                }
                if (!allWordsFound) continue;
                if (phrase.IsMatch(lower)) score += 10;

                hits.Add(new EwdTextHit
                {
                    Publication = meta[0],
                    Book = meta.Length > 1 ? meta[1] : "schematic",
                    Page = page.Number,
                    Score = score,
                    Snippet = BuildPageSnippet(page.Text, firstIndex, query.Length)
                });
            }
        }

        hits.Sort(delegate(EwdTextHit a, EwdTextHit b)
        {
            if (a.Score != b.Score) return b.Score.CompareTo(a.Score);
            int pub = string.Compare(a.Publication, b.Publication, StringComparison.OrdinalIgnoreCase);
            if (pub != 0) return pub;
            return a.Page.CompareTo(b.Page);
        });
        if (hits.Count > limit) hits = hits.GetRange(0, limit);

        var sb = new StringBuilder();
        sb.AppendLine(string.Format("### 🔍 EWD Page Text Search (OCR index): '{0}'", query));
        sb.AppendLine();
        if (hits.Count == 0)
        {
            sb.AppendLine("No indexed EWD page contains all of the query words: " + query);
            sb.AppendLine();
            sb.AppendLine("Tips:");
            sb.AppendLine("- Try fewer or more generic keywords (every word must appear on the same page).");
            sb.AppendLine("- Component codes/names are searched by `get_wiring_schematic`; this tool searches the text printed *inside* the diagram pages.");
            return sb.ToString();
        }

        sb.AppendLine("| Publication | Book | Page | Matches | Snippet |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
        foreach (EwdTextHit hit in hits)
        {
            sb.AppendLine(string.Format("| `{0}` | {1} | {2} | {3} | {4} |",
                hit.Publication, hit.Book == "placement" ? "📍 placement" : "⚡ schematic", hit.Page, hit.Score, hit.Snippet));
        }
        sb.AppendLine();
        sb.AppendLine(string.Format("Found **{0}** page(s) with matching text. Use `get_ewd_page_text` with the publication and page number to read the full page.", hits.Count));
        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 13: get_ewd_page_text (OCR data layer)
    // -------------------------------------------------------------
    private static string ToolGetEwdPageText(string publicationId, int page, string kind)
    {
        if (string.IsNullOrEmpty(publicationId)) publicationId = "39180202";
        if (!OcrStore.IsValidPublicationId(publicationId))
            return "Invalid publication_id '" + publicationId + "'. Use a numeric EWD publication ID (e.g. '39180202').";
        if (page <= 0) return "Provide a positive 1-based page number.";

        string kindNorm = string.IsNullOrEmpty(kind) ? "schematic" : kind.Trim().ToLowerInvariant();
        if (kindNorm != "schematic" && kindNorm != "placement")
            return "Invalid kind '" + kind + "'. Use 'schematic' or 'placement'.";

        string usEng = GetEwdUsEngRoot();
        if (string.IsNullOrEmpty(usEng))
            return "EWD wiring diagrams are not installed (wiring_diagrams\\US_Eng not found), so no page text can be read.";

        bool placement = kindNorm == "placement";
        string ocrFile = placement
            ? OcrStore.PlacementOcrPath(usEng, publicationId)
            : OcrStore.SchematicOcrPath(usEng, publicationId);

        var sb = new StringBuilder();
        sb.AppendLine(string.Format("### 📄 EWD Pub {0} — {1} page {2}",
            publicationId, placement ? "component placement (LOP)" : "schematic", page));
        sb.AppendLine();

        if (!File.Exists(ocrFile))
        {
            sb.AppendLine("No OCR index for publication " + publicationId + " (" + (placement ? "placement" : "schematic") + " book).");
            sb.AppendLine("Build it first: index_ocr_data.bat (or VidaOcrIndexer.exe index-ewd --pub " + publicationId + ").");
            return sb.ToString();
        }

        string source = OcrStore.ReadHeaderField(ocrFile, "source");
        string engine = OcrStore.ReadHeaderField(ocrFile, "engine");
        if (!string.IsNullOrEmpty(source))
            sb.AppendLine("*Source: `" + source + "`" + (string.IsNullOrEmpty(engine) ? "" : " — engine: " + engine) + "*");
        sb.AppendLine();

        List<OcrStore.OcrPageData> pages;
        try
        {
            pages = OcrStore.ReadPageTextFile(ocrFile);
        }
        catch (Exception ex)
        {
            return "Could not read the OCR index file for publication " + publicationId + ": " + ex.Message;
        }
        OcrStore.OcrPageData hit = pages.Find(delegate(OcrStore.OcrPageData p) { return p.Number == page; });
        if (hit == null)
        {
            sb.AppendLine(string.Format("Page {0} is not present in the index ({1} pages indexed).", page, pages.Count));
            return sb.ToString();
        }

        const int cap = 30000;
        string text = hit.Text ?? "";
        if (text.Length > cap) text = text.Substring(0, cap) + "\n\n[... text truncated at " + cap + " characters ...]";
        if (text.Trim().Length == 0)
            sb.AppendLine("*(This page has no extractable text — it may be image-based.)*");
        else
            sb.AppendLine(text);
        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 14: ocr_vida_graphic (OCR data layer)
    // -------------------------------------------------------------
    private static string ToolOcrVidaGraphic(string graphicPath, bool refresh)
    {
        if (string.IsNullOrEmpty(graphicPath))
            return "Provide graphic_path (the graphic path/href as referenced inside the document XML, e.g. 'img\\8f3a2b.png').";

        string root = GetInstallRoot();
        if (string.IsNullOrEmpty(root))
            return "OpenVIDA install root could not be located (VIDA\\jboss\\...\\VidaWeb.war missing), so graphic OCR is unavailable.";

        string cachePath = OcrStore.GraphicCachePath(root, graphicPath);
        if (File.Exists(cachePath) && !refresh)
            return FormatGraphicOcr(graphicPath, File.ReadAllText(cachePath, Encoding.UTF8), "cached");

        string tesseract = TesseractOcr.FindTesseract(root);
        if (string.IsNullOrEmpty(tesseract))
        {
            return "No cached OCR text for '" + graphicPath + "' and Tesseract-OCR is not installed, so on-demand recognition is unavailable.\n\n" +
                   "Install Tesseract-OCR (e.g. `winget install UB-Mannheim.TesseractOCR`), or pre-build the cache with `index_ocr_data.bat images` / `VidaOcrIndexer.exe index-images`.";
        }

        byte[] bytes = LoadGraphicBytes(graphicPath);
        if (bytes == null || bytes.Length == 0)
            return "Graphic '" + graphicPath + "' was not found in the imagerepository database.";

        string tempFile = null;
        try
        {
            string ext = Path.GetExtension(graphicPath);
            if (string.IsNullOrEmpty(ext)) ext = ".png";
            tempFile = Path.Combine(Path.GetTempPath(), "vida_mcp_ocr_" + Guid.NewGuid().ToString("N") + ext);
            File.WriteAllBytes(tempFile, bytes);

            string text = TesseractOcr.RecognizeFile(tesseract, tempFile, TesseractOcr.DefaultLanguage);
            text = OcrStore.FinalizeText(text ?? "");

            try
            {
                string dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var cacheSb = new StringBuilder();
                cacheSb.AppendLine("# OpenVIDA graphic OCR");
                cacheSb.AppendLine("# source: " + graphicPath);
                cacheSb.AppendLine("# engine: tesseract (on-demand)");
                cacheSb.AppendLine("# generated: " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") + "Z");
                cacheSb.AppendLine(text);
                File.WriteAllText(cachePath, cacheSb.ToString(), new UTF8Encoding(false));
            }
            catch
            {
                // Caching is best-effort; the recognized text is still returned.
            }

            return FormatGraphicOcr(graphicPath, text, "tesseract (on-demand)");
        }
        catch (Exception ex)
        {
            return "OCR failed for '" + graphicPath + "': " + ex.Message;
        }
        finally
        {
            try { if (tempFile != null && File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static byte[] LoadGraphicBytes(string graphicPath)
    {
        string[] connStrings = new string[]
        {
            ConnStr.Replace("Database=master;", "Database=imagerepository;"),
            @"Server=localhost\SQLEXPRESS;Database=imagerepository;Integrated Security=True"
        };

        foreach (string cs in connStrings)
        {
            try
            {
                // Short timeout so an unavailable SQL server fails fast and the next
                // candidate (or the friendly error) is reached quickly.
                using (var conn = new SqlConnection(cs.TrimEnd(';') + ";Connection Timeout=5;"))
                {
                    conn.Open();
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT TOP 1 imageData FROM LocalizedGraphics WHERE path = @p OR path LIKE '%' + @p";
                        cmd.Parameters.AddWithValue("@p", graphicPath);
                        object obj = cmd.ExecuteScalar();
                        if (obj != null && obj != DBNull.Value) return (byte[])obj;
                        return null;
                    }
                }
            }
            catch
            {
                // Try the next candidate connection string.
            }
        }
        return null;
    }

    private static string FormatGraphicOcr(string graphicPath, string cachedText, string mode)
    {
        var sb = new StringBuilder();
        sb.AppendLine("### 🖼️ VIDA graphic OCR: `" + graphicPath + "`");
        sb.AppendLine();
        sb.AppendLine("*Mode: " + mode + "*");
        sb.AppendLine();

        // Strip the cache header lines ("# ...") for display.
        string body = cachedText ?? "";
        var bodyLines = new List<string>();
        foreach (string line in body.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("#", StringComparison.Ordinal)) continue;
            bodyLines.Add(line);
        }
        body = string.Join("\n", bodyLines.ToArray()).Trim();

        if (body.Length == 0)
            sb.AppendLine("*(No text could be recognized in this graphic — it may be a pure line drawing.)*");
        else
            sb.AppendLine(body);
        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 9: search_parts_catalog (Offline SQL EPC)
    // -------------------------------------------------------------
    private static string ToolSearchPartsCatalog(string query, int limit)
    {
        if (limit <= 0) limit = 10;
        var sb = new StringBuilder();

        using (var conn = new SqlConnection(EpcConnStr))
        {
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT TOP (@limit) p.ItemNumber, l.Description, p.UnitType, " +
                                  "(SELECT TOP 1 sec_lex.Description FROM CatalogueComponents c JOIN CatalogueComponents sec ON c.ParentComponentId = sec.Id LEFT JOIN Lexicon sec_lex ON sec.DescriptionId = sec_lex.DescriptionId AND sec_lex.fkLanguage = 15 WHERE c.fkPartItem = p.Id) AS SectionName, " +
                                  "(SELECT TOP 1 SUBSTRING(sec.VCCSectionId, 8, 2) FROM CatalogueComponents c JOIN CatalogueComponents sec ON c.ParentComponentId = sec.Id WHERE c.fkPartItem = p.Id) AS FunctionGroup " +
                                  "FROM PartItems p " +
                                  "JOIN Lexicon l ON p.DescriptionId = l.DescriptionId AND l.fkLanguage = 15 " +
                                  "WHERE p.ItemNumber LIKE @q + '%' OR l.Description LIKE '%' + @q + '%' " +
                                  "ORDER BY p.ItemNumber";
                cmd.Parameters.AddWithValue("@limit", limit);
                cmd.Parameters.AddWithValue("@q", (query ?? "").Trim());

                using (var reader = cmd.ExecuteReader())
                {
                    sb.AppendLine("### 📦 Volvo Electronic Parts Catalog (EPC): '" + query + "'");
                    sb.AppendLine();
                    sb.AppendLine("| Part Number | Description | Unit | Assembly Section | Group |");
                    sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");

                    int count = 0;
                    while (reader.Read())
                    {
                        count++;
                        string partNo = reader.IsDBNull(0) ? "" : reader.GetString(0).Trim();
                        string desc = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim();
                        string unit = reader.IsDBNull(2) ? "" : reader.GetString(2).Trim();
                        string secName = reader.IsDBNull(3) ? "-" : reader.GetString(3).Trim();
                        string fg = reader.IsDBNull(4) ? "-" : reader.GetString(4).Trim();
                        sb.AppendLine(string.Format("| **`{0}`** | {1} | {2} | {3} | Gr. {4} |", partNo, desc, unit, secName, fg));
                    }

                    if (count == 0)
                    {
                        sb.AppendLine();
                        sb.AppendLine("No Volvo parts found matching query: " + query);
                    }
                    else
                    {
                        sb.AppendLine();
                        sb.AppendLine(string.Format("Found **{0}** matching parts in official factory EPC database.", count));
                    }
                }
            }
        }

        return sb.ToString();
    }

    // -------------------------------------------------------------
    // TOOL 10: decode_vin
    // -------------------------------------------------------------
    private static string ToolDecodeVin(string vin)
    {
        return VinDecoder.Decode(vin);
    }

    // -------------------------------------------------------------
    // TOOL 11: list_ecus
    // -------------------------------------------------------------
    private static string ToolListEcus(string query)
    {
        var ecus = new Dictionary<string, string>
        {
            { "ECM", "Engine Control Module (Bosch / Denso)" },
            { "TCM", "Transmission Control Module (Aisin TF-80SC / Powershift)" },
            { "BCM", "Brake Control Module (ABS / Stability Control / DSTC)" },
            { "CEM", "Central Electronic Module (Main Gateway & Power Distribution)" },
            { "DIM", "Driver Information Module (Instrument Cluster)" },
            { "CCM", "Climate Control Module (HVAC / Air Distribution / Damper Steppers)" },
            { "REM", "Rear Electronic Module (Tail lights, tailgate, fuel pump relay)" },
            { "DDM", "Driver Door Module (Window lift, mirror, central locking)" },
            { "PDM", "Passenger Door Module" },
            { "PSM", "Power Seat Module (Memory seat motors and position hall sensors)" },
            { "UEM", "Upper Electronic Module (Auto-dim rearview mirror, interior alarm)" },
            { "SAS", "Steering Angle Sensor" },
            { "SWM", "Steering Wheel Module (Stalk controls, cruise, wiper controls)" },
            { "DEM", "Differential Electronic Module (Haldex AWD Active Coupling)" },
            { "PBM", "Parking Brake Module (Electronic Parking Brake servo calipers)" },
            { "AUM", "Audio Module / Infotainment Head Unit" },
            { "IAM", "Integrated Audio Module (High Performance / Premium Sound)" },
            { "ICM", "Infotainment Control Module (Display & center stack keyboard)" },
            { "PAM", "Parking Assistance Module (Ultrasonic sonar sensors)" }
        };

        var sb = new StringBuilder();
        sb.AppendLine("### 🎛️ Volvo Electronic Control Units (ECUs)");
        sb.AppendLine();
        sb.AppendLine("| ECU | System Function |");
        sb.AppendLine("| :--- | :--- |");

        string q = (query ?? "").ToLowerInvariant();
        int count = 0;
        foreach (var kvp in ecus)
        {
            if (string.IsNullOrEmpty(q) || kvp.Key.ToLowerInvariant().Contains(q) || kvp.Value.ToLowerInvariant().Contains(q))
            {
                count++;
                sb.AppendLine(string.Format("| **{0}** | {1} |", kvp.Key, kvp.Value));
            }
        }

        if (count == 0)
        {
            sb.AppendLine("No ECUs matched query: " + query);
        }

        return sb.ToString();
    }

    private static string GetEcuDescription(string ecu)
    {
        switch (ecu.ToUpperInvariant())
        {
            case "ECM": return "Engine Control Module";
            case "TCM": return "Transmission Control Module";
            case "BCM": return "Brake Control Module";
            case "CEM": return "Central Electronic Module";
            case "DIM": return "Driver Information Module";
            case "CCM": return "Climate Control Module";
            case "REM": return "Rear Electronic Module";
            case "DDM": return "Driver Door Module";
            case "PDM": return "Passenger Door Module";
            case "PSM": return "Power Seat Module";
            case "UEM": return "Upper Electronic Module";
            case "SAS": return "Steering Angle Sensor";
            case "SWM": return "Steering Wheel Module";
            case "DEM": return "Differential Electronic Module (AWD)";
            case "PBM": return "Parking Brake Module";
            default: return "Control Module";
        }
    }

    // -------------------------------------------------------------
    // JSON-RPC PROTOCOL HELPERS
    // -------------------------------------------------------------
    private static void SendResult(object id, object result)
    {
        var resp = new Dictionary<string, object>
        {
            { "jsonrpc", "2.0" },
            { "id", id },
            { "result", result }
        };
        Console.WriteLine(_json.Serialize(resp));
    }

    private static void SendError(object id, int code, string message)
    {
        var err = new Dictionary<string, object>
        {
            { "code", code },
            { "message", message }
        };
        var resp = new Dictionary<string, object>
        {
            { "jsonrpc", "2.0" },
            { "id", id },
            { "error", err }
        };
        Console.WriteLine(_json.Serialize(resp));
    }
}
