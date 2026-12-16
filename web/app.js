let activeProxyGroup = "🚀 主代理";
let selectedNodesGroup = null;
const PREFERRED_PROXY_GROUPS = ["🚀 主代理", "🔰 选择节点", "Proxy", "PROXY", "节点选择"];
const AI_GROUP_CANDIDATES = ["🤖 AI / Google", "AI / Google", "AI"];
const PRIORITY_GROUP_ORDER = [
  "🚀 主代理",
  "🤖 AI / Google",
  "⚡ AI 故障转移",
  "🇺🇸 美国自动",
  "🇸🇬 新加坡自动"
];
const MAX_POINTS = 60;
const CONN_PAGE_STEP = 40;
const RULES_PAGE_STEP = 50;
const DELAY_TEST_CONCURRENCY = 6;

const MULTI_PART_SUFFIXES = new Set([
  "co.uk", "org.uk", "ac.uk", "gov.uk", "me.uk",
  "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn",
  "com.hk", "org.hk", "edu.hk", "gov.hk",
  "com.tw", "org.tw", "edu.tw", "gov.tw", "idv.tw",
  "co.jp", "ne.jp", "or.jp", "ac.jp", "go.jp",
  "co.kr", "or.kr", "go.kr", "ac.kr",
  "com.au", "net.au", "org.au", "edu.au",
  "com.sg", "org.sg", "edu.sg",
  "com.br", "com.mx", "com.tr", "com.ua", "com.vn", "com.my", "com.ph", "com.ar",
  "co.in", "co.nz", "co.id", "co.th", "co.za", "co.il",
  "github.io", "gitlab.io", "pages.dev", "vercel.app", "netlify.app",
  "workers.dev", "onrender.com", "herokuapp.com", "appspot.com",
  "blogspot.com", "wordpress.com"
]);

let isPaused = false;
let isPollingLive = false;
let wasPipeDisconnected = false;
let currentMode = "";
let currentTab = "connections";
let connFilter = "all";
let connDisplayLimit = CONN_PAGE_STEP;
let lastConnFilteredCount = 0;

let nodeFilter = "all";
let nodeSortByDelay = false;
let isTestingAllNodes = false;

let liveRuleFilter = "all";
let liveRuleDisplayLimit = RULES_PAGE_STEP;
let lastRulesFilteredCount = 0;
let allGroupsExpanded = false;

let latestConnections = [];
let latestProxies = null;
let latestRules = [];
let latestWhitelistRules = [];
let defaultProxyGroup = activeProxyGroup;

let lastDownTotal = null;
let lastUpTotal = null;
let lastSampleTime = null;
let chartHoverIdx = null;
let chartCurrentMax = 1024;

const speedHistory = [];
for (let i = 0; i < MAX_POINTS; i++) {
  speedHistory.push({ down: 0, up: 0 });
}

/* ---------- Formatting & Helpers ---------- */

function fmtBytes(bytes) {
  if (!bytes || bytes < 0) return "0 B";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let idx = 0;
  let val = bytes;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return val.toFixed(idx === 0 ? 0 : val >= 100 ? 0 : 1) + " " + units[idx];
}

function fmtSpeed(bps) {
  return fmtBytes(bps) + "/s";
}

function fmtDuration(isoStart) {
  if (!isoStart) return "--";
  const sec = Math.max(0, Math.floor((Date.now() - new Date(isoStart).getTime()) / 1000));
  if (sec < 60) return sec + "s";
  const min = Math.floor(sec / 60);
  if (min < 60) return min + "m " + (sec % 60) + "s";
  const hr = Math.floor(min / 60);
  return hr + "h " + (min % 60) + "m";
}

function escapeHtml(str) {
  if (str === null || str === undefined) return "";
  return String(str)
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function isDirectChain(chains) {
  if (!Array.isArray(chains) || chains.length === 0) return true;
  return chains[0] === "DIRECT" || chains[chains.length - 1] === "DIRECT";
}

function isIpOrLocalHost(host) {
  if (!host) return true;
  const h = host.toLowerCase().trim();
  if (!h || h === "localhost" || h.endsWith(".local") || h.endsWith(".localhost")) return true;
  if (/^\d{1,3}(\.\d{1,3}){3}$/.test(h)) return true;
  if (h.includes(":") || h.startsWith("[")) return true;
  return !h.includes(".");
}

function extractRootDomain(host) {
  const clean = (host || "").trim().toLowerCase().replace(/\.+$/, "");
  if (!clean || isIpOrLocalHost(clean)) return clean;
  const parts = clean.split(".").filter(Boolean);
  if (parts.length <= 2) return clean;
  const lastTwo = parts.slice(-2).join(".");
  if (MULTI_PART_SUFFIXES.has(lastTwo) && parts.length >= 3) {
    return parts.slice(-3).join(".");
  }
  return lastTwo;
}

async function apiJson(url, options) {
  const res = await fetch(url, options);
  const text = await res.text();
  if (!res.ok) {
    let errMsg = text || ("HTTP " + res.status);
    try {
      const parsed = JSON.parse(text);
      if (parsed && (parsed.error || parsed.message)) {
        errMsg = parsed.error || parsed.message;
      }
    } catch {}
    throw new Error(errMsg);
  }
  return text ? JSON.parse(text) : {};
}

function showToast(message, type) {
  const container = document.getElementById("toastContainer");
  if (!container) return;
  const el = document.createElement("div");
  el.className = "toast " + (type === "err" ? "toast-err" : "toast-ok");
  el.textContent = message;
  container.appendChild(el);
  setTimeout(() => {
    el.style.opacity = "0";
    el.style.transition = "opacity 0.2s ease";
    setTimeout(() => el.remove(), 220);
  }, 2600);
}

/* ---------- Theme Toggle ---------- */

function toggleTheme() {
  const html = document.documentElement;
  const next = html.getAttribute("data-theme") === "dark" ? "light" : "dark";
  html.setAttribute("data-theme", next);
  try {
    localStorage.setItem("clash-monitor-theme", next);
  } catch (e) {}
}

/* ---------- Tabs & Controls ---------- */

function switchTab(tab) {
  currentTab = tab;
  document.querySelectorAll(".tab").forEach((el) => {
    const active = el.dataset.tab === tab;
    el.classList.toggle("active", active);
    el.setAttribute("aria-selected", active ? "true" : "false");
  });
  document.querySelectorAll(".tab-content").forEach((el) => {
    el.classList.toggle("active", el.id === "tab-" + tab);
  });

  document.getElementById("connControls").classList.toggle("hidden", tab !== "connections");
  document.getElementById("procControls").classList.toggle("hidden", tab !== "processes");

  if (tab === "connections") renderConnections();
  if (tab === "processes") renderProcessSummary();
  if (tab === "nodes") fetchProxies();
  if (tab === "rules") {
    fetchRules();
    fetchWhitelist();
  }
}

function setConnFilter(filter) {
  connFilter = filter;
  connDisplayLimit = CONN_PAGE_STEP;
  document.querySelectorAll("#connControls .pill").forEach((el) => {
    el.classList.toggle("active", el.dataset.filter === filter);
  });
  renderConnections();
}

function togglePause() {
  isPaused = !isPaused;
  const btn = document.getElementById("btnPause");
  const label = document.getElementById("btnPauseLabel");
  const pulse = document.getElementById("livePulse");
  label.textContent = isPaused ? "恢复刷新" : "暂停刷新";
  btn.classList.toggle("is-active", isPaused);
  pulse.classList.toggle("paused", isPaused);
  if (!isPaused) {
    lastSampleTime = null;
    pollLive();
  }
}

/* ---------- Polling: Connections & Traffic ---------- */

async function pollLive() {
  if (isPaused || document.hidden || isPollingLive) return;
  isPollingLive = true;
  try {
    const data = await apiJson("/api/mihomo/connections");
    const now = Date.now();
    const downTotal = data.downloadTotal || 0;
    const upTotal = data.uploadTotal || 0;

    let downSpeed = 0;
    let upSpeed = 0;
    if (lastSampleTime !== null && now > lastSampleTime) {
      const dt = (now - lastSampleTime) / 1000;
      if (dt > 0 && dt < 15) {
        downSpeed = Math.max(0, (downTotal - lastDownTotal) / dt);
        upSpeed = Math.max(0, (upTotal - lastUpTotal) / dt);
      }
    }
    lastDownTotal = downTotal;
    lastUpTotal = upTotal;
    lastSampleTime = now;

    speedHistory.push({ down: downSpeed, up: upSpeed });
    if (speedHistory.length > MAX_POINTS) speedHistory.shift();

    document.getElementById("downSpeed").textContent = fmtSpeed(downSpeed);
    document.getElementById("upSpeed").textContent = "↑ " + fmtSpeed(upSpeed);
    document.getElementById("totalDown").textContent = fmtBytes(downTotal);
    document.getElementById("totalUp").textContent = fmtBytes(upTotal);
    if (data.memory) {
      document.getElementById("coreMemory").textContent = fmtBytes(data.memory);
    }

    latestConnections = Array.isArray(data.connections) ? data.connections : [];
    updateConnectionStats();
    renderSpeedChart();

    if (currentTab === "connections") renderConnections();
    if (currentTab === "processes") renderProcessSummary();

    document.getElementById("pipeStatusDot").className = "dot dot-ok";
    if (wasPipeDisconnected) {
      wasPipeDisconnected = false;
      pollSystemAndMeta();
      fetchProxies();
    }
  } catch (err) {
    wasPipeDisconnected = true;
    document.getElementById("pipeStatusDot").className = "dot dot-err";
    document.getElementById("mihomoVersion").textContent = "管道断开: " + err.message;
  } finally {
    isPollingLive = false;
  }
}

function updateConnectionStats() {
  let proxyCount = 0;
  let directCount = 0;
  let proxyBytes = 0;
  let directBytes = 0;
  const procSet = new Set();

  for (const c of latestConnections) {
    const total = (c.download || 0) + (c.upload || 0);
    if (isDirectChain(c.chains)) {
      directCount++;
      directBytes += total;
    } else {
      proxyCount++;
      proxyBytes += total;
    }
    procSet.add((c.metadata && c.metadata.process) || "(系统/未知)");
  }

  const totalCount = latestConnections.length;
  document.getElementById("connTotal").textContent = totalCount;
  document.getElementById("connProxy").textContent = proxyCount;
  document.getElementById("connDirect").textContent = directCount;
  document.getElementById("proxyTraffic").textContent = fmtBytes(proxyBytes);
  document.getElementById("directTraffic").textContent = fmtBytes(directBytes);
  document.getElementById("tabCountConn").textContent = totalCount;
  document.getElementById("tabCountProc").textContent = procSet.size;

  const pPct = totalCount > 0 ? Math.round((proxyCount / totalCount) * 100) : 50;
  document.getElementById("ratioProxy").style.width = pPct + "%";
  document.getElementById("ratioDirect").style.width = (100 - pPct) + "%";
  document.getElementById("ratioPercentLabel").textContent = totalCount > 0 ? ("代理 " + pPct + "%") : "暂无连接";
}

/* ---------- Smooth Cubic SVG Speed Chart ---------- */

function buildSmoothPath(points, baselineY) {
  if (points.length === 0) return { line: "", area: "" };
  let d = `M${points[0].x.toFixed(1)},${points[0].y.toFixed(1)}`;
  for (let i = 0; i < points.length - 1; i++) {
    const p0 = points[Math.max(0, i - 1)];
    const p1 = points[i];
    const p2 = points[i + 1];
    const p3 = points[Math.min(points.length - 1, i + 2)];

    let cp1x = p1.x + (p2.x - p0.x) / 6;
    let cp1y = p1.y + (p2.y - p0.y) / 6;
    let cp2x = p2.x - (p3.x - p1.x) / 6;
    let cp2y = p2.y - (p3.y - p1.y) / 6;

    // Clamp control points so curve never dips below baseline or above top padding
    const minY = 14;
    cp1y = Math.max(minY, Math.min(baselineY, cp1y));
    cp2y = Math.max(minY, Math.min(baselineY, cp2y));

    d += ` C${cp1x.toFixed(1)},${cp1y.toFixed(1)} ${cp2x.toFixed(1)},${cp2y.toFixed(1)} ${p2.x.toFixed(1)},${p2.y.toFixed(1)}`;
  }
  const last = points[points.length - 1];
  const first = points[0];
  const area = `${d} L${last.x.toFixed(1)},${baselineY.toFixed(1)} L${first.x.toFixed(1)},${baselineY.toFixed(1)} Z`;
  return { line: d, area };
}

function renderSpeedChart() {
  const w = 640;
  const baselineY = 156;
  const padTop = 22;
  const usableH = baselineY - padTop;

  let maxVal = 1024;
  for (const pt of speedHistory) {
    if (pt.down > maxVal) maxVal = pt.down;
    if (pt.up > maxVal) maxVal = pt.up;
  }
  chartCurrentMax = maxVal;
  document.getElementById("chartMaxLabel").textContent = "峰值 " + fmtSpeed(maxVal);

  const stepX = w / (MAX_POINTS - 1);
  const downPts = speedHistory.map((pt, idx) => ({
    x: idx * stepX,
    y: baselineY - (pt.down / maxVal) * usableH
  }));
  const upPts = speedHistory.map((pt, idx) => ({
    x: idx * stepX,
    y: baselineY - (pt.up / maxVal) * usableH
  }));

  const downP = buildSmoothPath(downPts, baselineY);
  const upP = buildSmoothPath(upPts, baselineY);

  document.getElementById("lineDown").setAttribute("d", downP.line);
  document.getElementById("areaDown").setAttribute("d", downP.area);
  document.getElementById("lineUp").setAttribute("d", upP.line);
  document.getElementById("areaUp").setAttribute("d", upP.area);

  if (chartHoverIdx !== null) {
    updateChartHover(chartHoverIdx);
  }
}

function updateChartHover(idx) {
  const hoverLine = document.getElementById("chartHoverLine");
  const dotDown = document.getElementById("chartDotDown");
  const dotUp = document.getElementById("chartDotUp");
  const tooltip = document.getElementById("chartTooltip");
  const wrap = document.getElementById("chartWrap");

  if (idx === null || idx < 0 || idx >= speedHistory.length) {
    hoverLine.classList.add("hidden");
    dotDown.classList.add("hidden");
    dotUp.classList.add("hidden");
    tooltip.classList.add("hidden");
    return;
  }

  const w = 640;
  const baselineY = 156;
  const padTop = 22;
  const usableH = baselineY - padTop;
  const stepX = w / (MAX_POINTS - 1);
  const pt = speedHistory[idx];

  const x = idx * stepX;
  const yDown = baselineY - (pt.down / chartCurrentMax) * usableH;
  const yUp = baselineY - (pt.up / chartCurrentMax) * usableH;

  hoverLine.setAttribute("x1", x.toFixed(1));
  hoverLine.setAttribute("x2", x.toFixed(1));
  dotDown.setAttribute("cx", x.toFixed(1));
  dotDown.setAttribute("cy", yDown.toFixed(1));
  dotUp.setAttribute("cx", x.toFixed(1));
  dotUp.setAttribute("cy", yUp.toFixed(1));

  hoverLine.classList.remove("hidden");
  dotDown.classList.remove("hidden");
  dotUp.classList.remove("hidden");

  const secsAgo = MAX_POINTS - 1 - idx;
  const timeText = secsAgo === 0 ? "当前" : `-${secsAgo}s`;
  tooltip.innerHTML =
    `<div class="muted" style="margin-bottom:2px;">${timeText}</div>` +
    `<div class="text-sage">↓ ${fmtSpeed(pt.down)}</div>` +
    `<div class="text-terracotta">↑ ${fmtSpeed(pt.up)}</div>`;
  tooltip.classList.remove("hidden");

  const pct = idx / (MAX_POINTS - 1);
  const wrapW = wrap.clientWidth || 600;
  const leftPx = pct * wrapW;
  if (pct > 0.72) {
    tooltip.style.left = "auto";
    tooltip.style.right = Math.max(8, wrapW - leftPx + 12) + "px";
  } else {
    tooltip.style.right = "auto";
    tooltip.style.left = Math.max(8, leftPx + 12) + "px";
  }
}

/* ---------- Connections Table ---------- */

function renderConnections() {
  const q = (document.getElementById("connSearch").value || "").trim().toLowerCase();
  const filtered = latestConnections.filter((c) => {
    const direct = isDirectChain(c.chains);
    if (connFilter === "proxy" && direct) return false;
    if (connFilter === "direct" && !direct) return false;
    if (!q) return true;
    const m = c.metadata || {};
    const hay = [
      m.process || "",
      m.host || "",
      m.destinationIP || "",
      c.rule || "",
      c.rulePayload || "",
      (c.chains || []).join(" ")
    ].join(" ").toLowerCase();
    return hay.includes(q);
  });

  filtered.sort((a, b) => {
    const da = isDirectChain(a.chains) ? 1 : 0;
    const db = isDirectChain(b.chains) ? 1 : 0;
    if (da !== db) return da - db;
    return ((b.download || 0) + (b.upload || 0)) - ((a.download || 0) + (a.upload || 0));
  });

  const tbody = document.getElementById("connTableBody");
  const footer = document.getElementById("connTableFooter");
  lastConnFilteredCount = filtered.length;

  if (filtered.length === 0) {
    tbody.innerHTML = '<tr><td colspan="7" class="empty-cell">当前没有匹配的活跃连接</td></tr>';
    footer.classList.add("hidden");
    return;
  }

  const visible = filtered.slice(0, connDisplayLimit);
  tbody.innerHTML = visible.map((c) => {
    const m = c.metadata || {};
    const direct = isDirectChain(c.chains);
    const rawHost = m.host || "";
    const host = rawHost || m.destinationIP || "--";
    const target = host + (m.destinationPort ? ":" + m.destinationPort : "");
    const proc = m.process || "(系统/未知)";
    const ruleText = c.rulePayload ? `${c.rule}(${c.rulePayload})` : (c.rule || "--");
    const chainLabel = direct
      ? '<span class="badge badge-direct">原生 · DIRECT</span>'
      : `<span class="badge badge-proxy">代理 · ${escapeHtml((c.chains || [])[0] || "PROXY")}</span>`;

    let quickBtn = "";
    if (rawHost && !isIpOrLocalHost(rawHost)) {
      const rootDomain = extractRootDomain(rawHost);
      quickBtn = direct
        ? `<button class="btn-xs btn-xs-proxy" type="button" data-route-host="${escapeHtml(rawHost)}" data-route-target="PROXY" title="将 ${escapeHtml(rootDomain)} 加入代理白名单并立即生效">+代理</button>`
        : `<button class="btn-xs btn-xs-direct" type="button" data-route-host="${escapeHtml(rawHost)}" data-route-target="DIRECT" title="将 ${escapeHtml(rootDomain)} 设为强制直连并立即生效">改直连</button>`;
    }

    return `
      <tr>
        <td class="proc-cell" title="${escapeHtml(m.processPath || proc)}">${escapeHtml(proc)}</td>
        <td class="host-cell" title="${escapeHtml(target)}">${escapeHtml(target)}</td>
        <td>${chainLabel}</td>
        <td class="rule-cell" title="${escapeHtml(ruleText)}">${escapeHtml(ruleText)}</td>
        <td class="traffic-cell"><span class="text-sage">↓${fmtBytes(c.download)}</span><span class="text-terracotta">↑${fmtBytes(c.upload)}</span></td>
        <td class="muted num-cell">${fmtDuration(c.start)}</td>
        <td class="col-action"><div class="action-btn-group">${quickBtn}<button class="btn-xs" type="button" data-close-id="${escapeHtml(c.id)}">断开</button></div></td>
      </tr>
    `;
  }).join("");

  if (filtered.length > CONN_PAGE_STEP) {
    footer.classList.remove("hidden");
    document.getElementById("connFooterInfo").textContent =
      `当前显示 ${visible.length} / 共 ${filtered.length} 条连接`;
    const hasMore = visible.length < filtered.length;
    document.getElementById("btnConnMore").classList.toggle("hidden", !hasMore);
    document.getElementById("btnConnAll").textContent = hasMore ? "展开全部" : "收起至前 " + CONN_PAGE_STEP + " 条";
  } else {
    footer.classList.add("hidden");
  }
}

async function quickRouteHost(rawHost, targetChoice) {
  const rootDomain = extractRootDomain(rawHost);
  if (!rootDomain) return;
  try {
    const res = await apiJson("/api/whitelist", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        type: "DOMAIN-SUFFIX",
        value: rootDomain,
        target: targetChoice,
        autoReload: true,
        closeHost: rawHost
      })
    });
    showToast(res.message || `已将 ${rootDomain} 设为 ${targetChoice}`, "ok");
    fetchWhitelist();
    fetchRules();
    pollLive();
  } catch (e) {
    showToast("添加规则失败: " + e.message, "err");
  }
}

/* ---------- Process Summary Table ---------- */

function renderProcessSummary() {
  const q = (document.getElementById("procSearch").value || "").trim().toLowerCase();
  const map = new Map();

  for (const c of latestConnections) {
    const m = c.metadata || {};
    const proc = m.process || "(系统/未知)";
    if (!map.has(proc)) {
      map.set(proc, { proc, proxyCnt: 0, directCnt: 0, proxyBytes: 0, directBytes: 0, hosts: new Set() });
    }
    const item = map.get(proc);
    const bytes = (c.download || 0) + (c.upload || 0);
    if (isDirectChain(c.chains)) {
      item.directCnt++;
      item.directBytes += bytes;
    } else {
      item.proxyCnt++;
      item.proxyBytes += bytes;
    }
    if (m.host) item.hosts.add(m.host);
    else if (m.destinationIP) item.hosts.add(m.destinationIP);
  }

  let rows = Array.from(map.values());
  if (q) {
    rows = rows.filter((r) => {
      const hostsStr = Array.from(r.hosts).join(" ").toLowerCase();
      return r.proc.toLowerCase().includes(q) || hostsStr.includes(q);
    });
  }

  rows.sort((a, b) => (b.proxyCnt - a.proxyCnt) || ((b.proxyBytes + b.directBytes) - (a.proxyBytes + a.directBytes)));

  const tbody = document.getElementById("procTableBody");
  if (rows.length === 0) {
    tbody.innerHTML = '<tr><td colspan="7" class="empty-cell">暂无匹配的活跃进程连接</td></tr>';
    return;
  }

  tbody.innerHTML = rows.map((r) => {
    let tag = '<span class="badge badge-direct">纯原生 IP</span>';
    if (r.proxyCnt > 0 && r.directCnt > 0) tag = '<span class="badge badge-warn">混合分流</span>';
    else if (r.proxyCnt > 0) tag = '<span class="badge badge-proxy">纯代理 IP</span>';

    const allHosts = Array.from(r.hosts);
    const sampleHosts = allHosts.slice(0, 3).join(", ") + (allHosts.length > 3 ? ` 等 ${allHosts.length} 个` : "");
    return `
      <tr class="proc-row-clickable" data-filter-proc="${escapeHtml(r.proc)}" title="点击在实时连接中筛选 ${escapeHtml(r.proc)}">
        <td class="proc-cell">${escapeHtml(r.proc)}</td>
        <td>${tag}</td>
        <td class="num-cell"><strong class="text-sage">${r.proxyCnt}</strong></td>
        <td class="num-cell"><strong class="text-slate">${r.directCnt}</strong></td>
        <td class="num-cell">${fmtBytes(r.proxyBytes)}</td>
        <td class="num-cell">${fmtBytes(r.directBytes)}</td>
        <td class="host-cell" title="${escapeHtml(allHosts.join(', '))}">${escapeHtml(sampleHosts || "--")}</td>
      </tr>
    `;
  }).join("");
}

async function closeConnection(id) {
  try {
    await apiJson("/api/mihomo/connections/" + encodeURIComponent(id), { method: "DELETE" });
    showToast("已断开该连接", "ok");
    pollLive();
  } catch (e) {
    showToast("断开失败: " + e.message, "err");
  }
}

async function closeAllConnections() {
  if (!confirm("确定要断开当前所有活跃连接吗？")) return;
  try {
    await apiJson("/api/mihomo/connections", { method: "DELETE" });
    showToast("已断开所有活跃连接", "ok");
    pollLive();
  } catch (e) {
    showToast("操作失败: " + e.message, "err");
  }
}

/* ---------- System Info & Config ---------- */

function updateModeButtons(mode) {
  const normalized = (mode || "").toLowerCase();
  currentMode = normalized;
  document.querySelectorAll("#modeSwitcher .mode-btn").forEach((btn) => {
    btn.classList.toggle("active", btn.dataset.mode === normalized);
  });
}

async function switchClashMode(mode) {
  if (!mode || mode === currentMode) return;
  const btns = document.querySelectorAll("#modeSwitcher .mode-btn");
  btns.forEach((b) => { b.disabled = true; });
  try {
    await apiJson("/api/mihomo/configs", {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ mode })
    });
    updateModeButtons(mode);
    const labelMap = { rule: "规则模式", global: "全局模式", direct: "直连模式" };
    showToast("已切换为 " + (labelMap[mode] || mode), "ok");
    pollLive();
  } catch (e) {
    showToast("切换模式失败: " + e.message, "err");
  } finally {
    btns.forEach((b) => { b.disabled = false; });
  }
}

async function pollSystemAndMeta() {
  if (document.hidden) return;
  try {
    const [sys, ver, cfg] = await Promise.all([
      apiJson("/api/system"),
      apiJson("/api/mihomo/version").catch(() => null),
      apiJson("/api/mihomo/configs").catch(() => null)
    ]);

    if (ver && ver.version) {
      document.getElementById("mihomoVersion").textContent = "Mihomo " + ver.version + " · 命名管道已连通";
    }
    if (cfg && cfg.mode) {
      updateModeButtons(cfg.mode);
    }

    const tunEl = document.getElementById("tunBadge");
    if (sys.tunAdapter && sys.tunAdapter.up) {
      tunEl.className = "badge badge-proxy";
      tunEl.textContent = "已开启 (" + sys.tunAdapter.name + ")";
    } else {
      tunEl.className = "badge badge-err";
      tunEl.textContent = "未开启";
    }

    const spEl = document.getElementById("sysProxyBadge");
    if (sys.systemProxy && sys.systemProxy.enabled) {
      spEl.className = "badge badge-warn";
      spEl.textContent = "已开启 (" + sys.systemProxy.server + ")";
    } else {
      spEl.className = "badge badge-direct";
      spEl.textContent = "已关闭 (推荐)";
    }

    const pills = (sys.processes || []).map((p) => {
      const dot = p.running ? "dot-ok" : "dot-err";
      const extra = p.running ? `PID ${p.pid} · ${p.memoryMB} MB` : "未运行";
      return `<span class="proc-pill"><i class="dot ${dot}"></i><span>${escapeHtml(p.name)}</span><span class="muted">${extra}</span></span>`;
    });
    pills.push(`<span class="proc-pill"><i class="dot ${sys.serviceStatus === "Running" ? "dot-ok" : "dot-err"}"></i><span>服务: ${escapeHtml(sys.serviceStatus)}</span></span>`);
    document.getElementById("procPills").innerHTML = pills.join("");

    const banner = document.getElementById("reloadBanner");
    if (sys.configSync && sys.configSync.needsReload) {
      banner.classList.remove("hidden");
      document.getElementById("bannerScriptTime").textContent = sys.configSync.scriptModified;
      document.getElementById("bannerGenTime").textContent = sys.configSync.generatedModified;
    } else {
      banner.classList.add("hidden");
    }
  } catch (err) {
    console.error("System poll error:", err);
  }
}

/* ---------- Proxies & Nodes ---------- */

function getLastDelay(node) {
  if (!node || !Array.isArray(node.history) || node.history.length === 0) return 0;
  return node.history[node.history.length - 1].delay || 0;
}

function resolveLeafNode(proxies, startName) {
  if (!proxies || !startName) return { leafName: startName || "--", chain: [], delay: 0 };
  const visited = new Set();
  const chain = [];
  let cur = startName;
  while (cur && !visited.has(cur)) {
    visited.add(cur);
    chain.push(cur);
    const obj = proxies[cur];
    if (obj && obj.now && proxies[obj.now] && cur !== obj.now) {
      cur = obj.now;
    } else {
      break;
    }
  }
  const leafName = chain.length > 0 ? chain[chain.length - 1] : startName;
  const leafObj = proxies[leafName];
  const delay = getLastDelay(leafObj) || getLastDelay(proxies[startName]);
  return { leafName, chain, delay };
}

function delayColorClass(delay) {
  if (delay <= 0) return "muted";
  if (delay < 250) return "text-sage";
  if (delay < 600) return "text-ochre";
  return "text-crimson";
}

function resolveActiveProxyGroup(proxies) {
  if (!proxies || typeof proxies !== "object") return activeProxyGroup;
  const candidates = [defaultProxyGroup, ...PREFERRED_PROXY_GROUPS];
  for (const name of candidates) {
    if (name && proxies[name] && Array.isArray(proxies[name].all) && proxies[name].all.length > 0) {
      return name;
    }
  }
  const ignoreNames = new Set(["GLOBAL", "DIRECT", "REJECT", "PASS", "COMPATIBLE"]);
  for (const [name, obj] of Object.entries(proxies)) {
    if (ignoreNames.has(name) || !obj || obj.type !== "Selector" || !Array.isArray(obj.all)) continue;
    const nonBuiltin = obj.all.filter((n) => n !== "DIRECT" && n !== "REJECT" && n !== "PASS");
    if (nonBuiltin.length > 0) return name;
  }
  if (proxies.GLOBAL) return "GLOBAL";
  return activeProxyGroup;
}

function resolveAiProxyGroup(proxies) {
  if (!proxies || typeof proxies !== "object") return null;
  for (const name of AI_GROUP_CANDIDATES) {
    if (proxies[name] && Array.isArray(proxies[name].all) && proxies[name].all.length > 0) {
      return name;
    }
  }
  return null;
}

function getOrderedProxyGroups(proxies) {
  if (!proxies || typeof proxies !== "object") return [];
  const groupTypes = new Set(["Selector", "URLTest", "Fallback", "LoadBalance"]);
  const ignoreNames = new Set(["GLOBAL", "DIRECT", "REJECT", "PASS", "COMPATIBLE"]);
  const available = [];

  for (const [name, obj] of Object.entries(proxies)) {
    if (ignoreNames.has(name) || !obj || !groupTypes.has(obj.type) || !Array.isArray(obj.all) || obj.all.length === 0) {
      continue;
    }
    available.push(name);
  }

  available.sort((a, b) => {
    const ia = PRIORITY_GROUP_ORDER.indexOf(a);
    const ib = PRIORITY_GROUP_ORDER.indexOf(b);
    if (ia >= 0 && ib >= 0) return ia - ib;
    if (ia >= 0) return -1;
    if (ib >= 0) return 1;
    const ta = proxies[a].type === "Selector" ? 0 : 1;
    const tb = proxies[b].type === "Selector" ? 0 : 1;
    if (ta !== tb) return ta - tb;
    return a.localeCompare(b);
  });

  if (available.length === 0 && proxies.GLOBAL) {
    available.push("GLOBAL");
  }
  return available;
}

function shortGroupType(type) {
  const map = { Selector: "手选", URLTest: "自动", Fallback: "故障转移", LoadBalance: "均衡" };
  return map[type] || type;
}

function renderProxyGroupsBar() {
  const bar = document.getElementById("proxyGroupsBar");
  if (!bar || !latestProxies) return;
  const groups = getOrderedProxyGroups(latestProxies);
  if (groups.length <= 1) {
    bar.classList.add("hidden");
    return;
  }

  if (!selectedNodesGroup || !latestProxies[selectedNodesGroup]) {
    selectedNodesGroup = activeProxyGroup;
  }

  bar.classList.remove("hidden");
  bar.innerHTML = groups.map((name) => {
    const grp = latestProxies[name];
    const resolved = resolveLeafNode(latestProxies, grp.now);
    const isActive = name === selectedNodesGroup;
    return `
      <button class="group-pill ${isActive ? "active" : ""}" type="button" role="tab" aria-selected="${isActive}" data-group-name="${escapeHtml(name)}" title="${escapeHtml(name)} (${escapeHtml(grp.type)}) → ${escapeHtml(resolved.chain.join(" → "))}">
        <span>${escapeHtml(name)}</span>
        <span class="group-pill-type">${escapeHtml(shortGroupType(grp.type))}</span>
        <span class="group-pill-now">${escapeHtml(resolved.leafName)}</span>
      </button>
    `;
  }).join("");
}

async function fetchProxies() {
  try {
    const data = await apiJson("/api/mihomo/proxies");
    latestProxies = data.proxies || {};
    activeProxyGroup = resolveActiveProxyGroup(latestProxies);
    if (!selectedNodesGroup || !latestProxies[selectedNodesGroup]) {
      selectedNodesGroup = activeProxyGroup;
    }

    const groupHintEl = document.getElementById("activeProxyGroupName");
    if (groupHintEl) groupHintEl.textContent = activeProxyGroup;

    const group = latestProxies[activeProxyGroup];
    if (group) {
      const resolved = resolveLeafNode(latestProxies, group.now);
      const currentNodeEl = document.getElementById("currentNode");
      currentNodeEl.textContent = resolved.leafName || group.now || "--";
      currentNodeEl.title = resolved.chain.length > 1 ? resolved.chain.join(" → ") : (group.now || "--");

      const delayEl = document.getElementById("currentNodeDelay");
      delayEl.textContent = resolved.delay > 0 ? resolved.delay + " ms" : "--";
      delayEl.className = delayColorClass(resolved.delay);
    }

    // Show 🤖 AI / Google live resolved node in KPI card when available
    const aiGroupName = resolveAiProxyGroup(latestProxies);
    const aiRow = document.getElementById("aiGroupStatusRow");
    if (aiRow) {
      if (aiGroupName && aiGroupName !== activeProxyGroup) {
        const aiGrp = latestProxies[aiGroupName];
        const aiRes = resolveLeafNode(latestProxies, aiGrp.now);
        document.getElementById("aiCurrentNode").textContent = aiRes.leafName || aiGrp.now || "--";
        const aiDelayEl = document.getElementById("aiCurrentDelay");
        aiDelayEl.textContent = aiRes.delay > 0 ? aiRes.delay + " ms" : "--";
        aiDelayEl.className = "kpi-ai-delay " + delayColorClass(aiRes.delay);
        aiRow.dataset.groupName = aiGroupName;
        aiRow.title = `${aiGroupName} → ${aiRes.chain.join(" → ")}（点击切换到该策略组）`;
        aiRow.classList.remove("hidden");
      } else {
        aiRow.classList.add("hidden");
      }
    }

    const viewGroup = latestProxies[selectedNodesGroup] || group;
    document.getElementById("tabCountNodes").textContent = viewGroup ? (viewGroup.all || []).length : 0;
    renderProxyGroupsBar();
    renderNodesGrid();
  } catch (err) {
    console.error("Proxies fetch error:", err);
  }
}

function renderNodesGrid() {
  const targetGroupName = (selectedNodesGroup && latestProxies && latestProxies[selectedNodesGroup])
    ? selectedNodesGroup
    : activeProxyGroup;
  const group = latestProxies && latestProxies[targetGroupName];
  const grid = document.getElementById("nodesGrid");
  const summaryEl = document.getElementById("nodesSummary");
  if (!group) {
    grid.innerHTML = '<div class="empty-inline muted">正在加载节点列表...</div>';
    return;
  }

  const isSelectable = group.type === "Selector";
  const q = (document.getElementById("nodeSearch").value || "").trim().toLowerCase();
  const allNames = group.all || [];

  let items = allNames.map((name, index) => {
    const node = latestProxies[name] || {};
    const resolved = resolveLeafNode(latestProxies, name);
    const isSubGroup = resolved.chain.length > 1;
    return {
      name,
      index,
      type: node.type || "--",
      delay: resolved.delay,
      resolvedLeaf: isSubGroup ? resolved.leafName : "",
      chainTitle: isSubGroup ? resolved.chain.join(" → ") : name,
      selected: name === group.now
    };
  });

  if (q) {
    items = items.filter((it) =>
      it.name.toLowerCase().includes(q) ||
      it.type.toLowerCase().includes(q) ||
      (it.resolvedLeaf && it.resolvedLeaf.toLowerCase().includes(q))
    );
  }
  if (nodeFilter === "fast") {
    items = items.filter((it) => it.delay > 0 && it.delay < 250);
  } else if (nodeFilter === "tested") {
    items = items.filter((it) => it.delay > 0);
  }

  if (nodeSortByDelay) {
    items.sort((a, b) => {
      const da = a.delay > 0 ? a.delay : 999999;
      const db = b.delay > 0 ? b.delay : 999999;
      if (da !== db) return da - db;
      return a.index - b.index;
    });
  }

  const modeHint = isSelectable
    ? "点击任意卡片即可实时切换出口"
    : `自动策略组 (${shortGroupType(group.type)})，点击卡片可单独测速`;
  summaryEl.textContent = `策略组「${targetGroupName}」共 ${allNames.length} 个候选，当前显示 ${items.length} 个 · ${modeHint}`;

  if (items.length === 0) {
    grid.innerHTML = '<div class="empty-inline muted" style="grid-column: 1 / -1;">没有符合条件的节点</div>';
    return;
  }

  grid.innerHTML = items.map((it) => {
    const delayHtml = it.delay > 0
      ? `<span class="delay-pill ${delayColorClass(it.delay)}">${it.delay} ms</span>`
      : '<span class="muted">未测速</span>';
    const subResolvedHtml = it.resolvedLeaf
      ? `<div class="node-sub-resolved" title="${escapeHtml(it.chainTitle)}">→ ${escapeHtml(it.resolvedLeaf)}</div>`
      : "";
    return `
      <div class="node-card ${it.selected ? "selected" : ""} ${isSelectable ? "" : "readonly"}" data-node-name="${escapeHtml(it.name)}" data-group-selectable="${isSelectable ? "1" : "0"}">
        <div class="node-card-top">
          <span class="node-name" title="${escapeHtml(it.chainTitle)}">${escapeHtml(it.name)}</span>
          ${it.selected ? '<span class="badge badge-proxy">使用中</span>' : ""}
        </div>
        ${subResolvedHtml}
        <div class="node-meta">
          <span class="node-type">${escapeHtml(it.type)}</span>
          ${delayHtml}
        </div>
      </div>
    `;
  }).join("");
}

async function selectNode(nodeName) {
  const targetGroupName = (selectedNodesGroup && latestProxies && latestProxies[selectedNodesGroup])
    ? selectedNodesGroup
    : activeProxyGroup;
  const group = latestProxies && latestProxies[targetGroupName];

  if (group && group.type !== "Selector") {
    showToast(`正在测速: ${nodeName}...`, "ok");
    const delay = await testNodeDelay(nodeName);
    await fetchProxies();
    showToast(delay > 0 ? `${nodeName} 延迟 ${delay} ms` : `${nodeName} 测速超时`, delay > 0 ? "ok" : "err");
    return;
  }

  try {
    await apiJson("/api/mihomo/proxies/" + encodeURIComponent(targetGroupName), {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ name: nodeName })
    });
    showToast(`已切换「${targetGroupName}」→ ${nodeName}`, "ok");
    await fetchProxies();
  } catch (e) {
    showToast("切换节点失败: " + e.message, "err");
  }
}

async function testNodeDelay(nodeName) {
  const url = "/api/mihomo/proxies/" + encodeURIComponent(nodeName) + "/delay?timeout=5000&url=" + encodeURIComponent("https://www.gstatic.com/generate_204");
  try {
    const res = await apiJson(url);
    const delay = res.delay || 0;
    if (latestProxies && latestProxies[nodeName]) {
      if (!Array.isArray(latestProxies[nodeName].history)) {
        latestProxies[nodeName].history = [];
      }
      latestProxies[nodeName].history.push({ time: new Date().toISOString(), delay });
    }
    return delay;
  } catch {
    return 0;
  }
}

async function testCurrentNodeDelay() {
  const group = latestProxies && latestProxies[activeProxyGroup];
  if (!group || !group.now) return;
  const resolved = resolveLeafNode(latestProxies, group.now);
  const target = resolved.leafName || group.now;
  const delayEl = document.getElementById("currentNodeDelay");
  delayEl.textContent = "测速中...";
  delayEl.className = "muted";
  await testNodeDelay(target);
  await fetchProxies();
}

async function testAllNodes() {
  if (isTestingAllNodes) return;
  const targetGroupName = (selectedNodesGroup && latestProxies && latestProxies[selectedNodesGroup])
    ? selectedNodesGroup
    : activeProxyGroup;
  const group = latestProxies && latestProxies[targetGroupName];
  if (!group || !group.all) return;

  const btn = document.getElementById("btnTestAll");
  const skip = new Set(["DIRECT", "REJECT", "PASS"]);
  const targets = group.all.filter((n) => !skip.has(n));
  if (targets.length === 0) return;

  isTestingAllNodes = true;
  btn.disabled = true;
  let completed = 0;
  let cursor = 0;
  btn.textContent = `测速中 0/${targets.length}`;

  async function worker() {
    while (cursor < targets.length) {
      const idx = cursor++;
      const name = targets[idx];
      await testNodeDelay(name);
      completed++;
      btn.textContent = `测速中 ${completed}/${targets.length}`;
      if (completed % 3 === 0 || completed === targets.length) {
        renderNodesGrid();
      }
    }
  }

  try {
    const workerCount = Math.min(DELAY_TEST_CONCURRENCY, targets.length);
    const workers = [];
    for (let i = 0; i < workerCount; i++) workers.push(worker());
    await Promise.all(workers);
    await fetchProxies();
    showToast(`「${targetGroupName}」全部 ${targets.length} 个节点测速完成`, "ok");
  } finally {
    isTestingAllNodes = false;
    btn.disabled = false;
    btn.textContent = "全部节点测速";
  }
}

/* ---------- Whitelist Categorization & Live Rules ---------- */

function parseRuleString(ruleStr) {
  const parts = String(ruleStr || "").split(",");
  if (parts.length >= 2) {
    return {
      type: parts[0].trim(),
      value: parts[1].trim(),
      target: parts.slice(2).join(",").trim(),
      raw: ruleStr
    };
  }
  return { type: "RULE", value: ruleStr, target: "", raw: ruleStr };
}

function categorizeWhitelistRule(parsed) {
  const t = parsed.type.toUpperCase();
  const v = parsed.value.toLowerCase();

  if (t === "PROCESS-NAME" || t === "PROCESS-PATH") return "程序与进程";

  if (/(openai|chatgpt|oaistatic|oaiusercontent|anthropic|claude|gemini|deepseek|perplexity|grok|x\.ai|poe\.com|cursor|copilot|codeium|windsurf|huggingface|replicate|midjourney|stability|mistral|cohere|groq|openrouter|(^|\.)ai$)/.test(v)) {
    return "AI 服务";
  }
  if (/(google|gstatic|googleapis|googleusercontent|googlevideo|ggpht|gvt\d|gmail|youtube|ytimg|youtu\.be|android|firebase|chromium|chrome|recaptcha|appspot|withgoogle|deepmind|colab|kaggle|google-analytics)/.test(v)) {
    return "Google 与 YouTube";
  }
  if (/(github|githubusercontent|githubassets|gitlab|npmjs|yarnpkg|pypi|docker|stackoverflow|stackexchange|vercel|netlify|cloudflare|jetbrains|visualstudio|vscode|microsoft|bing|live\.com|azure|aws|amazonaws|digitalocean|heroku|supabase|deno|rust-lang|golang|mozilla|wikipedia|wikimedia|arxiv|medium|substack|notion|figma|linear|slack|atlassian|bitbucket)/.test(v)) {
    return "GitHub 与开发工具";
  }
  if (/(steam|steampowered|steamcommunity|steamstatic|steamcontent|valve|epicgames|unrealengine|riot|leagueoflegends|valorant|discord|discordapp|twitch|playstation|sony|xbox|nintendo|ubisoft|ea\.com|blizzard|battlenet|roblox|minecraft|nexusmods)/.test(v)) {
    return "Steam 与游戏";
  }
  if (/(netflix|nflx|spotify|disney|hulu|hbo|primevideo|twitter|twimg|x\.com|reddit|redd\.it|telegram|t\.me|instagram|facebook|fbcdn|meta\.com|whatsapp|threads|tiktok|pinterest|vimeo|soundcloud|patreon|pixiv|nico|dmm|bbc|nytimes|economist|reuters|bloomberg|wsj|theguardian)/.test(v)) {
    return "流媒体与国际社交";
  }
  return "其他代理规则";
}

const CATEGORY_ORDER = [
  "AI 服务",
  "Google 与 YouTube",
  "GitHub 与开发工具",
  "Steam 与游戏",
  "流媒体与国际社交",
  "程序与进程",
  "其他代理规则"
];

function shortRuleType(type) {
  const map = {
    "DOMAIN-SUFFIX": "SUFFIX",
    "DOMAIN-KEYWORD": "KEYWORD",
    "DOMAIN": "DOMAIN",
    "GEOSITE": "GEOSITE",
    "PROCESS-NAME": "PROC",
    "PROCESS-PATH": "PATH",
    "IP-CIDR": "CIDR"
  };
  return map[type] || type;
}

function renderWhitelistGroups() {
  const container = document.getElementById("scriptRulesList");
  const countBadge = document.getElementById("whitelistCountBadge");
  const q = (document.getElementById("whitelistSearch").value || "").trim().toLowerCase();

  countBadge.textContent = latestWhitelistRules.length;

  const parsed = latestWhitelistRules.map(parseRuleString).filter((item) => {
    if (!q) return true;
    return item.raw.toLowerCase().includes(q) || item.value.toLowerCase().includes(q) || item.type.toLowerCase().includes(q);
  });

  if (parsed.length === 0) {
    container.innerHTML = `<div class="empty-inline muted">${q ? "未找到匹配的白名单规则" : "扩展脚本中暂无代理白名单规则"}</div>`;
    return;
  }

  const groups = new Map();
  for (const cat of CATEGORY_ORDER) groups.set(cat, []);
  for (const item of parsed) {
    const cat = categorizeWhitelistRule(item);
    if (!groups.has(cat)) groups.set(cat, []);
    groups.get(cat).push(item);
  }

  const nonEmpty = Array.from(groups.entries()).filter(([, list]) => list.length > 0);
  const autoOpenAll = Boolean(q) || allGroupsExpanded;

  container.innerHTML = nonEmpty.map(([cat, list], idx) => {
    const shouldOpen = autoOpenAll || idx < 2;
    const chips = list.map((item) => {
      const targetText = item.target || "";
      const isDirect = targetText === "DIRECT" || targetText.startsWith("DIRECT,");
      const showTarget = targetText && targetText !== defaultProxyGroup && targetText !== activeProxyGroup;
      const targetBadge = showTarget
        ? `<span class="rule-chip-target ${isDirect ? "is-direct" : ""}" title="出口策略: ${escapeHtml(targetText)}">${escapeHtml(targetText)}</span>`
        : "";
      return `
      <span class="rule-chip" title="${escapeHtml(item.raw)}">
        <span class="rule-chip-type">${escapeHtml(shortRuleType(item.type))}</span>
        <span class="rule-chip-val">${escapeHtml(item.value)}</span>
        ${targetBadge}
        <button class="rule-chip-del" type="button" title="从扩展脚本移除此规则" aria-label="删除规则" data-del-type="${escapeHtml(item.type)}" data-del-val="${escapeHtml(item.value)}" data-del-target="${escapeHtml(targetText)}">&times;</button>
      </span>
    `;
    }).join("");

    return `
      <details class="rule-group" ${shouldOpen ? "open" : ""}>
        <summary>
          <span class="rule-group-title">
            <svg class="group-chevron" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">
              <polyline points="9 18 15 12 9 6" />
            </svg>
            <span>${escapeHtml(cat)}</span>
          </span>
          <span class="inline-count">${list.length}</span>
        </summary>
        <div class="rule-chips">${chips}</div>
      </details>
    `;
  }).join("");
}

function toggleAllWhitelistGroups() {
  allGroupsExpanded = !allGroupsExpanded;
  document.getElementById("btnToggleGroups").textContent = allGroupsExpanded ? "收起分组" : "全部展开";
  document.querySelectorAll("#scriptRulesList .rule-group").forEach((el) => {
    el.open = allGroupsExpanded;
  });
}

function renderTargetOptions(targets) {
  const selectEl = document.getElementById("newRuleTarget");
  if (!selectEl || !Array.isArray(targets) || targets.length === 0) return;
  const prev = selectEl.value;
  selectEl.innerHTML = targets.map((t) => {
    return `<option value="${escapeHtml(t.id)}">出口策略: ${escapeHtml(t.label)}</option>`;
  }).join("");
  if (prev && targets.some((t) => t.id === prev)) {
    selectEl.value = prev;
  }
}

async function fetchWhitelist() {
  try {
    const data = await apiJson("/api/whitelist");
    const scriptNameEl = document.getElementById("whitelistScriptName");
    if (scriptNameEl && data.scriptName) {
      scriptNameEl.textContent = data.scriptName;
      scriptNameEl.title = data.scriptPath || data.scriptName;
    }
    if (data.defaultProxyGroup) {
      defaultProxyGroup = data.defaultProxyGroup;
    }
    if (Array.isArray(data.targets)) {
      renderTargetOptions(data.targets);
    }
    latestWhitelistRules = Array.isArray(data.proxyRules) ? data.proxyRules : [];
    renderWhitelistGroups();
  } catch (err) {
    console.error("Whitelist fetch error:", err);
  }
}

async function fetchRules() {
  try {
    const data = await apiJson("/api/mihomo/rules");
    latestRules = Array.isArray(data.rules) ? data.rules : [];
    document.getElementById("activeRuleCount").textContent = latestRules.length;
    document.getElementById("liveRulesCount").textContent = latestRules.length;
    document.getElementById("tabCountRules").textContent = latestRules.length;
    renderLiveRules();
  } catch (err) {
    console.error("Rules fetch error:", err);
  }
}

function renderLiveRules() {
  const q = (document.getElementById("liveRulesSearch").value || "").trim().toLowerCase();
  const tbody = document.getElementById("rulesTableBody");
  const footer = document.getElementById("rulesTableFooter");

  const filtered = latestRules
    .map((r, idx) => ({ ...r, origIdx: idx + 1 }))
    .filter((r) => {
      const isDirect = r.proxy === "DIRECT";
      if (liveRuleFilter === "direct" && !isDirect) return false;
      if (liveRuleFilter === "proxy" && isDirect) return false;
      if (!q) return true;
      const hay = `${r.type || ""} ${r.payload || ""} ${r.proxy || ""}`.toLowerCase();
      return hay.includes(q);
    });

  lastRulesFilteredCount = filtered.length;

  if (filtered.length === 0) {
    tbody.innerHTML = '<tr><td colspan="4" class="empty-cell">没有匹配的生效规则</td></tr>';
    footer.classList.add("hidden");
    return;
  }

  const visible = filtered.slice(0, liveRuleDisplayLimit);
  tbody.innerHTML = visible.map((r) => {
    const isDirect = r.proxy === "DIRECT";
    const badge = isDirect
      ? '<span class="badge badge-direct">DIRECT (原生)</span>'
      : `<span class="badge badge-proxy">${escapeHtml(r.proxy)}</span>`;
    return `
      <tr>
        <td class="muted num-cell">${r.origIdx}</td>
        <td class="rule-cell">${escapeHtml(r.type)}</td>
        <td class="rule-cell" title="${escapeHtml(r.payload || "*")}">${escapeHtml(r.payload || "*")}</td>
        <td>${badge}</td>
      </tr>
    `;
  }).join("");

  if (filtered.length > RULES_PAGE_STEP) {
    footer.classList.remove("hidden");
    document.getElementById("rulesFooterInfo").textContent =
      `当前显示 ${visible.length} / 共 ${filtered.length} 条规则`;
    const hasMore = visible.length < filtered.length;
    document.getElementById("btnRulesMore").classList.toggle("hidden", !hasMore);
    document.getElementById("btnRulesAll").textContent = hasMore ? "展开全部" : "收起至前 " + RULES_PAGE_STEP + " 条";
  } else {
    footer.classList.add("hidden");
  }
}

async function addWhitelistRule() {
  const type = document.getElementById("newRuleType").value;
  const valueInput = document.getElementById("newRuleValue");
  const targetEl = document.getElementById("newRuleTarget");
  const value = valueInput.value.trim();
  const target = targetEl ? targetEl.value : "PROXY";
  const msgEl = document.getElementById("addRuleMsg");

  if (!value) {
    msgEl.className = "form-msg text-crimson";
    msgEl.textContent = "请输入域名、关键词、IP 或进程名。";
    valueInput.focus();
    return;
  }
  try {
    const res = await apiJson("/api/whitelist", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ type, value, target })
    });
    msgEl.className = "form-msg text-sage";
    msgEl.textContent = res.message || "已添加到扩展脚本";
    valueInput.value = "";
    const toastMsg = (res.duplicate || res.alreadyExists)
      ? (res.reloaded ? "该规则已存在，已同步并热重载生效" : "该规则已存在")
      : (res.reloaded ? "已加入白名单并热重载生效" : "白名单规则已写入扩展脚本");
    showToast(toastMsg, "ok");
    fetchWhitelist();
    fetchRules();
    pollSystemAndMeta();
  } catch (e) {
    msgEl.className = "form-msg text-crimson";
    msgEl.textContent = "添加失败: " + e.message;
  }
}

async function removeWhitelistRule(type, value, target) {
  if (!confirm(`确定要从扩展脚本移除规则「${type},${value}」吗？`)) return;
  try {
    const res = await apiJson("/api/whitelist", {
      method: "DELETE",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ type, value, target })
    });
    showToast(res.message || "已移除白名单规则", "ok");
    fetchWhitelist();
    fetchRules();
    pollSystemAndMeta();
  } catch (e) {
    showToast("移除失败: " + e.message, "err");
  }
}

/* ---------- Split Tunnel Probe ---------- */

async function runSplitProbe() {
  const btn = document.getElementById("btnProbe");
  const label = document.getElementById("btnProbeLabel");
  btn.disabled = true;
  label.textContent = "分流体检中...";
  document.getElementById("probeNative").innerHTML = '<span class="muted">检测中...</span>';
  document.getElementById("probeGoogle").innerHTML = '<span class="muted">检测中...</span>';
  document.getElementById("probeGithub").innerHTML = '<span class="muted">检测中...</span>';

  try {
    const res = await apiJson("/api/probe");
    document.getElementById("probeTime").textContent = "更新于 " + (res.checkedAt || "");

    const n = res.nativeIp || {};
    document.getElementById("probeNative").innerHTML = n.ok
      ? `<span class="text-slate">${escapeHtml((n.body || "").replace("当前 IP：", ""))}</span> <span class="muted">(${n.latencyMs}ms)</span>`
      : `<span class="text-crimson">失败: ${escapeHtml(n.error || n.status)}</span>`;

    const g = res.google || {};
    document.getElementById("probeGoogle").innerHTML = g.ok
      ? `<span class="badge badge-proxy">连通 HTTP ${g.status} · ${g.latencyMs}ms</span>`
      : `<span class="badge badge-err">不通 (${escapeHtml(g.error || g.status)})</span>`;

    const gh = res.github || {};
    document.getElementById("probeGithub").innerHTML = gh.ok
      ? `<span class="badge badge-proxy">连通 HTTP ${gh.status} · ${gh.latencyMs}ms</span>`
      : `<span class="badge badge-err">不通 (${escapeHtml(gh.error || gh.status)})</span>`;
  } catch (e) {
    document.getElementById("probeNative").innerHTML = `<span class="text-crimson">体检异常: ${escapeHtml(e.message)}</span>`;
  } finally {
    btn.disabled = false;
    label.textContent = "一键分流体检";
  }
}

/* ---------- Event Binding ---------- */

function bindEvents() {
  document.getElementById("btnTheme").addEventListener("click", toggleTheme);
  document.getElementById("btnPause").addEventListener("click", togglePause);
  document.getElementById("btnProbe").addEventListener("click", runSplitProbe);
  document.getElementById("btnTestCurrent").addEventListener("click", testCurrentNodeDelay);
  document.getElementById("btnCloseAll").addEventListener("click", closeAllConnections);
  document.getElementById("btnTestAll").addEventListener("click", testAllNodes);
  document.getElementById("btnAddRule").addEventListener("click", addWhitelistRule);
  document.getElementById("btnToggleGroups").addEventListener("click", toggleAllWhitelistGroups);

  document.getElementById("newRuleValue").addEventListener("keydown", (e) => {
    if (e.key === "Enter") addWhitelistRule();
  });

  // Mode switcher
  document.querySelectorAll("#modeSwitcher .mode-btn").forEach((btn) => {
    btn.addEventListener("click", () => switchClashMode(btn.dataset.mode));
  });

  // KPI shortcuts to Nodes tab
  document.getElementById("activeProxyGroupName").addEventListener("click", () => {
    selectedNodesGroup = activeProxyGroup;
    switchTab("nodes");
  });
  const aiRow = document.getElementById("aiGroupStatusRow");
  if (aiRow) {
    aiRow.addEventListener("click", () => {
      if (aiRow.dataset.groupName) {
        selectedNodesGroup = aiRow.dataset.groupName;
      }
      switchTab("nodes");
    });
  }

  // Main tabs
  document.querySelectorAll(".tab").forEach((el) => {
    el.addEventListener("click", () => switchTab(el.dataset.tab));
  });

  // Connections filter & search & pagination
  document.querySelectorAll("#connControls .pill").forEach((el) => {
    el.addEventListener("click", () => setConnFilter(el.dataset.filter));
  });
  document.getElementById("connSearch").addEventListener("input", () => {
    connDisplayLimit = CONN_PAGE_STEP;
    renderConnections();
  });
  document.getElementById("btnConnMore").addEventListener("click", () => {
    connDisplayLimit += CONN_PAGE_STEP;
    renderConnections();
  });
  document.getElementById("btnConnAll").addEventListener("click", () => {
    if (connDisplayLimit < lastConnFilteredCount) {
      connDisplayLimit = Math.max(lastConnFilteredCount, 500);
    } else {
      connDisplayLimit = CONN_PAGE_STEP;
    }
    renderConnections();
  });
  document.getElementById("connTableBody").addEventListener("click", (e) => {
    const routeBtn = e.target.closest("[data-route-host]");
    if (routeBtn) {
      quickRouteHost(routeBtn.getAttribute("data-route-host"), routeBtn.getAttribute("data-route-target"));
      return;
    }
    const btn = e.target.closest("[data-close-id]");
    if (btn) closeConnection(btn.getAttribute("data-close-id"));
  });

  // Processes search & click-to-filter jump
  document.getElementById("procSearch").addEventListener("input", renderProcessSummary);
  document.getElementById("procTableBody").addEventListener("click", (e) => {
    const row = e.target.closest("[data-filter-proc]");
    if (!row) return;
    const procName = row.getAttribute("data-filter-proc");
    if (!procName) return;
    document.getElementById("connSearch").value = procName;
    connFilter = "all";
    connDisplayLimit = CONN_PAGE_STEP;
    document.querySelectorAll("#connControls .pill").forEach((el) => {
      el.classList.toggle("active", el.dataset.filter === "all");
    });
    switchTab("connections");
  });

  // Proxy group switcher in Nodes tab
  document.getElementById("proxyGroupsBar").addEventListener("click", (e) => {
    const pill = e.target.closest("[data-group-name]");
    if (!pill) return;
    selectedNodesGroup = pill.getAttribute("data-group-name");
    const grp = latestProxies && latestProxies[selectedNodesGroup];
    if (grp) {
      document.getElementById("tabCountNodes").textContent = (grp.all || []).length;
    }
    renderProxyGroupsBar();
    renderNodesGrid();
  });

  // Nodes search, filters, sort & click delegation
  document.getElementById("nodeSearch").addEventListener("input", renderNodesGrid);
  document.querySelectorAll("#nodeFilterPills .pill").forEach((el) => {
    el.addEventListener("click", () => {
      nodeFilter = el.dataset.nodeFilter;
      document.querySelectorAll("#nodeFilterPills .pill").forEach((p) => {
        p.classList.toggle("active", p.dataset.nodeFilter === nodeFilter);
      });
      renderNodesGrid();
    });
  });
  document.getElementById("btnSortDelay").addEventListener("click", () => {
    nodeSortByDelay = !nodeSortByDelay;
    const btn = document.getElementById("btnSortDelay");
    btn.classList.toggle("is-active", nodeSortByDelay);
    btn.textContent = nodeSortByDelay ? "已按延迟排序" : "按延迟排序";
    renderNodesGrid();
  });
  document.getElementById("nodesGrid").addEventListener("click", (e) => {
    const card = e.target.closest("[data-node-name]");
    if (card) selectNode(card.getAttribute("data-node-name"));
  });

  // Whitelist & Live rules search / filter / pagination
  document.getElementById("whitelistSearch").addEventListener("input", renderWhitelistGroups);
  document.getElementById("scriptRulesList").addEventListener("click", (e) => {
    const delBtn = e.target.closest(".rule-chip-del");
    if (!delBtn) return;
    e.preventDefault();
    e.stopPropagation();
    removeWhitelistRule(
      delBtn.getAttribute("data-del-type"),
      delBtn.getAttribute("data-del-val"),
      delBtn.getAttribute("data-del-target")
    );
  });
  document.getElementById("liveRulesSearch").addEventListener("input", () => {
    liveRuleDisplayLimit = RULES_PAGE_STEP;
    renderLiveRules();
  });
  document.querySelectorAll("#liveRulePills .pill").forEach((el) => {
    el.addEventListener("click", () => {
      liveRuleFilter = el.dataset.ruleFilter;
      liveRuleDisplayLimit = RULES_PAGE_STEP;
      document.querySelectorAll("#liveRulePills .pill").forEach((p) => {
        p.classList.toggle("active", p.dataset.ruleFilter === liveRuleFilter);
      });
      renderLiveRules();
    });
  });
  document.getElementById("btnRulesMore").addEventListener("click", () => {
    liveRuleDisplayLimit += RULES_PAGE_STEP;
    renderLiveRules();
  });
  document.getElementById("btnRulesAll").addEventListener("click", () => {
    if (liveRuleDisplayLimit < lastRulesFilteredCount) {
      liveRuleDisplayLimit = Math.max(lastRulesFilteredCount, 2000);
    } else {
      liveRuleDisplayLimit = RULES_PAGE_STEP;
    }
    renderLiveRules();
  });

  // Speed chart interactive hover
  const svg = document.getElementById("speedChart");
  svg.addEventListener("mousemove", (e) => {
    const rect = svg.getBoundingClientRect();
    if (!rect.width) return;
    const ratio = Math.max(0, Math.min(1, (e.clientX - rect.left) / rect.width));
    chartHoverIdx = Math.round(ratio * (MAX_POINTS - 1));
    updateChartHover(chartHoverIdx);
  });
  svg.addEventListener("mouseleave", () => {
    chartHoverIdx = null;
    updateChartHover(null);
  });
}

/* ---------- Boot ---------- */

async function init() {
  bindEvents();
  document.addEventListener("visibilitychange", () => {
    if (!document.hidden && !isPaused) {
      lastSampleTime = null;
      pollLive();
      pollSystemAndMeta();
    }
  });

  await Promise.all([pollSystemAndMeta(), fetchProxies(), fetchRules(), fetchWhitelist()]);
  await pollLive();
  runSplitProbe();

  setInterval(pollLive, 1000);
  setInterval(pollSystemAndMeta, 5000);
  setInterval(() => {
    if (document.hidden) return;
    fetchProxies();
    fetchRules();
  }, 15000);
}

init();
