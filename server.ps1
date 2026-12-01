param(
    [int]$Port = 17890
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
    private readonly int _port;
    private readonly JavaScriptSerializer _json;
    private volatile bool _running;

    public ClashMonitorServer(int port, string webRoot, string clashDir)
    {
        _port = port;
        _webRoot = webRoot;
        _clashDir = clashDir;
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

        string scriptPath = Path.Combine(_clashDir, @"profiles\sA480pUYUhl0.js");
        string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");
        bool scriptExists = File.Exists(scriptPath);
        bool generatedExists = File.Exists(generatedPath);
        DateTime scriptTime = scriptExists ? File.GetLastWriteTime(scriptPath) : DateTime.MinValue;
        DateTime genTime = generatedExists ? File.GetLastWriteTime(generatedPath) : DateTime.MinValue;

        result["configSync"] = new Dictionary<string, object>
        {
            { "scriptPath", scriptPath },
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

    private Dictionary<string, object> GetWhitelistInfo()
    {
        string scriptPath = Path.Combine(_clashDir, @"profiles\sA480pUYUhl0.js");
        string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");
        string content = File.Exists(scriptPath) ? File.ReadAllText(scriptPath, Encoding.UTF8) : "";

        var proxyRules = new List<string>();
        foreach (Match m in Regex.Matches(content, "`([^`]+\\$\\{PROXY\\})`"))
        {
            proxyRules.Add(m.Groups[1].Value.Replace("${PROXY}", "🔰 选择节点").Replace("\\\\", "\\"));
        }

        DateTime scriptTime = File.Exists(scriptPath) ? File.GetLastWriteTime(scriptPath) : DateTime.MinValue;
        DateTime genTime = File.Exists(generatedPath) ? File.GetLastWriteTime(generatedPath) : DateTime.MinValue;

        return new Dictionary<string, object>
        {
            { "scriptPath", scriptPath },
            { "scriptModified", File.Exists(scriptPath) ? scriptTime.ToString("yyyy-MM-dd HH:mm:ss") : "" },
            { "generatedModified", File.Exists(generatedPath) ? genTime.ToString("yyyy-MM-dd HH:mm:ss") : "" },
            { "needsReload", File.Exists(scriptPath) && File.Exists(generatedPath) && (scriptTime > genTime.AddSeconds(2)) },
            { "proxyRules", proxyRules },
            { "rawScript", content }
        };
    }

    private Dictionary<string, object> AddWhitelistRule(string ruleType, string value)
    {
        string scriptPath = Path.Combine(_clashDir, @"profiles\sA480pUYUhl0.js");
        if (!File.Exists(scriptPath))
        {
            throw new Exception("找不到扩展脚本文件: " + scriptPath);
        }

        string cleanType = (ruleType ?? "").Trim().ToUpperInvariant();
        string cleanVal = (value ?? "").Trim();
        if (string.IsNullOrEmpty(cleanVal))
        {
            throw new Exception("规则值不能为空");
        }
        if (cleanVal.IndexOf('`') >= 0 || cleanVal.IndexOf('\n') >= 0 || cleanVal.IndexOf('\r') >= 0 || cleanVal.IndexOf(',') >= 0)
        {
            throw new Exception("规则值包含非法字符");
        }

        var allowed = new HashSet<string> { "DOMAIN-SUFFIX", "DOMAIN", "DOMAIN-KEYWORD", "GEOSITE", "PROCESS-NAME", "PROCESS-PATH" };
        if (!allowed.Contains(cleanType))
        {
            throw new Exception("不支持的规则类型: " + cleanType);
        }

        string jsVal = cleanVal.Replace("\\", "\\\\");
        string newLine = string.Format("    `{0},{1},${{PROXY}}`,", cleanType, jsVal);

        string content = File.ReadAllText(scriptPath, Encoding.UTF8);
        if (content.IndexOf(newLine, StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return new Dictionary<string, object> { { "ok", true }, { "message", "该规则已存在，无需重复添加。" } };
        }

        string anchor = "\"MATCH,DIRECT\"";
        int idx = content.IndexOf(anchor, StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new Exception("扩展脚本中未找到 MATCH,DIRECT 锚点，无法安全插入。");
        }

        // Insert right before the comment or MATCH,DIRECT line
        int lineStart = content.LastIndexOf('\n', idx);
        if (lineStart < 0) lineStart = 0; else lineStart += 1;

        string updated = content.Insert(lineStart, newLine + "\r\n");
        File.WriteAllText(scriptPath, updated, new UTF8Encoding(false));

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "added", cleanType + "," + cleanVal },
            { "message", "已写入扩展脚本，请在 Clash Verge 中点击重载/保存以立即生效。" }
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
                    WriteJson(resp, 200, AddWhitelistRule(rType, rVal));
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

$server = New-Object ClashMonitorServer($Port, $webRoot, $clashDir)
try {
    $server.Start()
} finally {
    $server.Stop()
}
