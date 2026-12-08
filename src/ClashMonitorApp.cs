using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Clash 实时分流监控台")]
[assembly: AssemblyDescription("独立运行的 Clash Verge / Mihomo 实时分流监控桌面应用")]
[assembly: AssemblyProduct("ClashMonitor")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

public class ClashMonitorServer
{
    private readonly HttpListener _listener;
    private readonly string _webRoot;
    private readonly string _clashDir;
    private readonly int _port;
    private readonly JavaScriptSerializer _json;
    private readonly object _ruleLock = new object();
    private volatile bool _running;
    private Thread _listenThread;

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
                AppLogger.Log("Accept error: " + ex.Message);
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

    private string GetCurrentProxySelection(string groupName)
    {
        try
        {
            PipeHttpResponse resp = CallMihomoPipe("GET", "/proxies", null);
            if (resp.StatusCode < 200 || resp.StatusCode >= 300) return null;
            string json = Encoding.UTF8.GetString(resp.Body);
            var root = _json.Deserialize<Dictionary<string, object>>(json);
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

    private bool HotReloadMihomoFromGeneratedYaml(out string reloadError)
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

            string groupName = "🔰 选择节点";
            string prevSelected = GetCurrentProxySelection(groupName);
            string yamlText = File.ReadAllText(generatedPath, Encoding.UTF8);
            string bodyJson = _json.Serialize(new Dictionary<string, object> { { "payload", yamlText } });
            byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyJson);

            PipeHttpResponse resp = CallMihomoPipe("PUT", "/configs?force=true", bodyBytes);
            if (resp.StatusCode < 200 || resp.StatusCode >= 300)
            {
                reloadError = "Mihomo 返回状态码 " + resp.StatusCode + ": " + Encoding.UTF8.GetString(resp.Body);
                return false;
            }

            if (!string.IsNullOrEmpty(prevSelected))
            {
                string afterSelected = GetCurrentProxySelection(groupName);
                if (!string.Equals(afterSelected, prevSelected, StringComparison.Ordinal))
                {
                    try
                    {
                        string selBody = _json.Serialize(new Dictionary<string, object> { { "name", prevSelected } });
                        CallMihomoPipe("PUT", "/proxies/" + Uri.EscapeDataString(groupName), Encoding.UTF8.GetBytes(selBody));
                    }
                    catch { }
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
            var root = _json.Deserialize<Dictionary<string, object>>(json);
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

    private Dictionary<string, object> CheckHostStatus(string rawHost)
    {
        string host = NormalizeRuleValue("DOMAIN", rawHost);
        bool inProxy = false;
        string matchedRule = "";
        var removableRules = new List<Dictionary<string, string>>();
        var recentRules = new List<Dictionary<string, string>>();

        string scriptPath = Path.Combine(_clashDir, @"profiles\sA480pUYUhl0.js");
        string content = File.Exists(scriptPath) ? File.ReadAllText(scriptPath, Encoding.UTF8) : "";

        var allScriptRules = new List<Dictionary<string, string>>();
        foreach (Match m in Regex.Matches(content, "`([^`]+),\\$\\{PROXY\\}`"))
        {
            string inner = m.Groups[1].Value;
            int comma = inner.IndexOf(',');
            if (comma <= 0) continue;
            string rType = inner.Substring(0, comma).Trim().ToUpperInvariant();
            string rVal = inner.Substring(comma + 1).Trim().Replace("\\\\", "\\");
            var entry = new Dictionary<string, string>
            {
                { "type", rType },
                { "value", rVal }
            };
            allScriptRules.Add(entry);

            if (!string.IsNullOrEmpty(host) && HostMatchesRule(host, rType, rVal))
            {
                if (!inProxy)
                {
                    inProxy = true;
                    matchedRule = rType + "," + rVal;
                }
                if (rType == "DOMAIN" || rType == "DOMAIN-SUFFIX" || rType == "DOMAIN-KEYWORD")
                {
                    removableRules.Add(entry);
                }
            }
        }

        // 取脚本末尾最近添加的域名规则（排除默认列表里的常见最后一项前的？直接取末尾 8 条域名规则）
        for (int i = allScriptRules.Count - 1; i >= 0 && recentRules.Count < 8; i--)
        {
            string t = allScriptRules[i]["type"];
            if (t == "DOMAIN-SUFFIX" || t == "DOMAIN" || t == "DOMAIN-KEYWORD")
            {
                recentRules.Add(allScriptRules[i]);
            }
        }

        // 检查 Mihomo 实时连接（覆盖 GEOSITE 命中的域名，例如 google/youtube/openai）
        if (!inProxy && !string.IsNullOrEmpty(host))
        {
            try
            {
                PipeHttpResponse connResp = CallMihomoPipe("GET", "/connections", null);
                if (connResp.StatusCode >= 200 && connResp.StatusCode < 300)
                {
                    var root = _json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(connResp.Body));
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
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        string selectedNode = GetCurrentProxySelection("🔰 选择节点") ?? "";

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "host", host },
            { "inProxy", inProxy },
            { "matchedRule", matchedRule },
            { "matchedInScript", removableRules.Count > 0 },
            { "removableRules", removableRules },
            { "recentRules", recentRules },
            { "selectedNode", selectedNode },
            { "pipeConnected", !string.IsNullOrEmpty(FindMihomoPipe()) }
        };
    }

    private Dictionary<string, object> AddWhitelistRule(string ruleType, string value, bool autoReload, string closeHost)
    {
        string scriptPath = Path.Combine(_clashDir, @"profiles\sA480pUYUhl0.js");
        string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");
        if (!File.Exists(scriptPath))
        {
            throw new Exception("找不到扩展脚本文件: " + scriptPath);
        }

        string cleanType = (ruleType ?? "").Trim().ToUpperInvariant();
        string cleanVal = NormalizeRuleValue(cleanType, value);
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
        string newJsLine = string.Format("    `{0},{1},${{PROXY}}`,", cleanType, jsVal);
        string newYamlLine = string.Format("- {0},{1},🔰 选择节点", cleanType, cleanVal);

        bool alreadyInScript = false;
        bool reloaded = false;
        string reloadError = "";
        int closedCount = 0;

        lock (_ruleLock)
        {
            string content = File.ReadAllText(scriptPath, Encoding.UTF8);
            if (content.IndexOf(newJsLine, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                alreadyInScript = true;
            }
            else
            {
                string anchor = "\"MATCH,DIRECT\"";
                int idx = content.IndexOf(anchor, StringComparison.Ordinal);
                if (idx < 0)
                {
                    throw new Exception("扩展脚本中未找到 MATCH,DIRECT 锚点，无法安全插入。");
                }

                int lineStart = content.LastIndexOf('\n', idx);
                if (lineStart < 0) lineStart = 0; else lineStart += 1;

                string updated = content.Insert(lineStart, newJsLine + "\r\n");
                File.WriteAllText(scriptPath, updated, new UTF8Encoding(false));
            }

            if (File.Exists(generatedPath))
            {
                string yamlContent = File.ReadAllText(generatedPath, Encoding.UTF8);
                if (yamlContent.IndexOf(newYamlLine, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    string yamlAnchor = "- MATCH,DIRECT";
                    int yIdx = yamlContent.LastIndexOf(yamlAnchor, StringComparison.Ordinal);
                    if (yIdx >= 0)
                    {
                        int yLineStart = yamlContent.LastIndexOf('\n', yIdx);
                        if (yLineStart < 0) yLineStart = 0; else yLineStart += 1;
                        string updatedYaml = yamlContent.Insert(yLineStart, newYamlLine + "\n");
                        File.WriteAllText(generatedPath, updatedYaml, new UTF8Encoding(false));
                    }
                }
            }

            if (autoReload)
            {
                reloaded = HotReloadMihomoFromGeneratedYaml(out reloadError);
                string hostToClose = !string.IsNullOrEmpty(closeHost) ? closeHost : ((cleanType == "DOMAIN" || cleanType == "DOMAIN-SUFFIX") ? cleanVal : "");
                if (!string.IsNullOrEmpty(hostToClose))
                {
                    closedCount = CloseConnectionsForHost(hostToClose);
                }
            }
        }

        string msg;
        if (alreadyInScript && reloaded)
            msg = "该规则已在白名单中，已重新同步并热重载生效。";
        else if (alreadyInScript)
            msg = "该规则已存在，无需重复添加。";
        else if (reloaded)
            msg = "已加入代理白名单并热重载立即生效。";
        else
            msg = "已写入扩展脚本（热重载未成功：" + reloadError + "，请在 Clash Verge 中点击重载）。";

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "alreadyExists", alreadyInScript },
            { "added", cleanType + "," + cleanVal },
            { "reloaded", reloaded },
            { "reloadError", reloadError },
            { "closedConnections", closedCount },
            { "message", msg }
        };
    }

    private Dictionary<string, object> RemoveWhitelistRule(string ruleType, string value, bool autoReload, string closeHost)
    {
        string scriptPath = Path.Combine(_clashDir, @"profiles\sA480pUYUhl0.js");
        string generatedPath = Path.Combine(_clashDir, "clash-verge.yaml");
        if (!File.Exists(scriptPath))
        {
            throw new Exception("找不到扩展脚本文件: " + scriptPath);
        }

        string cleanType = (ruleType ?? "").Trim().ToUpperInvariant();
        string cleanVal = NormalizeRuleValue(cleanType, value);
        if (string.IsNullOrEmpty(cleanType) || string.IsNullOrEmpty(cleanVal))
        {
            throw new Exception("规则类型和值不能为空");
        }

        string jsVal = cleanVal.Replace("\\", "\\\\");
        string targetJsToken = string.Format("`{0},{1},${{PROXY}}`", cleanType, jsVal);
        string targetYamlLine = string.Format("- {0},{1},🔰 选择节点", cleanType, cleanVal);

        bool removedFromScript = false;
        bool reloaded = false;
        string reloadError = "";
        int closedCount = 0;

        lock (_ruleLock)
        {
            string[] lines = File.ReadAllLines(scriptPath, Encoding.UTF8);
            var kept = new List<string>(lines.Length);
            foreach (string line in lines)
            {
                if (line.IndexOf(targetJsToken, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    removedFromScript = true;
                    continue;
                }
                kept.Add(line);
            }
            if (removedFromScript)
            {
                File.WriteAllText(scriptPath, string.Join("\r\n", kept.ToArray()) + "\r\n", new UTF8Encoding(false));
            }

            if (File.Exists(generatedPath))
            {
                string[] yLines = File.ReadAllLines(generatedPath, Encoding.UTF8);
                var yKept = new List<string>(yLines.Length);
                bool yChanged = false;
                foreach (string line in yLines)
                {
                    if (string.Equals(line.Trim(), targetYamlLine, StringComparison.OrdinalIgnoreCase))
                    {
                        yChanged = true;
                        continue;
                    }
                    yKept.Add(line);
                }
                if (yChanged)
                {
                    File.WriteAllText(generatedPath, string.Join("\n", yKept.ToArray()) + "\n", new UTF8Encoding(false));
                }
            }

            if (autoReload)
            {
                reloaded = HotReloadMihomoFromGeneratedYaml(out reloadError);
                string hostToClose = !string.IsNullOrEmpty(closeHost) ? closeHost : ((cleanType == "DOMAIN" || cleanType == "DOMAIN-SUFFIX") ? cleanVal : "");
                if (!string.IsNullOrEmpty(hostToClose))
                {
                    closedCount = CloseConnectionsForHost(hostToClose);
                }
            }
        }

        return new Dictionary<string, object>
        {
            { "ok", true },
            { "removed", removedFromScript ? (cleanType + "," + cleanVal) : "" },
            { "found", removedFromScript },
            { "reloaded", reloaded },
            { "reloadError", reloadError },
            { "closedConnections", closedCount },
            { "message", removedFromScript ? (reloaded ? "已从代理白名单移除并热重载生效。" : "已从脚本移除（请在 Clash Verge 中重载）。") : "白名单中未找到该规则。" }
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
        resp.Headers["Access-Control-Allow-Origin"] = "*";
        resp.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, DELETE, OPTIONS";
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
                var payload = _json.Deserialize<Dictionary<string, object>>(bodyText);
                string rType = payload != null && payload.ContainsKey("type") && payload["type"] != null ? payload["type"].ToString() : "DOMAIN-SUFFIX";
                string rVal = payload != null && payload.ContainsKey("value") && payload["value"] != null ? payload["value"].ToString() : "";
                string closeHost = payload != null && payload.ContainsKey("closeHost") && payload["closeHost"] != null ? payload["closeHost"].ToString() : "";
                bool autoReload = !(payload != null && payload.ContainsKey("autoReload") && payload["autoReload"] is bool && !(bool)payload["autoReload"]);
                WriteJson(resp, 200, RemoveWhitelistRule(rType, rVal, autoReload, closeHost));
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
                    string rType = payload != null && payload.ContainsKey("type") && payload["type"] != null ? payload["type"].ToString() : "DOMAIN-SUFFIX";
                    string rVal = payload != null && payload.ContainsKey("value") && payload["value"] != null ? payload["value"].ToString() : "";
                    string closeHost = payload != null && payload.ContainsKey("closeHost") && payload["closeHost"] != null ? payload["closeHost"].ToString() : "";
                    bool autoReload = !(payload != null && payload.ContainsKey("autoReload") && payload["autoReload"] is bool && !(bool)payload["autoReload"]);
                    WriteJson(resp, 200, AddWhitelistRule(rType, rVal, autoReload, closeHost));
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

public static class AppLogger
{
    private static readonly object _lock = new object();

    public static void Log(string msg)
    {
        try
        {
            lock (_lock)
            {
                string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "monitor.log");
                string line = string.Format("[{0}] {1}{2}", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), msg, Environment.NewLine);
                File.AppendAllText(logPath, line, Encoding.UTF8);
            }
        }
        catch { }
    }
}

public static class StartupHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClashMonitor";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                if (key == null) return false;
                object val = key.GetValue(ValueName);
                return val != null && !string.IsNullOrEmpty(val.ToString());
            }
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enable)
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
        {
            if (key == null) return;
            if (enable)
            {
                string exePath = Application.ExecutablePath;
                key.SetValue(ValueName, string.Format("\"{0}\" --autostart", exePath));
            }
            else
            {
                if (key.GetValue(ValueName) != null)
                {
                    key.DeleteValue(ValueName, false);
                }
            }
        }
    }
}

public class TrayAppContext : ApplicationContext
{
    private const int DefaultPort = 17890;
    private readonly int _port;
    private readonly string _baseDir;
    private readonly string _webRoot;
    private readonly string _clashDir;
    private ClashMonitorServer _server;
    private NotifyIcon _trayIcon;
    private ToolStripMenuItem _autoStartItem;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    public TrayAppContext(int port, bool openBrowserOnStart)
    {
        _port = port;
        _baseDir = AppDomain.CurrentDomain.BaseDirectory;
        _webRoot = Path.Combine(_baseDir, "web");
        _clashDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "io.github.clash-verge-rev.clash-verge-rev");

        InitTrayIcon();
        StartServer();

        if (openBrowserOnStart)
        {
            OpenDashboard();
        }
    }

    private Icon LoadOrCreateIcon()
    {
        try
        {
            string icoPath = Path.Combine(_baseDir, "app.ico");
            if (File.Exists(icoPath))
            {
                return new Icon(icoPath);
            }
        }
        catch { }

        using (Bitmap bmp = new Bitmap(32, 32))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(217, 119, 87)))
            {
                g.FillEllipse(bg, 1, 1, 30, 30);
            }
            using (Pen pen = new Pen(Color.White, 2.2f))
            {
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawPolygon(pen, new PointF[] {
                    new PointF(16, 7),
                    new PointF(24, 11.5f),
                    new PointF(16, 16),
                    new PointF(8, 11.5f)
                });
                g.DrawLines(pen, new PointF[] {
                    new PointF(8, 16.5f),
                    new PointF(16, 21),
                    new PointF(24, 16.5f)
                });
                g.DrawLines(pen, new PointF[] {
                    new PointF(8, 21.5f),
                    new PointF(16, 25.5f),
                    new PointF(24, 21.5f)
                });
            }
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                return (Icon)Icon.FromHandle(hIcon).Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
    }

    private void InitTrayIcon()
    {
        ContextMenuStrip menu = new ContextMenuStrip();

        ToolStripMenuItem openItem = new ToolStripMenuItem(string.Format("打开监控台 (127.0.0.1:{0})", _port));
        openItem.Font = new Font(openItem.Font, FontStyle.Bold);
        openItem.Click += delegate { OpenDashboard(); };

        _autoStartItem = new ToolStripMenuItem("开机自动启动");
        _autoStartItem.CheckOnClick = false;
        _autoStartItem.Checked = StartupHelper.IsAutoStartEnabled();
        _autoStartItem.Click += delegate { ToggleAutoStart(); };

        ToolStripMenuItem openDirItem = new ToolStripMenuItem("打开安装目录");
        openDirItem.Click += delegate
        {
            try { Process.Start("explorer.exe", _baseDir); } catch { }
        };

        ToolStripMenuItem restartItem = new ToolStripMenuItem("重启监控服务");
        restartItem.Click += delegate { RestartServer(); };

        ToolStripMenuItem exitItem = new ToolStripMenuItem("退出 Clash 监控");
        exitItem.Click += delegate { ExitApp(); };

        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(openDirItem);
        menu.Items.Add(restartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new NotifyIcon();
        _trayIcon.Icon = LoadOrCreateIcon();
        _trayIcon.Text = string.Format("Clash 实时分流监控台 (:{0})", _port);
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.Visible = true;
        _trayIcon.DoubleClick += delegate { OpenDashboard(); };
    }

    private void StartServer()
    {
        try
        {
            _server = new ClashMonitorServer(_port, _webRoot, _clashDir);
            _server.StartBackground();
            AppLogger.Log("Server started on http://127.0.0.1:" + _port + "/");
        }
        catch (Exception ex)
        {
            AppLogger.Log("StartServer error: " + ex.Message);
            MessageBox.Show(
                "启动监控服务失败（端口 " + _port + " 可能已被占用）：\n" + ex.Message,
                "Clash 监控台",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error
            );
        }
    }

    private void RestartServer()
    {
        try
        {
            if (_server != null) _server.Stop();
            StartServer();
            _trayIcon.ShowBalloonTip(2000, "Clash 监控台", "监控服务已重启运行", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            AppLogger.Log("RestartServer error: " + ex.Message);
        }
    }

    private void ToggleAutoStart()
    {
        try
        {
            bool next = !_autoStartItem.Checked;
            StartupHelper.SetAutoStart(next);
            _autoStartItem.Checked = StartupHelper.IsAutoStartEnabled();
            _trayIcon.ShowBalloonTip(
                2000,
                "Clash 监控台",
                _autoStartItem.Checked ? "已开启开机自动启动" : "已关闭开机自动启动",
                ToolTipIcon.Info
            );
        }
        catch (Exception ex)
        {
            MessageBox.Show("修改开机自启失败：\n" + ex.Message, "Clash 监控台", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OpenDashboard()
    {
        try
        {
            Process.Start(string.Format("http://127.0.0.1:{0}/", _port));
        }
        catch (Exception ex)
        {
            AppLogger.Log("OpenDashboard error: " + ex.Message);
        }
    }

    private void ExitApp()
    {
        try
        {
            if (_server != null) _server.Stop();
        }
        catch { }

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        AppLogger.Log("Application exited.");
        ExitThread();
    }
}

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        int port = 17890;
        bool isAutoStart = false;
        bool noBrowser = false;

        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a.Equals("--autostart", StringComparison.OrdinalIgnoreCase))
                {
                    isAutoStart = true;
                }
                else if (a.Equals("--no-browser", StringComparison.OrdinalIgnoreCase))
                {
                    noBrowser = true;
                }
                else if (a.Equals("--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    int p;
                    if (int.TryParse(args[i + 1], out p) && p > 0 && p < 65536) port = p;
                    i++;
                }
            }
        }

        bool createdNew;
        using (Mutex mutex = new Mutex(true, "Local\\ClashMonitorTrayApp_" + port, out createdNew))
        {
            if (!createdNew)
            {
                // 已在后台运行：手动点击时直接打开监控网页
                if (!isAutoStart && !noBrowser)
                {
                    try { Process.Start(string.Format("http://127.0.0.1:{0}/", port)); } catch { }
                }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayAppContext(port, !isAutoStart && !noBrowser));
        }
    }
}
