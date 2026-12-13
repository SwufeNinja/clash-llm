param(
    [int]$Port = 17890,
    [string]$ScriptName = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$webRoot = Join-Path $PSScriptRoot "web"
$clashDir = Join-Path $env:APPDATA "io.github.clash-verge-rev.clash-verge-rev"

$csharpCode = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

public class ClashMonitorServer
{
    private readonly HttpListener _listener;
    private readonly string _webRoot;
    private readonly string _clashDir;
    private readonly string _preferredScriptName;
    private readonly int _port;
    private readonly JavaScriptSerializer _json;
    private volatile bool _running;

    public ClashMonitorServer(int port, string webRoot, string clashDir, string preferredScriptName)
    {
        _port = port;
        _webRoot = webRoot;
        _clashDir = clashDir;
        _preferredScriptName = preferredScriptName ?? "";
        _json = new JavaScriptSerializer();
        _json.MaxJsonLength = 50 * 1024 * 1024;
        _listener = new HttpListener();
        _listener.Prefixes.Add(string.Format("http://127.0.0.1:{0}/", port));
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
    }

    public void Start()
    {
        _running = true;
        _listener.Start();
        Console.WriteLine("Clash Monitor running at http://127.0.0.1:" + _port + "/");
        Console.WriteLine("Press Ctrl+C to stop.");

        while (_running)
        {
            try
            {
                HttpListenerContext ctx = _listener.GetContext();
                ThreadPool.QueueUserWorkItem(delegate(object state)
                {
                    HandleRequest((HttpListenerContext)state);
                }, ctx);
            }
            catch (HttpListenerException)
            {
                if (!_running) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Accept error: " + ex.Message);
            }
        }
    }

    public void Stop()
    {
        _running = false;
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }

    private string FindMihomoPipe()
    {
        try
        {
            string[] pipes = Directory.GetFiles(@"\\.\pipe\");
            string fallback = null;
            foreach (string full in pipes)
            {
                string name = Path.GetFileName(full);
                if (name != null && name.StartsWith("verge-mihomo-", StringComparison.OrdinalIgnoreCase))
                {
                    if (name.IndexOf("production", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return name;
                    }
                    fallback = name;
                }
            }
            return fallback;
        }
        catch
        {
            return null;
        }
    }

    private class PipeHttpResponse
    {
        public int StatusCode;
        public string ContentType;
        public byte[] Body;
    }

    private PipeHttpResponse CallMihomoPipe(string method, string pathAndQuery, byte[] bodyBytes)
    {
        string pipeName = FindMihomoPipe();
        if (string.IsNullOrEmpty(pipeName))
        {
            throw new Exception("未找到运行中的 Mihomo 命名管道 (verge-mihomo-*)，请确认 Clash Verge 正在运行。");
        }

        using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
        {
            pipe.Connect(4000);
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("{0} {1} HTTP/1.1\r\n", method, pathAndQuery);
            sb.Append("Host: localhost\r\n");
            sb.Append("Connection: close\r\n");
            if (bodyBytes != null && bodyBytes.Length > 0)
            {
                sb.Append("Content-Type: application/json\r\n");
                sb.AppendFormat("Content-Length: {0}\r\n", bodyBytes.Length);
            }
            sb.Append("\r\n");

            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            pipe.Write(headerBytes, 0, headerBytes.Length);
            if (bodyBytes != null && bodyBytes.Length > 0)
            {
                pipe.Write(bodyBytes, 0, bodyBytes.Length);
            }
            pipe.Flush();

            MemoryStream ms = new MemoryStream();
            byte[] buf = new byte[8192];
            int read;
            while ((read = pipe.Read(buf, 0, buf.Length)) > 0)
            {
                ms.Write(buf, 0, read);
            }

            byte[] raw = ms.ToArray();
            int sepIdx = FindHeaderEnd(raw);
            if (sepIdx < 0)
            {
                return new PipeHttpResponse { StatusCode = 502, ContentType = "application/json", Body = Encoding.UTF8.GetBytes("{\"error\":\"Invalid pipe response\"}") };
            }

            string headerText = Encoding.ASCII.GetString(raw, 0, sepIdx);
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            int statusCode = 200;
            if (lines.Length > 0)
            {
                string[] parts = lines[0].Split(' ');
                if (parts.Length >= 2)
                {
                    int parsed;
                    if (int.TryParse(parts[1], out parsed)) statusCode = parsed;
                }
            }

            bool isChunked = false;
            string contentType = "application/json; charset=utf-8";
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string k = lines[i].Substring(0, colon).Trim().ToLowerInvariant();
                string v = lines[i].Substring(colon + 1).Trim();
                if (k == "transfer-encoding" && v.ToLowerInvariant().IndexOf("chunked") >= 0)
                {
                    isChunked = true;
                }
                else if (k == "content-type")
                {
                    contentType = v;
                }
            }

            int bodyStart = sepIdx + 4;
            int bodyLen = raw.Length - bodyStart;
            byte[] rawBody = new byte[bodyLen];
            Buffer.BlockCopy(raw, bodyStart, rawBody, 0, bodyLen);

            byte[] finalBody = isChunked ? DecodeChunked(rawBody) : rawBody;
            return new PipeHttpResponse
            {
                StatusCode = statusCode,
                ContentType = contentType,
                Body = finalBody
            };
        }
    }

    private int FindHeaderEnd(byte[] data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
            {
                return i;
            }
        }
        return -1;
    }

    private byte[] DecodeChunked(byte[] input)
    {
        MemoryStream output = new MemoryStream();
        int pos = 0;
        while (pos < input.Length)
        {
            int lineEnd = -1;
            for (int i = pos; i <= input.Length - 2; i++)
            {
                if (input[i] == 13 && input[i + 1] == 10)
                {
                    lineEnd = i;
                    break;
                }
            }
            if (lineEnd < 0) break;

            string sizeLine = Encoding.ASCII.GetString(input, pos, lineEnd - pos).Trim();
            int semi = sizeLine.IndexOf(';');
            if (semi >= 0) sizeLine = sizeLine.Substring(0, semi).Trim();
            if (sizeLine.Length == 0)
            {
                pos = lineEnd + 2;
                continue;
            }

            int chunkSize;
            try
            {
                chunkSize = Convert.ToInt32(sizeLine, 16);
            }
            catch
            {
                break;
            }

            pos = lineEnd + 2;
            if (chunkSize == 0) break;
            int copyLen = Math.Min(chunkSize, input.Length - pos);
            output.Write(input, pos, copyLen);
            pos += copyLen + 2;
        }
        return output.ToArray();
    }

    private void WriteJson(HttpListenerResponse resp, int statusCode, object payload)
    {
        string json = _json.Serialize(payload);
        byte[] data = Encoding.UTF8.GetBytes(json);
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = data.Length;
        resp.OutputStream.Write(data, 0, data.Length);
    }

    private void WriteBytes(HttpListenerResponse resp, int statusCode, string contentType, byte[] data)
    {
        resp.StatusCode = statusCode;
        resp.ContentType = contentType;
        resp.ContentLength64 = data.Length;
        resp.OutputStream.Write(data, 0, data.Length);
    }

    private Dictionary<string, object> GetSystemInfo()
    {
        var result = new Dictionary<string, object>();

        // 1. System Proxy
        int proxyEnable = 0;
        string proxyServer = "";
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
            {
                if (key != null)
                {
                    object en = key.GetValue("ProxyEnable");
                    if (en != null) proxyEnable = Convert.ToInt32(en);
                    object srv = key.GetValue("ProxyServer");
                    if (srv != null) proxyServer = srv.ToString();
                }
            }
        }
        catch { }

        result["systemProxy"] = new Dictionary<string, object>
        {
            { "enabled", proxyEnable == 1 },
            { "server", proxyServer }
        };

        // 2. TUN Adapter
        bool tunUp = false;
        string tunName = "";
        string tunDesc = "";
        string tunStatus = "NotFound";
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.Name.Equals("Meta", StringComparison.OrdinalIgnoreCase) ||
                    nic.Description.IndexOf("Meta Tunnel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nic.Description.IndexOf("Wintun", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    tunName = nic.Name;
                    tunDesc = nic.Description;
                    tunStatus = nic.OperationalStatus.ToString();
                    tunUp = nic.OperationalStatus == OperationalStatus.Up;
                    break;
                }
            }
        }
        catch { }

        result["tunAdapter"] = new Dictionary<string, object>
        {
            { "up", tunUp },
            { "name", tunName },
            { "description", tunDesc },
            { "status", tunStatus }
        };

        // 3. Processes
        var procList = new List<Dictionary<string, object>>();
        string[] targetNames = new string[] { "clash-verge", "clash-verge-service", "verge-mihomo" };
        foreach (string target in targetNames)
        {
            Process[] procs = Process.GetProcessesByName(target);
            if (procs.Length == 0)
            {
                procList.Add(new Dictionary<string, object>
                {
                    { "name", target },
                    { "running", false },
                    { "pid", 0 },
                    { "memoryMB", 0 },
                    { "uptimeSeconds", 0 }
                });
            }
            else
            {
                foreach (Process p in procs)
                {
                    double memMB = 0;
                    double uptimeSec = 0;
                    try { memMB = Math.Round(p.WorkingSet64 / 1024.0 / 1024.0, 1); } catch { }
                    try { uptimeSec = Math.Max(0, Math.Round((DateTime.Now - p.StartTime).TotalSeconds, 0)); } catch { }
                    procList.Add(new Dictionary<string, object>
                    {
                        { "name", target },
                        { "running", true },
                        { "pid", p.Id },
                        { "memoryMB", memMB },
                        { "uptimeSeconds", uptimeSec }
                    });
                    p.Dispose();
                }
            }
        }
        result["processes"] = procList;

        // 4. Service
        string svcStatus = "Unknown";
        try
        {
            using (ServiceController sc = new ServiceController("clash_verge_service"))
            {
                svcStatus = sc.Status.ToString();
            }
        }
        catch { svcStatus = "NotInstalled"; }
        result["serviceStatus"] = svcStatus;

        // 5. Pipe & Config Sync
        string pipeName = FindMihomoPipe();
        result["pipeName"] = pipeName ?? "";
        result["pipeConnected"] = !string.IsNullOrEmpty(pipeName);

        string scriptPath = ResolveScriptPath();
        string scriptName = string.IsNullOrEmpty(scriptPath) ? "Script.js" : Path.GetFileName(scriptPath);
        string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");
        bool scriptExists = !string.IsNullOrEmpty(scriptPath) && File.Exists(scriptPath);
        bool generatedExists = File.Exists(generatedPath);
        DateTime scriptTime = scriptExists ? File.GetLastWriteTime(scriptPath) : DateTime.MinValue;
        DateTime genTime = generatedExists ? File.GetLastWriteTime(generatedPath) : DateTime.MinValue;

        result["configSync"] = new Dictionary<string, object>
        {
            { "scriptName", scriptName },
            { "scriptPath", scriptPath ?? "" },
            { "scriptModified", scriptExists ? scriptTime.ToString("yyyy-MM-dd HH:mm:ss") : "" },
            { "generatedModified", generatedExists ? genTime.ToString("yyyy-MM-dd HH:mm:ss") : "" },
            { "needsReload", scriptExists && generatedExists && (scriptTime > genTime.AddSeconds(2)) }
        };

        result["serverTime"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        return result;
    }

    private Dictionary<string, object> HttpProbe(string url, bool readBody)
    {
        var info = new Dictionary<string, object>();
        info["url"] = url;
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 7000;
            req.ReadWriteTimeout = 7000;
            req.UserAgent = "ClashMonitor/1.0";
            req.AllowAutoRedirect = true;
            req.Proxy = null; // 显式绕过系统代理，直接走 TUN 路由验证真实分流

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            {
                sw.Stop();
                info["ok"] = true;
                info["status"] = (int)resp.StatusCode;
                info["latencyMs"] = sw.ElapsedMilliseconds;
                if (readBody)
                {
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string text = sr.ReadToEnd();
                        if (text.Length > 500) text = text.Substring(0, 500);
                        info["body"] = text.Trim();
                    }
                }
            }
        }
        catch (WebException wex)
        {
            sw.Stop();
            info["ok"] = false;
            info["latencyMs"] = sw.ElapsedMilliseconds;
            HttpWebResponse errResp = wex.Response as HttpWebResponse;
            info["status"] = errResp != null ? (int)errResp.StatusCode : 0;
            info["error"] = wex.Message;
        }
        catch (Exception ex)
        {
            sw.Stop();
            info["ok"] = false;
            info["latencyMs"] = sw.ElapsedMilliseconds;
            info["status"] = 0;
            info["error"] = ex.Message;
        }
        return info;
    }

    private Dictionary<string, object> RunSplitProbe()
    {
        var result = new Dictionary<string, object>();
        result["nativeIp"] = HttpProbe("https://myip.ipip.net", true);
        result["google"] = HttpProbe("https://www.google.com/generate_204", false);
        result["github"] = HttpProbe("https://api.github.com/zen", true);
        result["checkedAt"] = DateTime.Now.ToString("HH:mm:ss");
        return result;
    }

    private bool ScriptHasCustomRules(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try
        {
            string text = File.ReadAllText(path, Encoding.UTF8);
            var constants = ParseScriptConstants(text);
            var parsed = ParseScriptRules(text, constants);
            return parsed.Count > 0 || text.IndexOf("myRules", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch
        {
            return false;
        }
    }

    private string FindCurrentProfileScriptFromYaml()
    {
        try
        {
            string yamlPath = Path.Combine(_clashDir, "profiles.yaml");
            if (!File.Exists(yamlPath)) return null;
            string text = File.ReadAllText(yamlPath, Encoding.UTF8);
            Match curMatch = Regex.Match(text, @"(?m)^current:\s*([^\s#]+)");
            if (!curMatch.Success) return null;
            string currentUid = curMatch.Groups[1].Value.Trim().Trim('\'', '"');
            if (string.IsNullOrEmpty(currentUid)) return null;

            string[] blocks = Regex.Split(text, @"(?m)^(?=-\s+uid:\s*)");
            foreach (string block in blocks)
            {
                Match uidMatch = Regex.Match(block, @"^-\s+uid:\s*([^\s#]+)");
                if (!uidMatch.Success) continue;
                string uid = uidMatch.Groups[1].Value.Trim().Trim('\'', '"');
                if (!uid.Equals(currentUid, StringComparison.OrdinalIgnoreCase)) continue;

                Match scriptMatch = Regex.Match(block, @"(?m)^\s+script:\s*([^\s#]+)");
                if (scriptMatch.Success)
                {
                    string scriptUid = scriptMatch.Groups[1].Value.Trim().Trim('\'', '"');
                    if (!string.IsNullOrEmpty(scriptUid) && !scriptUid.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        string candidate = Path.Combine(_clashDir, "profiles", scriptUid + ".js");
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private string ResolveScriptPath()
    {
        string profilesDir = Path.Combine(_clashDir, "profiles");
        if (!string.IsNullOrEmpty(_preferredScriptName))
        {
            return Path.IsPathRooted(_preferredScriptName)
                ? _preferredScriptName
                : Path.Combine(profilesDir, _preferredScriptName);
        }

        string globalScript = Path.Combine(profilesDir, "Script.js");
        if (ScriptHasCustomRules(globalScript))
        {
            return globalScript;
        }

        string profileScript = FindCurrentProfileScriptFromYaml();
        if (ScriptHasCustomRules(profileScript))
        {
            return profileScript;
        }

        if (File.Exists(globalScript))
        {
            return globalScript;
        }

        if (!string.IsNullOrEmpty(profileScript) && File.Exists(profileScript))
        {
            return profileScript;
        }

        string legacyScript = Path.Combine(profilesDir, "sA480pUYUhl0.js");
        if (File.Exists(legacyScript))
        {
            return legacyScript;
        }

        return globalScript;
    }

    private Dictionary<string, string> ParseScriptConstants(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(content)) return map;

        MatchCollection matches = Regex.Matches(content, @"(?m)^\s*(?:const|let|var)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*([""'])([^""'\r\n]+)\2\s*;?");
        foreach (Match m in matches)
        {
            string name = m.Groups[1].Value;
            string val = m.Groups[3].Value;
            map[name] = val;
        }
        return map;
    }

    private class ParsedScriptRule
    {
        public string RawRule;
        public string ExpandedRule;
        public string Type;
        public string Value;
        public string Target;
        public string TargetVar;
        public int LineIndex;
    }

    private static readonly HashSet<string> KnownRuleTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "DOMAIN-SUFFIX", "DOMAIN", "DOMAIN-KEYWORD", "DOMAIN-REGEX",
        "GEOSITE", "GEOIP", "PROCESS-NAME", "PROCESS-PATH",
        "IP-CIDR", "IP-CIDR6", "SRC-IP-CIDR", "DST-PORT", "SRC-PORT", "RULE-SET"
    };

    private List<ParsedScriptRule> ParseScriptRules(string content, Dictionary<string, string> constants)
    {
        var list = new List<ParsedScriptRule>();
        if (string.IsNullOrEmpty(content)) return list;

        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("//") || trimmed.StartsWith("/*") || trimmed.StartsWith("*"))
            {
                continue;
            }

            string rawLiteral = null;
            Match mBacktick = Regex.Match(trimmed, @"`([^`]+)`");
            if (mBacktick.Success)
            {
                rawLiteral = mBacktick.Groups[1].Value;
            }
            else
            {
                Match mQuote = Regex.Match(trimmed, @"^([""'])([^""']+)\1\s*,?");
                if (mQuote.Success)
                {
                    rawLiteral = mQuote.Groups[2].Value;
                }
            }

            if (string.IsNullOrEmpty(rawLiteral)) continue;
            string[] parts = rawLiteral.Split(',');
            if (parts.Length < 3) continue;

            string rType = parts[0].Trim().ToUpperInvariant();
            if (!KnownRuleTypes.Contains(rType)) continue;

            string rVal = parts[1].Trim().Replace("\\\\", "\\");
            string rawTarget = string.Join(",", parts, 2, parts.Length - 2).Trim();
            string targetVar = "";
            string expandedTarget = rawTarget;

            Match varMatch = Regex.Match(rawTarget, @"^\$\{([A-Za-z_][A-Za-z0-9_]*)\}$");
            if (varMatch.Success)
            {
                targetVar = varMatch.Groups[1].Value;
                if (constants.ContainsKey(targetVar))
                {
                    expandedTarget = constants[targetVar];
                }
                else if (targetVar == "PROXY")
                {
                    expandedTarget = "🔰 选择节点";
                }
            }

            string expandedRule = string.Format("{0},{1},{2}", rType, rVal, expandedTarget);
            list.Add(new ParsedScriptRule
            {
                RawRule = rawLiteral,
                ExpandedRule = expandedRule,
                Type = rType,
                Value = rVal,
                Target = expandedTarget,
                TargetVar = targetVar,
                LineIndex = i
            });
        }
        return list;
    }

    private List<Dictionary<string, object>> BuildTargetOptions(Dictionary<string, string> constants)
    {
        var targets = new List<Dictionary<string, object>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        string defaultProxyLabel = constants.ContainsKey("PROXY") ? constants["PROXY"] : "🔰 选择节点";
        targets.Add(new Dictionary<string, object>
        {
            { "id", "PROXY" },
            { "label", defaultProxyLabel + " (默认代理)" },
            { "value", defaultProxyLabel }
        });
        seen.Add("PROXY");

        foreach (KeyValuePair<string, string> kv in constants)
        {
            if (seen.Contains(kv.Key)) continue;
            seen.Add(kv.Key);
            targets.Add(new Dictionary<string, object>
            {
                { "id", kv.Key },
                { "label", kv.Value + " (" + kv.Key + ")" },
                { "value", kv.Value }
            });
        }

        targets.Add(new Dictionary<string, object>
        {
            { "id", "DIRECT" },
            { "label", "DIRECT (强制直连)" },
            { "value", "DIRECT" }
        });

        return targets;
    }

    private Dictionary<string, object> GetWhitelistInfo()
    {
        string scriptPath = ResolveScriptPath();
        string scriptName = string.IsNullOrEmpty(scriptPath) ? "Script.js" : Path.GetFileName(scriptPath);
        string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");
        bool scriptExists = !string.IsNullOrEmpty(scriptPath) && File.Exists(scriptPath);
        string content = scriptExists ? File.ReadAllText(scriptPath, Encoding.UTF8) : "";

        var constants = ParseScriptConstants(content);
        var parsedRules = ParseScriptRules(content, constants);

        var proxyRules = new List<string>();
        var structuredRules = new List<Dictionary<string, object>>();
        foreach (ParsedScriptRule r in parsedRules)
        {
            proxyRules.Add(r.ExpandedRule);
            structuredRules.Add(new Dictionary<string, object>
            {
                { "rule", r.ExpandedRule },
                { "type", r.Type },
                { "value", r.Value },
                { "target", r.Target },
                { "targetVar", r.TargetVar }
            });
        }

        DateTime scriptTime = scriptExists ? File.GetLastWriteTime(scriptPath) : DateTime.MinValue;
        DateTime genTime = File.Exists(generatedPath) ? File.GetLastWriteTime(generatedPath) : DateTime.MinValue;

        return new Dictionary<string, object>
        {
            { "scriptName", scriptName },
            { "scriptPath", scriptPath },
            { "scriptModified", scriptExists ? scriptTime.ToString("yyyy-MM-dd HH:mm:ss") : "" },
            { "generatedModified", File.Exists(generatedPath) ? genTime.ToString("yyyy-MM-dd HH:mm:ss") : "" },
            { "needsReload", scriptExists && File.Exists(generatedPath) && (scriptTime > genTime.AddSeconds(2)) },
            { "proxyRules", proxyRules },
            { "rules", structuredRules },
            { "targets", BuildTargetOptions(constants) },
            { "rawScript", content }
        };
    }

    private Dictionary<string, object> AddWhitelistRule(string ruleType, string value, string targetChoice)
    {
        string scriptPath = ResolveScriptPath();
        if (string.IsNullOrEmpty(scriptPath))
        {
            throw new Exception("无法定位 Clash Verge 扩展脚本路径。");
        }

        string cleanType = (ruleType ?? "").Trim().ToUpperInvariant();
        string cleanVal = (value ?? "").Trim();
        string cleanTarget = (targetChoice ?? "").Trim();
        if (string.IsNullOrEmpty(cleanTarget)) cleanTarget = "PROXY";

        if (string.IsNullOrEmpty(cleanVal))
        {
            throw new Exception("规则值不能为空");
        }
        if (cleanVal.IndexOf('`') >= 0 || cleanVal.IndexOf('\n') >= 0 || cleanVal.IndexOf('\r') >= 0 || cleanVal.IndexOf(',') >= 0 || cleanVal.IndexOf('"') >= 0 || cleanVal.IndexOf('\'') >= 0)
        {
            throw new Exception("规则值包含非法字符");
        }
        if (cleanTarget.IndexOf('`') >= 0 || cleanTarget.IndexOf('\n') >= 0 || cleanTarget.IndexOf('\r') >= 0 || cleanTarget.IndexOf(',') >= 0)
        {
            throw new Exception("目标策略包含非法字符");
        }

        var allowed = new HashSet<string> { "DOMAIN-SUFFIX", "DOMAIN", "DOMAIN-KEYWORD", "GEOSITE", "PROCESS-NAME", "PROCESS-PATH", "IP-CIDR" };
        if (!allowed.Contains(cleanType))
        {
            throw new Exception("不支持的规则类型: " + cleanType);
        }

        string dir = Path.GetDirectoryName(scriptPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string content = File.Exists(scriptPath)
            ? File.ReadAllText(scriptPath, Encoding.UTF8)
            : "// Define main function (script entry)\n\nfunction main(config, profileName) {\n  return config;\n}\n";

        string eol = content.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
        var constants = ParseScriptConstants(content);
        var existingRules = ParseScriptRules(content, constants);

        bool useProxyVar = cleanTarget.Equals("PROXY", StringComparison.Ordinal);
        bool useExistingVar = constants.ContainsKey(cleanTarget);
        string targetToken;
        string displayTarget;
        if (useProxyVar)
        {
            targetToken = "${PROXY}";
            displayTarget = constants.ContainsKey("PROXY") ? constants["PROXY"] : "🔰 选择节点";
        }
        else if (useExistingVar)
        {
            targetToken = "${" + cleanTarget + "}";
            displayTarget = constants[cleanTarget];
        }
        else
        {
            targetToken = cleanTarget;
            displayTarget = cleanTarget;
        }

        foreach (ParsedScriptRule r in existingRules)
        {
            if (r.Type.Equals(cleanType, StringComparison.OrdinalIgnoreCase) &&
                r.Value.Equals(cleanVal, StringComparison.OrdinalIgnoreCase))
            {
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "duplicate", true },
                    { "message", string.Format("规则 {0},{1} 已存在（当前出口: {2}），无需重复添加。", r.Type, r.Value, r.Target) }
                };
            }
        }

        string jsVal = cleanVal.Replace("\\", "\\\\");
        string ruleExpr = string.Format("`{0},{1},{2}`,", cleanType, jsVal, targetToken);

        // Detect array indentation (default 2 spaces)
        string indent = "  ";
        Match indentMatch = Regex.Match(content, @"(?m)^([ \t]+)`(?:DOMAIN|GEOSITE|PROCESS|IP-CIDR)");
        if (indentMatch.Success)
        {
            indent = indentMatch.Groups[1].Value;
        }
        string newLine = indent + ruleExpr;

        string updated = content;

        // Ensure const PROXY exists if using ${PROXY}
        if (useProxyVar && !constants.ContainsKey("PROXY"))
        {
            string proxyDecl = "const PROXY = \"🔰 选择节点\";" + eol;
            Match firstConst = Regex.Match(updated, @"(?m)^(?:const|let|var)\s+");
            if (firstConst.Success)
            {
                updated = updated.Insert(firstConst.Index, proxyDecl);
            }
            else
            {
                Match fnMatch = Regex.Match(updated, @"(?m)^function\s+main\s*\(");
                if (fnMatch.Success)
                {
                    updated = updated.Insert(fnMatch.Index, proxyDecl + eol);
                }
                else
                {
                    updated = proxyDecl + eol + updated;
                }
            }
        }

        // Insert into appropriate anchor (custom monitor section first, then MATCH,DIRECT, then rules array)
        Match monitorAnchor = Regex.Match(updated, @"(?m)^[ \t]*//[ \t]*===[ \t]*Clash Monitor Rules End[ \t]*===");
        Match matchDirect = Regex.Match(updated, @"(?m)^[ \t]*[""']MATCH,DIRECT[""']");
        if (monitorAnchor.Success)
        {
            updated = updated.Insert(monitorAnchor.Index, newLine + eol);
        }
        else if (matchDirect.Success)
        {
            updated = updated.Insert(matchDirect.Index, newLine + eol);
        }
        else
        {
            Match rulesArr = Regex.Match(updated, @"(?s)((?:const|let|var)\s+(?:myRules|customRules|proxyRules|rules)\s*=\s*\[)(.*?)(\r?\n[ \t]*\];?)");
            if (rulesArr.Success)
            {
                int closeIdx = rulesArr.Groups[3].Index;
                string arrBody = rulesArr.Groups[2].Value;
                // Ensure preceding rule line ends with comma if needed
                string trimmedBody = arrBody.TrimEnd();
                if (trimmedBody.Length > 0 && !trimmedBody.EndsWith(",") && !trimmedBody.EndsWith("[") && !Regex.IsMatch(trimmedBody, @"//[^\n]*$"))
                {
                    int lastNonWs = rulesArr.Groups[2].Index + trimmedBody.Length;
                    updated = updated.Insert(lastNonWs, ",");
                    closeIdx += 1;
                }
                updated = updated.Insert(closeIdx, eol + newLine);
            }
            else
            {
                // Upgrade blank Clash Verge default script while preserving original config.rules
                StringBuilder sb = new StringBuilder();
                sb.Append("// Define main function (script entry)").Append(eol).Append(eol);
                if (useProxyVar)
                {
                    sb.Append("const PROXY = \"🔰 选择节点\";").Append(eol).Append(eol);
                }
                sb.Append("const myRules = [").Append(eol);
                sb.Append(newLine).Append(eol);
                sb.Append("];").Append(eol).Append(eol);
                sb.Append("function main(config, profileName) {").Append(eol);
                sb.Append("  config.rules = [...myRules, ...(config.rules || [])];").Append(eol);
                sb.Append("  return config;").Append(eol);
                sb.Append("}").Append(eol);
                updated = sb.ToString();
            }
        }

        File.WriteAllText(scriptPath, updated, new UTF8Encoding(false));

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "scriptName", Path.GetFileName(scriptPath) },
            { "added", cleanType + "," + cleanVal + "," + displayTarget },
            { "message", string.Format("已写入 {0}（出口: {1}），请在 Clash Verge 中重载/保存脚本以生效。", Path.GetFileName(scriptPath), displayTarget) }
        };
    }

    private Dictionary<string, object> RemoveWhitelistRule(string ruleType, string value, string target)
    {
        string scriptPath = ResolveScriptPath();
        if (string.IsNullOrEmpty(scriptPath) || !File.Exists(scriptPath))
        {
            throw new Exception("找不到扩展脚本文件: " + (scriptPath ?? ""));
        }

        string cleanType = (ruleType ?? "").Trim().ToUpperInvariant();
        string cleanVal = (value ?? "").Trim();
        string cleanTarget = (target ?? "").Trim();
        if (string.IsNullOrEmpty(cleanType) || string.IsNullOrEmpty(cleanVal))
        {
            throw new Exception("缺少要删除的规则类型或规则值");
        }

        string content = File.ReadAllText(scriptPath, Encoding.UTF8);
        string eol = content.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
        var constants = ParseScriptConstants(content);
        var parsedRules = ParseScriptRules(content, constants);

        int removeIdx = -1;
        foreach (ParsedScriptRule r in parsedRules)
        {
            bool typeMatch = r.Type.Equals(cleanType, StringComparison.OrdinalIgnoreCase);
            bool valMatch = r.Value.Equals(cleanVal, StringComparison.OrdinalIgnoreCase);
            bool targetMatch = string.IsNullOrEmpty(cleanTarget) || r.Target.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase);
            if (typeMatch && valMatch && targetMatch)
            {
                removeIdx = r.LineIndex;
                break;
            }
        }

        if (removeIdx < 0)
        {
            throw new Exception("在扩展脚本中未找到该规则: " + cleanType + "," + cleanVal);
        }

        var lines = new List<string>(content.Replace("\r\n", "\n").Split('\n'));
        lines.RemoveAt(removeIdx);
        string updated = string.Join(eol, lines.ToArray());
        File.WriteAllText(scriptPath, updated, new UTF8Encoding(false));

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "scriptName", Path.GetFileName(scriptPath) },
            { "removed", cleanType + "," + cleanVal },
            { "message", string.Format("已从 {0} 移除规则 {1},{2}，请在 Clash Verge 中重载/保存脚本生效。", Path.GetFileName(scriptPath), cleanType, cleanVal) }
        };
    }

    private string GetMimeType(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        switch (ext)
        {
            case ".html": return "text/html; charset=utf-8";
            case ".css": return "text/css; charset=utf-8";
            case ".js": return "application/javascript; charset=utf-8";
            case ".json": return "application/json; charset=utf-8";
            case ".svg": return "image/svg+xml";
            case ".png": return "image/png";
            case ".ico": return "image/x-icon";
            default: return "application/octet-stream";
        }
    }

    private void HandleRequest(HttpListenerContext ctx)
    {
        HttpListenerRequest req = ctx.Request;
        HttpListenerResponse resp = ctx.Response;
        resp.Headers["Cache-Control"] = "no-store";

        try
        {
            string rawPath = req.Url.AbsolutePath;

            if (rawPath == "/api/system")
            {
                WriteJson(resp, 200, GetSystemInfo());
                return;
            }

            if (rawPath == "/api/probe")
            {
                WriteJson(resp, 200, RunSplitProbe());
                return;
            }

            if (rawPath == "/api/whitelist")
            {
                if (req.HttpMethod == "GET")
                {
                    WriteJson(resp, 200, GetWhitelistInfo());
                    return;
                }
                if (req.HttpMethod == "POST")
                {
                    string bodyText;
                    using (StreamReader sr = new StreamReader(req.InputStream, Encoding.UTF8))
                    {
                        bodyText = sr.ReadToEnd();
                    }
                    var payload = _json.Deserialize<Dictionary<string, object>>(bodyText);
                    string rType = payload.ContainsKey("type") && payload["type"] != null ? payload["type"].ToString() : "";
                    string rVal = payload.ContainsKey("value") && payload["value"] != null ? payload["value"].ToString() : "";
                    string rTarget = payload.ContainsKey("target") && payload["target"] != null ? payload["target"].ToString() : "";
                    WriteJson(resp, 200, AddWhitelistRule(rType, rVal, rTarget));
                    return;
                }
                if (req.HttpMethod == "DELETE")
                {
                    string bodyText;
                    using (StreamReader sr = new StreamReader(req.InputStream, Encoding.UTF8))
                    {
                        bodyText = sr.ReadToEnd();
                    }
                    var payload = _json.Deserialize<Dictionary<string, object>>(bodyText);
                    string rType = payload.ContainsKey("type") && payload["type"] != null ? payload["type"].ToString() : "";
                    string rVal = payload.ContainsKey("value") && payload["value"] != null ? payload["value"].ToString() : "";
                    string rTarget = payload.ContainsKey("target") && payload["target"] != null ? payload["target"].ToString() : "";
                    WriteJson(resp, 200, RemoveWhitelistRule(rType, rVal, rTarget));
                    return;
                }
            }

            if (rawPath.StartsWith("/api/mihomo/"))
            {
                string mihomoPath = req.RawUrl.Substring("/api/mihomo".Length);
                if (string.IsNullOrEmpty(mihomoPath)) mihomoPath = "/";

                byte[] bodyBytes = null;
                if (req.HasEntityBody)
                {
                    using (MemoryStream ms = new MemoryStream())
                    {
                        req.InputStream.CopyTo(ms);
                        bodyBytes = ms.ToArray();
                    }
                }

                PipeHttpResponse pipeResp = CallMihomoPipe(req.HttpMethod, mihomoPath, bodyBytes);
                WriteBytes(resp, pipeResp.StatusCode, pipeResp.ContentType, pipeResp.Body);
                return;
            }

            // Static file serving
            string relPath = rawPath == "/" ? "index.html" : rawPath.TrimStart('/');
            relPath = relPath.Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.GetFullPath(Path.Combine(_webRoot, relPath));
            string fullWebRoot = Path.GetFullPath(_webRoot);
            if (!fullPath.StartsWith(fullWebRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
            {
                WriteJson(resp, 404, new Dictionary<string, object> { { "error", "Not found" } });
                return;
            }

            byte[] fileBytes = File.ReadAllBytes(fullPath);
            WriteBytes(resp, 200, GetMimeType(fullPath), fileBytes);
        }
        catch (Exception ex)
        {
            try
            {
                WriteJson(resp, 500, new Dictionary<string, object> { { "error", ex.Message } });
            }
            catch { }
        }
        finally
        {
            try { resp.OutputStream.Close(); } catch { }
        }
    }
}
'@

Add-Type -TypeDefinition $csharpCode -ReferencedAssemblies @("System.Web.Extensions", "System.ServiceProcess")

$server = New-Object ClashMonitorServer($Port, $webRoot, $clashDir, $ScriptName)
try {
    $server.Start()
} finally {
    $server.Stop()
}
