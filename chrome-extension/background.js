importScripts("domain-utils.js");

const MENU_ADD_CURRENT = "clash-add-current-site";
const MENU_ADD_LINK = "clash-add-link-site";

function setupContextMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: MENU_ADD_CURRENT,
      title: "⚡ 将当前网站加入 Clash 代理并刷新",
      contexts: ["page", "frame"]
    });
    chrome.contextMenus.create({
      id: MENU_ADD_LINK,
      title: "⚡ 将此链接域名加入 Clash 代理",
      contexts: ["link"]
    });
  });
}

chrome.runtime.onInstalled.addListener(setupContextMenus);
chrome.runtime.onStartup.addListener(setupContextMenus);

function flashBadge(tabId, text, color) {
  const opts = tabId ? { tabId, text } : { text };
  chrome.action.setBadgeText(opts);
  chrome.action.setBadgeBackgroundColor(tabId ? { tabId, color } : { color });
  setTimeout(() => {
    chrome.action.setBadgeText(tabId ? { tabId, text: "" } : { text: "" });
  }, 3200);
}

function notify(title, message) {
  chrome.notifications.create({
    type: "basic",
    iconUrl: "icons/icon128.png",
    title,
    message
  });
}

async function quickAddUrlToProxy(rawUrl, tabId, shouldReloadTab) {
  const host = parseUrlHost(rawUrl);
  if (!host || isLocalOrPrivateHost(host) || isIpHost(host)) {
    notify("无法添加该地址", "当前页面不是普通外部网站域名（例如内置页、本地地址或纯 IP）。");
    flashBadge(tabId, "!", "#C94A38");
    return;
  }

  const rootDomain = extractRootDomain(host);
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 10000);
  try {
    const resp = await fetch(`${CLASH_MONITOR_API}/api/whitelist`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      signal: controller.signal,
      body: JSON.stringify({
        type: "DOMAIN-SUFFIX",
        value: rootDomain,
        autoReload: true,
        closeHost: host
      })
    });
    const data = await resp.json();
    if (!resp.ok || !data.ok) {
      throw new Error(data.error || `HTTP ${resp.status}`);
    }

    flashBadge(tabId, "✓", "#2B7A5B");
    if (shouldReloadTab && tabId) {
      setTimeout(() => {
        chrome.tabs.reload(tabId, { bypassCache: true });
      }, 250);
    } else {
      notify("已加入 Clash 代理", `已添加 ${rootDomain} 并热重载生效。`);
    }
  } catch (err) {
    flashBadge(tabId, "!", "#C94A38");
    const detail = err && err.name === "AbortError" ? "请求超时 (10s)" : err.message;
    notify(
      "连接 Clash 监控服务失败",
      `请确认 ClashMonitor.exe 正在运行 (127.0.0.1:17890)。\n详情: ${detail}`
    );
  } finally {
    clearTimeout(timer);
  }
}

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId === MENU_ADD_CURRENT) {
    const url = (tab && tab.url) || info.pageUrl || "";
    quickAddUrlToProxy(url, tab && tab.id, true);
  } else if (info.menuItemId === MENU_ADD_LINK && info.linkUrl) {
    quickAddUrlToProxy(info.linkUrl, tab && tab.id, false);
  }
});

chrome.commands.onCommand.addListener(async (command) => {
  if (command !== "quick-add-proxy") return;
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (!tab) return;
  quickAddUrlToProxy(tab.url || "", tab.id, true);
});
