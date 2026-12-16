let currentTab = null;
let currentHost = "";
let currentRoot = "";
let latestCheck = null;

const elNodeInfo = document.getElementById("nodeInfo");
const elOfflineBanner = document.getElementById("offlineBanner");
const elCurrentHost = document.getElementById("currentHost");
const elStatusBadge = document.getElementById("statusBadge");
const elMatchedInfo = document.getElementById("matchedInfo");
const elScopeRow = document.getElementById("scopeRow");
const elPillRoot = document.getElementById("pillRoot");
const elPillExact = document.getElementById("pillExact");
const elPillRootVal = document.getElementById("pillRootVal");
const elPillExactVal = document.getElementById("pillExactVal");
const elRuleType = document.getElementById("ruleType");
const elRuleTarget = document.getElementById("ruleTarget");
const elDomainInput = document.getElementById("domainInput");
const elBtnAdd = document.getElementById("btnAddProxy");
const elSecondaryActions = document.getElementById("secondaryActions");
const elBtnReloadTab = document.getElementById("btnReloadTab");
const elBtnRemoveRule = document.getElementById("btnRemoveRule");
const elFeedback = document.getElementById("feedback");
const elRecentList = document.getElementById("recentList");

function showFeedback(text, isError) {
  elFeedback.textContent = text;
  elFeedback.className = "feedback " + (isError ? "err" : "ok");
}

function clearFeedback() {
  elFeedback.className = "feedback hidden";
  elFeedback.textContent = "";
}

async function fetchWithTimeout(url, options, timeoutMs) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs || 8000);
  try {
    return await fetch(url, { ...(options || {}), signal: controller.signal });
  } finally {
    clearTimeout(timer);
  }
}

function renderTargetOptions(targets) {
  if (!elRuleTarget || !Array.isArray(targets) || targets.length === 0) return;
  const prev = elRuleTarget.value;
  elRuleTarget.innerHTML = "";
  for (const t of targets) {
    const opt = document.createElement("option");
    opt.value = t.id;
    opt.textContent = t.label || t.value || t.id;
    elRuleTarget.appendChild(opt);
  }
  if (prev && targets.some((t) => t.id === prev)) {
    elRuleTarget.value = prev;
  }
}

function selectScope(mode) {
  if (mode === "exact") {
    elPillExact.classList.add("active");
    elPillRoot.classList.remove("active");
    elRuleType.value = "DOMAIN";
    elDomainInput.value = currentHost;
  } else {
    elPillRoot.classList.add("active");
    elPillExact.classList.remove("active");
    elRuleType.value = "DOMAIN-SUFFIX";
    elDomainInput.value = currentRoot || currentHost;
  }
}

function renderRecentRules(recentRules) {
  elRecentList.innerHTML = "";
  if (!Array.isArray(recentRules) || recentRules.length === 0) {
    elRecentList.innerHTML = '<div class="empty-tip">暂无自定义域名规则</div>';
    return;
  }

  for (const item of recentRules) {
    const row = document.createElement("div");
    row.className = "recent-item";

    const left = document.createElement("div");
    left.className = "recent-left";

    const tag = document.createElement("span");
    tag.className = "recent-type";
    tag.textContent = item.type === "DOMAIN-SUFFIX" ? "后缀" : item.type === "DOMAIN" ? "精确" : "关键词";

    const val = document.createElement("span");
    val.className = "recent-val";
    val.textContent = item.value;
    val.title = `${item.type},${item.value}`;

    left.appendChild(tag);
    left.appendChild(val);

    if (item.target) {
      const tBadge = document.createElement("span");
      tBadge.className = "recent-target" + (item.target === "DIRECT" ? " is-direct" : "");
      tBadge.textContent = item.target;
      tBadge.title = `出口: ${item.target}`;
      left.appendChild(tBadge);
    }

    const delBtn = document.createElement("button");
    delBtn.className = "recent-del";
    delBtn.type = "button";
    delBtn.textContent = "×";
    delBtn.title = `从白名单移除 ${item.value}`;
    delBtn.addEventListener("click", () => handleRemoveRule(item.type, item.value, item.target || "", false));

    row.appendChild(left);
    row.appendChild(delBtn);
    elRecentList.appendChild(row);
  }
}

async function fetchStatus(preserveFeedback) {
  if (!preserveFeedback) clearFeedback();
  try {
    const q = currentHost ? `?host=${encodeURIComponent(currentHost)}` : "";
    const resp = await fetchWithTimeout(`${CLASH_MONITOR_API}/api/whitelist/check${q}`, { cache: "no-store" }, 6000);
    if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
    const data = await resp.json();
    latestCheck = data;

    elOfflineBanner.classList.add("hidden");
    elBtnAdd.disabled = false;

    if (Array.isArray(data.targets)) {
      renderTargetOptions(data.targets);
    }

    const nodeText = data.selectedNode ? `当前节点: ${data.selectedNode}` : "已连接 Clash 监控服务";
    elNodeInfo.textContent = nodeText;

    if (!currentHost || isLocalOrPrivateHost(currentHost) || isIpHost(currentHost)) {
      elStatusBadge.textContent = "可手动输入";
      elStatusBadge.className = "status-badge badge-neutral";
      elMatchedInfo.classList.add("hidden");
      elSecondaryActions.classList.add("hidden");
      elBtnAdd.textContent = "⚡ 加入代理白名单并生效";
    } else if (data.inProxy) {
      elStatusBadge.textContent = "已走代理";
      elStatusBadge.className = "status-badge badge-proxy";
      const targetSuffix = data.matchedTarget ? ` → ${data.matchedTarget}` : "";
      elMatchedInfo.textContent = `已命中代理规则：${data.matchedRule || "白名单"}${targetSuffix}`;
      elMatchedInfo.classList.remove("hidden");
      elSecondaryActions.classList.remove("hidden");

      if (data.matchedInScript && Array.isArray(data.removableRules) && data.removableRules.length > 0) {
        elBtnRemoveRule.classList.remove("hidden");
        elBtnAdd.textContent = "⚡ 添加上方输入规则并刷新";
      } else {
        elBtnRemoveRule.classList.add("hidden");
        elBtnAdd.textContent = "⚡ 仍单独加入并强刷页面";
      }
    } else if (data.matchedExplicitDirect) {
      elStatusBadge.textContent = "显式直连";
      elStatusBadge.className = "status-badge badge-direct";
      elMatchedInfo.textContent = `已命中直连规则：${data.matchedRule || "DIRECT"}`;
      elMatchedInfo.classList.remove("hidden");
      elSecondaryActions.classList.remove("hidden");
      if (data.matchedInScript && Array.isArray(data.removableRules) && data.removableRules.length > 0) {
        elBtnRemoveRule.classList.remove("hidden");
      } else {
        elBtnRemoveRule.classList.add("hidden");
      }
      elBtnAdd.textContent = "⚡ 一键加入代理并刷新";
    } else {
      elStatusBadge.textContent = "当前直连";
      elStatusBadge.className = "status-badge badge-direct";
      elMatchedInfo.classList.add("hidden");
      elSecondaryActions.classList.add("hidden");
      elBtnAdd.textContent = "⚡ 一键加入代理并刷新";
    }

    renderRecentRules(data.recentRules || []);
  } catch (err) {
    elOfflineBanner.classList.remove("hidden");
    elNodeInfo.textContent = "本地服务离线 (127.0.0.1:17890)";
    elStatusBadge.textContent = "服务离线";
    elStatusBadge.className = "status-badge badge-neutral";
    elBtnAdd.disabled = true;
  }
}

async function handleAddRule() {
  const type = elRuleType.value;
  const value = elDomainInput.value.trim();
  const target = elRuleTarget ? elRuleTarget.value : "PROXY";
  if (!value) {
    showFeedback("请输入要加入代理的域名。", true);
    elDomainInput.focus();
    return;
  }

  elBtnAdd.disabled = true;
  const oldLabel = elBtnAdd.textContent;
  elBtnAdd.textContent = "正在写入并热重载...";
  clearFeedback();

  try {
    const resp = await fetchWithTimeout(`${CLASH_MONITOR_API}/api/whitelist`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        type,
        value,
        target,
        autoReload: true,
        closeHost: currentHost || value
      })
    }, 10000);
    const data = await resp.json();
    if (!resp.ok || !data.ok) {
      throw new Error(data.error || `HTTP ${resp.status}`);
    }

    showFeedback(data.message || "已加入代理并生效。", false);
    await fetchStatus(true);

    const shouldReload = currentTab && currentTab.id && currentHost && !isLocalOrPrivateHost(currentHost);
    if (shouldReload) {
      setTimeout(() => {
        chrome.tabs.reload(currentTab.id, { bypassCache: true });
      }, 220);
    }
  } catch (err) {
    showFeedback("添加失败：" + err.message, true);
  } finally {
    elBtnAdd.disabled = false;
    if (elBtnAdd.textContent === "正在写入并热重载...") {
      elBtnAdd.textContent = oldLabel;
    }
  }
}

async function handleRemoveRule(type, value, target, reloadCurrentTab) {
  clearFeedback();
  try {
    const resp = await fetchWithTimeout(`${CLASH_MONITOR_API}/api/whitelist/remove`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        type,
        value,
        target: target || "",
        autoReload: true,
        closeHost: currentHost || value
      })
    }, 10000);
    const data = await resp.json();
    if (!resp.ok || !data.ok) {
      throw new Error(data.error || `HTTP ${resp.status}`);
    }
    showFeedback(data.message || "已移出代理白名单。", false);
    await fetchStatus(true);
    if (reloadCurrentTab && currentTab && currentTab.id) {
      setTimeout(() => {
        chrome.tabs.reload(currentTab.id, { bypassCache: true });
      }, 220);
    }
  } catch (err) {
    showFeedback("移除失败：" + err.message, true);
  }
}

async function init() {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  currentTab = tab || null;

  const rawUrl = (tab && tab.url) || "";
  currentHost = parseUrlHost(rawUrl);

  if (currentHost && !isLocalOrPrivateHost(currentHost) && !isIpHost(currentHost)) {
    currentRoot = extractRootDomain(currentHost);
    elCurrentHost.textContent = currentHost;
    elDomainInput.value = currentRoot;
    elRuleType.value = "DOMAIN-SUFFIX";

    if (currentRoot !== currentHost) {
      elScopeRow.classList.remove("hidden");
      elPillRootVal.textContent = currentRoot;
      elPillExactVal.textContent = currentHost;
    } else {
      elScopeRow.classList.add("hidden");
    }
  } else {
    currentRoot = "";
    elCurrentHost.textContent = currentHost || "浏览器内置页 / 非网站页面";
    elScopeRow.classList.add("hidden");
    elDomainInput.value = "";
  }

  await fetchStatus();
}

elPillRoot.addEventListener("click", () => selectScope("root"));
elPillExact.addEventListener("click", () => selectScope("exact"));
elBtnAdd.addEventListener("click", handleAddRule);
elDomainInput.addEventListener("keydown", (e) => {
  if (e.key === "Enter") handleAddRule();
});
elBtnReloadTab.addEventListener("click", () => {
  if (currentTab && currentTab.id) {
    chrome.tabs.reload(currentTab.id, { bypassCache: true });
    window.close();
  }
});
elBtnRemoveRule.addEventListener("click", () => {
  if (latestCheck && Array.isArray(latestCheck.removableRules) && latestCheck.removableRules.length > 0) {
    const target = latestCheck.removableRules[0];
    handleRemoveRule(target.type, target.value, target.target || "", true);
  }
});
document.getElementById("btnDashboard").addEventListener("click", () => {
  chrome.tabs.create({ url: `${CLASH_MONITOR_API}/` });
});
document.getElementById("btnRetry").addEventListener("click", fetchStatus);

init();
