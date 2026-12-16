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
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

public class ClashMonitorServer
{
    private readonly HttpListener _listener;
    private readonly string _webRoot;
    private readonly string _clashDir;
    private readonly string _preferredScriptName;
    private readonly Action<string> _logger;
    private readonly int _port;
    private readonly object _ruleLock = new object();
    private readonly object _pipeCacheLock = new object();
    private string _cachedPipeName;
    private DateTime _pipeCacheTime = DateTime.MinValue;
    private volatile bool _running;
    private Thread _listenThread;

    [ThreadStatic]
    private static JavaScriptSerializer _threadJson;

    private static JavaScriptSerializer Json
    {
        get
        {
            if (_threadJson == null)
            {
                _threadJson = new JavaScriptSerializer();
                _threadJson.MaxJsonLength = 50 * 1024 * 1024;
            }
            return _threadJson;
        }
    }

    private const string FallbackProxyGroup = "🚀 主代理";

    private static readonly HashSet<string> KnownRuleTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "DOMAIN-SUFFIX", "DOMAIN", "DOMAIN-KEYWORD", "DOMAIN-REGEX",
        "GEOSITE", "GEOIP", "PROCESS-NAME", "PROCESS-PATH",
        "IP-CIDR", "IP-CIDR6", "SRC-IP-CIDR", "DST-PORT", "SRC-PORT", "RULE-SET"
    };

    private static readonly HashSet<string> AllowedAddRuleTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "DOMAIN-SUFFIX", "DOMAIN", "DOMAIN-KEYWORD", "GEOSITE", "PROCESS-NAME", "PROCESS-PATH", "IP-CIDR"
    };

    public ClashMonitorServer(int port, string webRoot, string clashDir)
        : this(port, webRoot, clashDir, "", null)
    {
    }

    public ClashMonitorServer(int port, string webRoot, string clashDir, string preferredScriptName)
        : this(port, webRoot, clashDir, preferredScriptName, null)
    {
    }

    public ClashMonitorServer(int port, string webRoot, string clashDir, string preferredScriptName, Action<string> logger)
    {
        _port = port;
        _webRoot = webRoot;
        _clashDir = clashDir;
        _preferredScriptName = preferredScriptName ?? "";
        _logger = logger;
        _listener = new HttpListener();
        _listener.Prefixes.Add(string.Format("http://127.0.0.1:{0}/", port));
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
        ServicePointManager.DefaultConnectionLimit = 32;
    }

    private void Log(string msg)
    {
        if (_logger != null)
        {
            try { _logger(msg); } catch { }
        }
        else
        {
            try { Console.Error.WriteLine(msg); } catch { }
        }
    }

    public void Start()
    {
        _running = true;
        _listener.Start();
        string resolved = ResolveScriptPath();
        Console.WriteLine("Clash Monitor running at http://127.0.0.1:" + _port + "/");
        if (!string.IsNullOrEmpty(resolved))
        {
            Console.WriteLine("Resolved script: " + resolved);
        }
        Console.WriteLine("Press Ctrl+C to stop.");
        ListenLoop();
    }

    public void StartBackground()
    {
        _running = true;
        _listener.Start();
        _listenThread = new Thread(ListenLoop);
        _listenThread.IsBackground = true;
        _listenThread.Start();
    }

    private void ListenLoop()
    {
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
                Log("Accept error: " + ex.Message);
            }
        }
    }

    public void Stop()
    {
        _running = false;
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
    }

    private string FindMihomoPipe(bool forceRefresh)
    {
        lock (_pipeCacheLock)
        {
            if (!forceRefresh && !string.IsNullOrEmpty(_cachedPipeName) &&
                (DateTime.UtcNow - _pipeCacheTime).TotalSeconds < 15)
            {
                return _cachedPipeName;
            }
        }

        string discovered = null;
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
                        discovered = name;
                        break;
                    }
                    fallback = name;
                }
            }
            if (discovered == null) discovered = fallback;
        }
        catch
        {
            discovered = null;
        }

        lock (_pipeCacheLock)
        {
            _cachedPipeName = discovered;
            _pipeCacheTime = DateTime.UtcNow;
        }
        return discovered;
    }

    private string FindMihomoPipe()
    {
        return FindMihomoPipe(false);
    }

    private void InvalidatePipeCache()
    {
        lock (_pipeCacheLock)
        {
            _cachedPipeName = null;
            _pipeCacheTime = DateTime.MinValue;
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
        string pipeName = FindMihomoPipe(false);
        if (string.IsNullOrEmpty(pipeName))
        {
            pipeName = FindMihomoPipe(true);
        }
        if (string.IsNullOrEmpty(pipeName))
        {
            throw new Exception("未找到运行中的 Mihomo 命名管道 (verge-mihomo-*)，请确认 Clash Verge 正在运行。");
        }

        try
        {
            return CallMihomoPipeInternal(pipeName, method, pathAndQuery, bodyBytes);
        }
        catch (Exception)
        {
            // Pipe may have restarted with a new name; invalidate and retry once if a different pipe appears
            InvalidatePipeCache();
            string refreshed = FindMihomoPipe(true);
            if (!string.IsNullOrEmpty(refreshed) && !string.Equals(refreshed, pipeName, StringComparison.OrdinalIgnoreCase))
            {
                return CallMihomoPipeInternal(refreshed, method, pathAndQuery, bodyBytes);
            }
            throw;
        }
    }

    private PipeHttpResponse CallMihomoPipeInternal(string pipeName, string method, string pathAndQuery, byte[] bodyBytes)
    {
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

            byte[] raw;
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int read;
                while ((read = pipe.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, read);
                }
                raw = ms.ToArray();
            }

            int sepIdx = FindHeaderEnd(raw);
            if (sepIdx < 0)
            {
                return new PipeHttpResponse
                {
                    StatusCode = 502,
                    ContentType = "application/json",
                    Body = Encoding.UTF8.GetBytes("{\"error\":\"Invalid pipe response\"}")
                };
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
        using (MemoryStream output = new MemoryStream())
        {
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
    }

    private void WriteJson(HttpListenerResponse resp, int statusCode, object payload)
    {
        string json = Json.Serialize(payload);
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
            req.Proxy = null;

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
            using (HttpWebResponse errResp = wex.Response as HttpWebResponse)
            {
                info["status"] = errResp != null ? (int)errResp.StatusCode : 0;
            }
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
        Task<Dictionary<string, object>> tNative = Task.Factory.StartNew(() => HttpProbe("https://myip.ipip.net", true));
        Task<Dictionary<string, object>> tGoogle = Task.Factory.StartNew(() => HttpProbe("https://www.google.com/generate_204", false));
        Task<Dictionary<string, object>> tGithub = Task.Factory.StartNew(() => HttpProbe("https://api.github.com/zen", true));
        Task.WaitAll(new Task[] { tNative, tGoogle, tGithub });

        var result = new Dictionary<string, object>();
        result["nativeIp"] = tNative.Result;
        result["google"] = tGoogle.Result;
        result["github"] = tGithub.Result;
        result["checkedAt"] = DateTime.Now.ToString("HH:mm:ss");
        return result;
    }

    /* ---------- Script Resolution & Parsing ---------- */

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

    public string ResolveScriptPath()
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

        // Only match top-level (non-indented) policy constants defined outside functions,
        // and ignore URLs (e.g. TEST_URL) so local/non-policy vars never leak into rule targets.
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        int braceDepth = 0;
        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (braceDepth == 0 && line.Length > 0 && !char.IsWhiteSpace(line[0]) &&
                !trimmed.StartsWith("//") && !trimmed.StartsWith("/*"))
            {
                Match m = Regex.Match(line, @"^(?:const|let|var)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*([""'])([^""'\r\n]+)\2\s*;?");
                if (m.Success)
                {
                    string name = m.Groups[1].Value;
                    string val = m.Groups[3].Value.Trim();
                    if (!string.IsNullOrEmpty(val) &&
                        !val.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                        !val.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith("_URL", StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith("_RE", StringComparison.OrdinalIgnoreCase))
                    {
                        map[name] = val;
                    }
                }
            }

            if (!trimmed.StartsWith("//"))
            {
                for (int i = 0; i < line.Length; i++)
                {
                    if (line[i] == '{') braceDepth++;
                    else if (line[i] == '}' && braceDepth > 0) braceDepth--;
                }
            }
        }
        return map;
    }

    private string GetDefaultProxyGroup(Dictionary<string, string> constants)
    {
        if (constants != null && constants.ContainsKey("PROXY") && !string.IsNullOrEmpty(constants["PROXY"]))
        {
            return constants["PROXY"];
        }
        return FallbackProxyGroup;
    }

    private bool IsBlankDefaultScript(string content)
    {
        if (string.IsNullOrEmpty(content)) return true;
        string stripped = Regex.Replace(content, @"/\*[\s\S]*?\*/", "");
        stripped = Regex.Replace(stripped, @"//[^\r\n]*", "");
        stripped = Regex.Replace(stripped, @"\s+", "");
        return stripped.Length == 0 ||
            stripped.Equals("functionmain(config,profileName){returnconfig;}", StringComparison.Ordinal) ||
            stripped.Equals("functionmain(config){returnconfig;}", StringComparison.Ordinal);
    }

    private class ParsedScriptRule
    {
        public string RawRule;
        public string ExpandedRule;
        public string Type;
        public string Value;
        public string Target;
        public string TargetName;
        public string TargetVar;
        public int LineIndex;
    }

    private List<ParsedScriptRule> ParseScriptRules(string content, Dictionary<string, string> constants)
    {
        var list = new List<ParsedScriptRule>();
        if (string.IsNullOrEmpty(content)) return list;

        string defaultProxy = GetDefaultProxyGroup(constants);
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
            string rawTargetHead = parts[2].Trim();
            string extraParams = parts.Length > 3 ? string.Join(",", parts, 3, parts.Length - 3).Trim() : "";

            string targetVar = "";
            string expandedTargetName = rawTargetHead;

            Match varMatch = Regex.Match(rawTargetHead, @"^\$\{([A-Za-z_][A-Za-z0-9_]*)\}$");
            if (varMatch.Success)
            {
                targetVar = varMatch.Groups[1].Value;
                if (constants != null && constants.ContainsKey(targetVar))
                {
                    expandedTargetName = constants[targetVar];
                }
                else if (targetVar == "PROXY")
                {
                    expandedTargetName = defaultProxy;
                }
            }

            string expandedTargetFull = string.IsNullOrEmpty(extraParams)
                ? expandedTargetName
                : (expandedTargetName + "," + extraParams);
            string expandedRule = string.Format("{0},{1},{2}", rType, rVal, expandedTargetFull);

            list.Add(new ParsedScriptRule
            {
                RawRule = rawLiteral,
                ExpandedRule = expandedRule,
                Type = rType,
                Value = rVal,
                Target = expandedTargetFull,
                TargetName = expandedTargetName,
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

        string defaultProxyLabel = GetDefaultProxyGroup(constants);
        targets.Add(new Dictionary<string, object>
        {
            { "id", "PROXY" },
            { "label", defaultProxyLabel + " (默认代理)" },
            { "value", defaultProxyLabel }
        });
        seen.Add("PROXY");

        if (constants != null)
        {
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
        string defaultProxy = GetDefaultProxyGroup(constants);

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
                { "targetName", r.TargetName },
                { "targetVar", r.TargetVar }
            });
        }

        DateTime scriptTime = scriptExists ? File.GetLastWriteTime(scriptPath) : DateTime.MinValue;
        DateTime genTime = File.Exists(generatedPath) ? File.GetLastWriteTime(generatedPath) : DateTime.MinValue;

        return new Dictionary<string, object>
        {
            { "scriptName", scriptName },
            { "scriptPath", scriptPath ?? "" },
            { "defaultProxyGroup", defaultProxy },
            { "scriptModified", scriptExists ? scriptTime.ToString("yyyy-MM-dd HH:mm:ss") : "" },
            { "generatedModified", File.Exists(generatedPath) ? genTime.ToString("yyyy-MM-dd HH:mm:ss") : "" },
            { "needsReload", scriptExists && File.Exists(generatedPath) && (scriptTime > genTime.AddSeconds(2)) },
            { "proxyRules", proxyRules },
            { "rules", structuredRules },
            { "targets", BuildTargetOptions(constants) },
            { "rawScript", content }
        };
    }

    /* ---------- Mihomo Hot Reload & Connection Reset ---------- */

    private Dictionary<string, string> GetAllSelectorSelections()
    {
        var selections = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            PipeHttpResponse resp = CallMihomoPipe("GET", "/proxies", null);
            if (resp.StatusCode < 200 || resp.StatusCode >= 300) return selections;
            string json = Encoding.UTF8.GetString(resp.Body);
            var root = Json.Deserialize<Dictionary<string, object>>(json);
            if (root == null || !root.ContainsKey("proxies")) return selections;
            var proxies = root["proxies"] as Dictionary<string, object>;
            if (proxies == null) return selections;

            foreach (KeyValuePair<string, object> kv in proxies)
            {
                var grp = kv.Value as Dictionary<string, object>;
                if (grp == null) continue;
                string gType = grp.ContainsKey("type") && grp["type"] != null ? grp["type"].ToString() : "";
                if (!string.Equals(gType, "Selector", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(kv.Key, "GLOBAL", StringComparison.OrdinalIgnoreCase)) continue;
                if (grp.ContainsKey("now") && grp["now"] != null)
                {
                    string now = grp["now"].ToString();
                    if (!string.IsNullOrEmpty(now)) selections[kv.Key] = now;
                }
            }
        }
        catch { }
        return selections;
    }

    private string GetCurrentProxySelection(string groupName)
    {
        if (string.IsNullOrEmpty(groupName)) groupName = FallbackProxyGroup;
        try
        {
            PipeHttpResponse resp = CallMihomoPipe("GET", "/proxies", null);
            if (resp.StatusCode < 200 || resp.StatusCode >= 300) return null;
            string json = Encoding.UTF8.GetString(resp.Body);
            var root = Json.Deserialize<Dictionary<string, object>>(json);
            if (root == null || !root.ContainsKey("proxies")) return null;
            var proxies = root["proxies"] as Dictionary<string, object>;
            if (proxies == null || !proxies.ContainsKey(groupName)) return null;
            var grp = proxies[groupName] as Dictionary<string, object>;
            if (grp == null || !grp.ContainsKey("now") || grp["now"] == null) return null;
            return grp["now"].ToString();
        }
        catch
        {
            return null;
        }
    }

    private bool HotReloadMihomoFromGeneratedYaml(string proxyGroupName, out string reloadError)
    {
        reloadError = "";
        try
        {
            string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");
            if (!File.Exists(generatedPath))
            {
                reloadError = "未找到 clash-verge.yaml";
                return false;
            }

            Dictionary<string, string> prevSelections = GetAllSelectorSelections();
            string yamlText = File.ReadAllText(generatedPath, Encoding.UTF8);
            string bodyJson = Json.Serialize(new Dictionary<string, object> { { "payload", yamlText } });
            byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyJson);

            PipeHttpResponse resp = CallMihomoPipe("PUT", "/configs?force=true", bodyBytes);
            if (resp.StatusCode < 200 || resp.StatusCode >= 300)
            {
                reloadError = "Mihomo 返回状态码 " + resp.StatusCode + ": " + Encoding.UTF8.GetString(resp.Body);
                return false;
            }

            if (prevSelections.Count > 0)
            {
                Dictionary<string, string> afterSelections = GetAllSelectorSelections();
                foreach (KeyValuePair<string, string> kv in prevSelections)
                {
                    string afterVal;
                    if (afterSelections.TryGetValue(kv.Key, out afterVal) &&
                        !string.Equals(afterVal, kv.Value, StringComparison.Ordinal))
                    {
                        try
                        {
                            string selBody = Json.Serialize(new Dictionary<string, object> { { "name", kv.Value } });
                            CallMihomoPipe("PUT", "/proxies/" + Uri.EscapeDataString(kv.Key), Encoding.UTF8.GetBytes(selBody));
                        }
                        catch { }
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            reloadError = ex.Message;
            return false;
        }
    }

    private int CloseConnectionsForHost(string targetHost)
    {
        int closed = 0;
        if (string.IsNullOrEmpty(targetHost)) return 0;
        string cleanHost = targetHost.Trim().Trim('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(cleanHost)) return 0;

        try
        {
            PipeHttpResponse resp = CallMihomoPipe("GET", "/connections", null);
            if (resp.StatusCode < 200 || resp.StatusCode >= 300) return 0;
            string json = Encoding.UTF8.GetString(resp.Body);
            var root = Json.Deserialize<Dictionary<string, object>>(json);
            if (root == null || !root.ContainsKey("connections")) return 0;
            var conns = root["connections"] as System.Collections.ArrayList;
            if (conns == null) return 0;

            foreach (object item in conns)
            {
                var conn = item as Dictionary<string, object>;
                if (conn == null || !conn.ContainsKey("id") || !conn.ContainsKey("metadata")) continue;
                var meta = conn["metadata"] as Dictionary<string, object>;
                if (meta == null) continue;
                string h = meta.ContainsKey("host") && meta["host"] != null ? meta["host"].ToString().ToLowerInvariant() : "";
                if (string.IsNullOrEmpty(h)) continue;

                if (h == cleanHost || h.EndsWith("." + cleanHost, StringComparison.OrdinalIgnoreCase))
                {
                    string id = conn["id"] != null ? conn["id"].ToString() : "";
                    if (!string.IsNullOrEmpty(id))
                    {
                        try
                        {
                            CallMihomoPipe("DELETE", "/connections/" + Uri.EscapeDataString(id), null);
                            closed++;
                        }
                        catch { }
                    }
                }
            }
        }
        catch { }
        return closed;
    }

    private bool SyncAddRuleToGeneratedYaml(string generatedPath, string yamlRuleBody, bool hasMonitorAnchor, bool insertBeforeMatchDirect)
    {
        if (!File.Exists(generatedPath)) return false;

        string yamlContent = File.ReadAllText(generatedPath, Encoding.UTF8);
        string eol = yamlContent.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
        string[] lines = yamlContent.Replace("\r\n", "\n").Split('\n');

        string expectedTrimmed = "- " + yamlRuleBody;
        for (int i = 0; i < lines.Length; i++)
        {
            if (string.Equals(lines[i].Trim(), expectedTrimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        int rulesHeaderIdx = -1;
        string ruleIndent = "";
        int matchDirectIdx = -1;
        int privateOrCnRuleIdx = -1;

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (rulesHeaderIdx < 0 && Regex.IsMatch(lines[i], @"^rules\s*:\s*$"))
            {
                rulesHeaderIdx = i;
                continue;
            }
            if (rulesHeaderIdx >= 0)
            {
                if (trimmed.StartsWith("- "))
                {
                    if (ruleIndent.Length == 0)
                    {
                        int dashIdx = lines[i].IndexOf('-');
                        if (dashIdx > 0) ruleIndent = lines[i].Substring(0, dashIdx);
                    }
                    if (privateOrCnRuleIdx < 0 &&
                        (string.Equals(trimmed, "- GEOSITE,private,DIRECT", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(trimmed, "- GEOSITE,cn,DIRECT", StringComparison.OrdinalIgnoreCase)))
                    {
                        privateOrCnRuleIdx = i;
                    }
                    if (string.Equals(trimmed, "- MATCH,DIRECT", StringComparison.OrdinalIgnoreCase))
                    {
                        matchDirectIdx = i;
                    }
                }
                else if (trimmed.Length > 0 && !trimmed.StartsWith("#") && !char.IsWhiteSpace(lines[i][0]))
                {
                    // Reached another top-level YAML key after rules:
                    break;
                }
            }
        }

        int insertIdx = -1;
        if (hasMonitorAnchor)
        {
            // Match Section 2 priority in Script.js: right before GEOSITE,private/cn,DIRECT (or top of rules:)
            if (privateOrCnRuleIdx >= 0) insertIdx = privateOrCnRuleIdx;
            else if (rulesHeaderIdx >= 0) insertIdx = rulesHeaderIdx + 1;
        }
        else if (insertBeforeMatchDirect && matchDirectIdx >= 0)
        {
            insertIdx = matchDirectIdx;
        }
        else if (rulesHeaderIdx >= 0)
        {
            insertIdx = rulesHeaderIdx + 1;
        }

        if (insertIdx < 0) return false;

        var list = new List<string>(lines);
        list.Insert(insertIdx, ruleIndent + "- " + yamlRuleBody);
        File.WriteAllText(generatedPath, string.Join(eol, list.ToArray()), new UTF8Encoding(false));
        return true;
    }

    private bool SyncRemoveRuleFromGeneratedYaml(string generatedPath, string ruleType, string ruleValue, string targetFull, string targetName)
    {
        if (!File.Exists(generatedPath)) return false;

        string yamlContent = File.ReadAllText(generatedPath, Encoding.UTF8);
        string eol = yamlContent.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
        string[] lines = yamlContent.Replace("\r\n", "\n").Split('\n');

        string prefix = string.Format("- {0},{1},", ruleType, ruleValue);
        var kept = new List<string>(lines.Length);
        bool changed = false;

        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (!changed && trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string restTarget = trimmed.Substring(prefix.Length).Trim();
                bool targetMatches =
                    string.IsNullOrEmpty(targetFull) ||
                    restTarget.Equals(targetFull, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(targetName) && restTarget.Equals(targetName, StringComparison.OrdinalIgnoreCase));
                if (targetMatches)
                {
                    changed = true;
                    continue;
                }
            }
            kept.Add(line);
        }

        if (changed)
        {
            File.WriteAllText(generatedPath, string.Join(eol, kept.ToArray()), new UTF8Encoding(false));
        }
        return changed;
    }

    /* ---------- Whitelist Check / Add / Remove ---------- */

    private string NormalizeRuleValue(string cleanType, string rawVal)
    {
        string v = (rawVal ?? "").Trim();
        if (cleanType == "DOMAIN" || cleanType == "DOMAIN-SUFFIX")
        {
            if (v.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || v.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Uri u = new Uri(v);
                    v = u.Host;
                }
                catch { }
            }
            int slash = v.IndexOf('/');
            if (slash >= 0) v = v.Substring(0, slash);
            int colon = v.IndexOf(':');
            if (colon >= 0) v = v.Substring(0, colon);
            v = v.Trim().Trim('.').ToLowerInvariant();
        }
        return v;
    }

    private bool HostMatchesRule(string host, string ruleType, string payload)
    {
        if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(payload)) return false;
        string h = host.ToLowerInvariant();
        string p = payload.ToLowerInvariant();
        string t = (ruleType ?? "").ToUpperInvariant();

        if (t == "DOMAIN") return h == p;
        if (t == "DOMAIN-SUFFIX" || t == "DOMAINSUFFIX") return h == p || h.EndsWith("." + p, StringComparison.OrdinalIgnoreCase);
        if (t == "DOMAIN-KEYWORD" || t == "DOMAINKEYWORD") return h.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0;
        return false;
    }

    private bool IsDirectOrRejectTarget(string targetName)
    {
        if (string.IsNullOrEmpty(targetName)) return false;
        return targetName.Equals("DIRECT", StringComparison.OrdinalIgnoreCase) ||
               targetName.Equals("REJECT", StringComparison.OrdinalIgnoreCase);
    }

    private Dictionary<string, object> CheckHostStatus(string rawHost)
    {
        string host = NormalizeRuleValue("DOMAIN", rawHost);
        bool inProxy = false;
        bool matchedExplicitDirect = false;
        string matchedRule = "";
        string matchedTarget = "";
        var removableRules = new List<Dictionary<string, string>>();
        var recentRules = new List<Dictionary<string, string>>();

        string scriptPath = ResolveScriptPath();
        string content = (!string.IsNullOrEmpty(scriptPath) && File.Exists(scriptPath))
            ? File.ReadAllText(scriptPath, Encoding.UTF8)
            : "";

        var constants = ParseScriptConstants(content);
        var parsedRules = ParseScriptRules(content, constants);
        string defaultProxy = GetDefaultProxyGroup(constants);

        // Locate custom monitor rules section line bounds if present
        int customStartLine = -1;
        int customEndLine = -1;
        string[] rawLines = content.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < rawLines.Length; i++)
        {
            if (customStartLine < 0 && rawLines[i].IndexOf("监控台自定义规则区", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                customStartLine = i;
            }
            if (customEndLine < 0 && rawLines[i].IndexOf("Clash Monitor Rules End", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                customEndLine = i;
            }
        }

        var customDomainRules = new List<ParsedScriptRule>();
        var proxyDomainRules = new List<ParsedScriptRule>();
        bool firstMatchFound = false;

        foreach (ParsedScriptRule r in parsedRules)
        {
            bool isDomainRule = (r.Type == "DOMAIN" || r.Type == "DOMAIN-SUFFIX" || r.Type == "DOMAIN-KEYWORD");
            bool isDirect = IsDirectOrRejectTarget(r.TargetName);

            if (isDomainRule)
            {
                if (customStartLine >= 0 && customEndLine > customStartLine && r.LineIndex > customStartLine && r.LineIndex < customEndLine)
                {
                    customDomainRules.Add(r);
                }
                if (!isDirect)
                {
                    proxyDomainRules.Add(r);
                }
            }

            if (!string.IsNullOrEmpty(host) && HostMatchesRule(host, r.Type, r.Value))
            {
                if (!firstMatchFound)
                {
                    firstMatchFound = true;
                    matchedRule = r.Type + "," + r.Value;
                    matchedTarget = r.TargetName;
                    if (isDirect)
                    {
                        matchedExplicitDirect = true;
                        inProxy = false;
                    }
                    else
                    {
                        inProxy = true;
                    }
                }
                if (isDomainRule)
                {
                    removableRules.Add(new Dictionary<string, string>
                    {
                        { "type", r.Type },
                        { "value", r.Value },
                        { "target", r.Target }
                    });
                }
            }
        }

        // Prefer showing user-added custom monitor rules first, then fall back to built-in rules
        List<ParsedScriptRule> recentSource = customDomainRules.Count > 0 ? customDomainRules : proxyDomainRules;
        for (int i = recentSource.Count - 1; i >= 0 && recentRules.Count < 8; i--)
        {
            ParsedScriptRule r = recentSource[i];
            recentRules.Add(new Dictionary<string, string>
            {
                { "type", r.Type },
                { "value", r.Value },
                { "target", r.Target }
            });
        }

        if (!inProxy && !matchedExplicitDirect && !string.IsNullOrEmpty(host))
        {
            try
            {
                PipeHttpResponse connResp = CallMihomoPipe("GET", "/connections", null);
                if (connResp.StatusCode >= 200 && connResp.StatusCode < 300)
                {
                    var root = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(connResp.Body));
                    var conns = root != null && root.ContainsKey("connections") ? root["connections"] as System.Collections.ArrayList : null;
                    if (conns != null)
                    {
                        foreach (object item in conns)
                        {
                            var conn = item as Dictionary<string, object>;
                            if (conn == null || !conn.ContainsKey("metadata")) continue;
                            var meta = conn["metadata"] as Dictionary<string, object>;
                            if (meta == null) continue;
                            string h = meta.ContainsKey("host") && meta["host"] != null ? meta["host"].ToString().ToLowerInvariant() : "";
                            if (h == host)
                            {
                                var chains = conn.ContainsKey("chains") ? conn["chains"] as System.Collections.ArrayList : null;
                                bool isDirect = false;
                                if (chains != null && chains.Count > 0 && string.Equals(Convert.ToString(chains[0]), "DIRECT", StringComparison.OrdinalIgnoreCase))
                                {
                                    isDirect = true;
                                }
                                if (!isDirect && chains != null && chains.Count > 0)
                                {
                                    inProxy = true;
                                    string r = conn.ContainsKey("rule") && conn["rule"] != null ? conn["rule"].ToString() : "";
                                    string rp = conn.ContainsKey("rulePayload") && conn["rulePayload"] != null ? conn["rulePayload"].ToString() : "";
                                    matchedRule = string.IsNullOrEmpty(rp) ? r : (r + "," + rp);
                                    matchedTarget = Convert.ToString(chains[chains.Count - 1]);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        string selectedNode = GetCurrentProxySelection(defaultProxy) ?? "";

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "host", host },
            { "scriptName", string.IsNullOrEmpty(scriptPath) ? "Script.js" : Path.GetFileName(scriptPath) },
            { "inProxy", inProxy },
            { "matchedExplicitDirect", matchedExplicitDirect },
            { "matchedRule", matchedRule },
            { "matchedTarget", matchedTarget },
            { "matchedInScript", removableRules.Count > 0 },
            { "removableRules", removableRules },
            { "recentRules", recentRules },
            { "targets", BuildTargetOptions(constants) },
            { "selectedNode", selectedNode },
            { "pipeConnected", !string.IsNullOrEmpty(FindMihomoPipe()) }
        };
    }

    private Dictionary<string, object> AddWhitelistRule(string ruleType, string value, string targetChoice, bool autoReload, string closeHost)
    {
        string scriptPath = ResolveScriptPath();
        if (string.IsNullOrEmpty(scriptPath))
        {
            throw new Exception("无法定位 Clash Verge 扩展脚本路径。");
        }
        string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");

        string cleanType = (ruleType ?? "").Trim().ToUpperInvariant();
        string cleanVal = NormalizeRuleValue(cleanType, value);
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
        if (!AllowedAddRuleTypes.Contains(cleanType))
        {
            throw new Exception("不支持的规则类型: " + cleanType);
        }

        bool alreadyInScript = false;
        bool reloaded = false;
        string reloadError = "";
        int closedCount = 0;
        string displayTarget = "";
        string existingTarget = "";

        lock (_ruleLock)
        {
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
            string defaultProxy = GetDefaultProxyGroup(constants);

            bool useProxyVar = cleanTarget.Equals("PROXY", StringComparison.Ordinal);
            bool useExistingVar = constants.ContainsKey(cleanTarget);
            string targetToken;
            if (useProxyVar)
            {
                targetToken = "${PROXY}";
                displayTarget = defaultProxy;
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
                    alreadyInScript = true;
                    existingTarget = r.Target;
                    break;
                }
            }

            bool isMatchDirectStyle = Regex.IsMatch(content, @"(?m)^[ \t]*[""']MATCH,DIRECT[""']");
            bool hasMonitorAnchor = Regex.IsMatch(content, @"(?m)^[ \t]*//[ \t]*===[ \t]*Clash Monitor Rules End[ \t]*===");

            if (!alreadyInScript)
            {
                string jsVal = cleanVal.Replace("\\", "\\\\");
                string ruleExpr = string.Format("`{0},{1},{2}`,", cleanType, jsVal, targetToken);

                string indent = "  ";
                Match indentMatch = Regex.Match(content, @"(?m)^([ \t]+)`(?:DOMAIN|GEOSITE|PROCESS|IP-CIDR)");
                if (indentMatch.Success)
                {
                    indent = indentMatch.Groups[1].Value;
                }
                string newLine = indent + ruleExpr;

                string updated = content;

                if (useProxyVar && !constants.ContainsKey("PROXY"))
                {
                    string proxyDecl = "const PROXY = \"" + defaultProxy + "\";" + eol;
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
                        string trimmedBody = arrBody.TrimEnd();
                        if (trimmedBody.Length > 0 && !trimmedBody.EndsWith(",") && !trimmedBody.EndsWith("[") && !Regex.IsMatch(trimmedBody, @"//[^\n]*$"))
                        {
                            int lastNonWs = rulesArr.Groups[2].Index + trimmedBody.Length;
                            updated = updated.Insert(lastNonWs, ",");
                            closeIdx += 1;
                        }
                        updated = updated.Insert(closeIdx, eol + newLine);
                    }
                    else if (IsBlankDefaultScript(content))
                    {
                        StringBuilder sb = new StringBuilder();
                        sb.Append("// Define main function (script entry)").Append(eol).Append(eol);
                        if (useProxyVar)
                        {
                            sb.Append("const PROXY = \"").Append(defaultProxy).Append("\";").Append(eol).Append(eol);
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
                    else
                    {
                        throw new Exception("扩展脚本中未找到可安全插入的锚点（MATCH,DIRECT / myRules / Clash Monitor Rules End），为防止覆盖自定义脚本，已中止写入。");
                    }
                }

                File.WriteAllText(scriptPath, updated, new UTF8Encoding(false));
            }

            string effectiveTarget = alreadyInScript ? existingTarget : displayTarget;
            string yamlRuleBody = string.Format("{0},{1},{2}", cleanType, cleanVal, effectiveTarget);
            bool syncedYaml = SyncAddRuleToGeneratedYaml(generatedPath, yamlRuleBody, hasMonitorAnchor, isMatchDirectStyle);

            if (autoReload && syncedYaml && (!alreadyInScript || existingTarget.Equals(displayTarget, StringComparison.OrdinalIgnoreCase)))
            {
                reloaded = HotReloadMihomoFromGeneratedYaml(defaultProxy, out reloadError);
                string hostToClose = !string.IsNullOrEmpty(closeHost) ? closeHost : ((cleanType == "DOMAIN" || cleanType == "DOMAIN-SUFFIX") ? cleanVal : "");
                if (!string.IsNullOrEmpty(hostToClose))
                {
                    closedCount = CloseConnectionsForHost(hostToClose);
                }
            }
        }

        string scriptName = Path.GetFileName(scriptPath);
        string msg;
        if (alreadyInScript && reloaded)
            msg = string.Format("规则 {0},{1} 已在 {2} 中（出口: {3}），已重新同步并热重载生效。", cleanType, cleanVal, scriptName, existingTarget);
        else if (alreadyInScript)
            msg = string.Format("规则 {0},{1} 已存在（当前出口: {2}），无需重复添加。", cleanType, cleanVal, existingTarget);
        else if (reloaded)
            msg = string.Format("已写入 {0}（出口: {1}）并热重载立即生效。", scriptName, displayTarget);
        else if (!string.IsNullOrEmpty(reloadError))
            msg = string.Format("已写入 {0}（出口: {1}），热重载未成功：{2}，请在 Clash Verge 中重载生效。", scriptName, displayTarget, reloadError);
        else
            msg = string.Format("已写入 {0}（出口: {1}），请在 Clash Verge 中重载/保存脚本以生效。", scriptName, displayTarget);

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "scriptName", scriptName },
            { "duplicate", alreadyInScript },
            { "alreadyExists", alreadyInScript },
            { "added", cleanType + "," + cleanVal + "," + (alreadyInScript ? existingTarget : displayTarget) },
            { "reloaded", reloaded },
            { "reloadError", reloadError },
            { "closedConnections", closedCount },
            { "message", msg }
        };
    }

    private Dictionary<string, object> RemoveWhitelistRule(string ruleType, string value, string target, bool autoReload, string closeHost)
    {
        string scriptPath = ResolveScriptPath();
        if (string.IsNullOrEmpty(scriptPath) || !File.Exists(scriptPath))
        {
            throw new Exception("找不到扩展脚本文件: " + (scriptPath ?? ""));
        }
        string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");

        string cleanType = (ruleType ?? "").Trim().ToUpperInvariant();
        string cleanVal = NormalizeRuleValue(cleanType, value);
        string cleanTarget = (target ?? "").Trim();
        if (string.IsNullOrEmpty(cleanType) || string.IsNullOrEmpty(cleanVal))
        {
            throw new Exception("缺少要删除的规则类型或规则值");
        }

        bool reloaded = false;
        string reloadError = "";
        int closedCount = 0;
        ParsedScriptRule matched = null;

        lock (_ruleLock)
        {
            string content = File.ReadAllText(scriptPath, Encoding.UTF8);
            string eol = content.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
            var constants = ParseScriptConstants(content);
            var parsedRules = ParseScriptRules(content, constants);
            string defaultProxy = GetDefaultProxyGroup(constants);

            foreach (ParsedScriptRule r in parsedRules)
            {
                bool typeMatch = r.Type.Equals(cleanType, StringComparison.OrdinalIgnoreCase);
                bool valMatch = r.Value.Equals(cleanVal, StringComparison.OrdinalIgnoreCase);
                bool targetMatch =
                    string.IsNullOrEmpty(cleanTarget) ||
                    r.Target.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase) ||
                    r.TargetName.Equals(cleanTarget, StringComparison.OrdinalIgnoreCase);
                if (typeMatch && valMatch && targetMatch)
                {
                    matched = r;
                    break;
                }
            }

            if (matched == null)
            {
                throw new Exception("在扩展脚本中未找到该规则: " + cleanType + "," + cleanVal);
            }

            var lines = new List<string>(content.Replace("\r\n", "\n").Split('\n'));
            lines.RemoveAt(matched.LineIndex);
            string updated = string.Join(eol, lines.ToArray());
            File.WriteAllText(scriptPath, updated, new UTF8Encoding(false));

            SyncRemoveRuleFromGeneratedYaml(generatedPath, matched.Type, matched.Value, matched.Target, matched.TargetName);

            if (autoReload)
            {
                reloaded = HotReloadMihomoFromGeneratedYaml(defaultProxy, out reloadError);
                string hostToClose = !string.IsNullOrEmpty(closeHost) ? closeHost : ((cleanType == "DOMAIN" || cleanType == "DOMAIN-SUFFIX") ? cleanVal : "");
                if (!string.IsNullOrEmpty(hostToClose))
                {
                    closedCount = CloseConnectionsForHost(hostToClose);
                }
            }
        }

        string scriptName = Path.GetFileName(scriptPath);
        string msg = reloaded
            ? string.Format("已从 {0} 移除规则 {1},{2} 并热重载生效。", scriptName, cleanType, cleanVal)
            : string.Format("已从 {0} 移除规则 {1},{2}，请在 Clash Verge 中重载/保存脚本生效。", scriptName, cleanType, cleanVal);

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "found", true },
            { "scriptName", scriptName },
            { "removed", cleanType + "," + cleanVal },
            { "reloaded", reloaded },
            { "reloadError", reloadError },
            { "closedConnections", closedCount },
            { "message", msg }
        };
    }

    /* ---------- HTTP Router ---------- */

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

    private bool IsAllowedCorsOrigin(string origin)
    {
        if (string.IsNullOrEmpty(origin)) return false;
        if (origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)) return true;
        if (origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)) return true;
        if (origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void HandleRequest(HttpListenerContext ctx)
    {
        HttpListenerRequest req = ctx.Request;
        HttpListenerResponse resp = ctx.Response;
        resp.Headers["Cache-Control"] = "no-store";

        string origin = req.Headers["Origin"];
        if (IsAllowedCorsOrigin(origin))
        {
            resp.Headers["Access-Control-Allow-Origin"] = origin;
            resp.Headers["Vary"] = "Origin";
        }
        resp.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
        resp.Headers["Access-Control-Allow-Headers"] = "Content-Type";

        try
        {
            if (req.HttpMethod == "OPTIONS")
            {
                resp.StatusCode = 204;
                resp.ContentLength64 = 0;
                return;
            }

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

            if (rawPath == "/api/reload" && req.HttpMethod == "POST")
            {
                string reloadErr;
                bool ok = HotReloadMihomoFromGeneratedYaml(FallbackProxyGroup, out reloadErr);
                WriteJson(resp, ok ? 200 : 500, new Dictionary<string, object>
                {
                    { "ok", ok },
                    { "error", reloadErr },
                    { "message", ok ? "Mihomo 配置已热重载生效。" : ("热重载失败: " + reloadErr) }
                });
                return;
            }

            if (rawPath == "/api/whitelist/check")
            {
                string host = req.QueryString["host"] ?? "";
                WriteJson(resp, 200, CheckHostStatus(host));
                return;
            }

            if (rawPath == "/api/whitelist/remove" || (rawPath == "/api/whitelist" && req.HttpMethod == "DELETE"))
            {
                string bodyText;
                using (StreamReader sr = new StreamReader(req.InputStream, Encoding.UTF8))
                {
                    bodyText = sr.ReadToEnd();
                }
                var payload = Json.Deserialize<Dictionary<string, object>>(bodyText);
                string rType = payload != null && payload.ContainsKey("type") && payload["type"] != null ? payload["type"].ToString() : "DOMAIN-SUFFIX";
                string rVal = payload != null && payload.ContainsKey("value") && payload["value"] != null ? payload["value"].ToString() : "";
                string rTarget = payload != null && payload.ContainsKey("target") && payload["target"] != null ? payload["target"].ToString() : "";
                string closeHost = payload != null && payload.ContainsKey("closeHost") && payload["closeHost"] != null ? payload["closeHost"].ToString() : "";
                bool autoReload = !(payload != null && payload.ContainsKey("autoReload") && payload["autoReload"] is bool && !(bool)payload["autoReload"]);
                WriteJson(resp, 200, RemoveWhitelistRule(rType, rVal, rTarget, autoReload, closeHost));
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
                    var payload = Json.Deserialize<Dictionary<string, object>>(bodyText);
                    string rType = payload != null && payload.ContainsKey("type") && payload["type"] != null ? payload["type"].ToString() : "DOMAIN-SUFFIX";
                    string rVal = payload != null && payload.ContainsKey("value") && payload["value"] != null ? payload["value"].ToString() : "";
                    string rTarget = payload != null && payload.ContainsKey("target") && payload["target"] != null ? payload["target"].ToString() : "";
                    string closeHost = payload != null && payload.ContainsKey("closeHost") && payload["closeHost"] != null ? payload["closeHost"].ToString() : "";
                    bool autoReload = !(payload != null && payload.ContainsKey("autoReload") && payload["autoReload"] is bool && !(bool)payload["autoReload"]);
                    WriteJson(resp, 200, AddWhitelistRule(rType, rVal, rTarget, autoReload, closeHost));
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

            string relPath = rawPath == "/" ? "index.html" : rawPath.TrimStart('/');
            relPath = relPath.Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.GetFullPath(Path.Combine(_webRoot, relPath));
            string fullWebRoot = Path.GetFullPath(_webRoot);
            if (!fullWebRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                fullWebRoot += Path.DirectorySeparatorChar;
            }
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
