// Define main function (script entry)
// 全局扩展脚本（零硬编码版，适用于任意 Clash/Mihomo 订阅）
//
// 设计原则：
// 1. 规则只指向本脚本动态创建的虚拟策略组（🚀 主代理 / 🤖 AI / Google），
//    绝不写死任何机场的节点名或策略组名。
// 2. 🤖 AI / Google 默认走「⚡ AI 故障转移」：美国节点自动测速优先，
//    美国全部不可用时自动切新加坡，再不可用切其他解锁地区（自动排除港/中/俄），
//    最终兜底回退到 🚀 主代理；也可随时在 Clash 界面手动点选具体节点。
// 3. 输出规则前逐条校验目标是否存在，异常目标自动降级到 🚀 主代理，
//    外层 try/catch 兜底，确保切换任何订阅都不会触发内核校验死锁。

const PROXY = "🚀 主代理";
const AI_PROXY = "🤖 AI / Google";

const myRules = [
  // === 0. 局域网与私有地址最高优先级直连（防止进程规则误代理内网）===
  `GEOSITE,private,DIRECT`,
  `GEOIP,PRIVATE,DIRECT,no-resolve`,

  // === 1. 高优先级：Antigravity 与 Google AI / Google 核心（美国优先）===
  `PROCESS-NAME,Antigravity.exe,${AI_PROXY}`,
  `PROCESS-NAME,language_server.exe,${AI_PROXY}`,
  `DOMAIN-SUFFIX,antigravity.google,${AI_PROXY}`,
  `DOMAIN-SUFFIX,googleapis.com,${AI_PROXY}`,
  `DOMAIN-SUFFIX,google.com,${AI_PROXY}`,
  `DOMAIN-SUFFIX,googleusercontent.com,${AI_PROXY}`,
  `DOMAIN-SUFFIX,googlevideo.com,${AI_PROXY}`,
  `DOMAIN-SUFFIX,gstatic.com,${AI_PROXY}`,
  `DOMAIN-SUFFIX,ai.google.dev,${AI_PROXY}`,
  `DOMAIN-SUFFIX,deepmind.com,${AI_PROXY}`,
  `DOMAIN-SUFFIX,deepmind.google,${AI_PROXY}`,
  `DOMAIN-SUFFIX,labs.google,${AI_PROXY}`,
  `DOMAIN-SUFFIX,gemini.google,${AI_PROXY}`,
  `DOMAIN-SUFFIX,withgoogle.com,${AI_PROXY}`,

  // === 2. 监控台自定义规则区（优先级高于默认国内外规则）===
  // === Clash Monitor Rules End ===

  // === 3. 国内可访问网站强制直连 (DIRECT) ===
  `GEOSITE,cn,DIRECT`,
  `GEOSITE,apple-cn,DIRECT`,
  `DOMAIN-SUFFIX,deepseek.com,DIRECT`,
  `DOMAIN-SUFFIX,doubao.com,DIRECT`,
  `DOMAIN-SUFFIX,moonshot.cn,DIRECT`,
  `DOMAIN-SUFFIX,gitee.com,DIRECT`,
  `DOMAIN-SUFFIX,bing.com,DIRECT`,
  `DOMAIN-SUFFIX,microsoft.com,DIRECT`,
  `DOMAIN-SUFFIX,live.com,DIRECT`,

  // === 4. 国际 AI 服务与 Google 全家桶（美国优先）===
  `GEOSITE,openai,${AI_PROXY}`,
  `GEOSITE,anthropic,${AI_PROXY}`,
  `GEOSITE,category-ai-!cn,${AI_PROXY}`,
  `GEOSITE,google,${AI_PROXY}`,
  `DOMAIN-SUFFIX,cursor.sh,${AI_PROXY}`,
  `DOMAIN-SUFFIX,cursor.com,${AI_PROXY}`,
  `DOMAIN-SUFFIX,huggingface.co,${AI_PROXY}`,
  `DOMAIN-SUFFIX,hf.co,${AI_PROXY}`,
  `DOMAIN-SUFFIX,perplexity.ai,${AI_PROXY}`,

  // === 5. 常规海外网站与开发工具（走 🚀 主代理）===
  // 5.1 YouTube / GitHub / 开发工具
  `GEOSITE,youtube,${PROXY}`,
  `GEOSITE,github,${PROXY}`,
  `GEOSITE,docker,${PROXY}`,
  `DOMAIN-SUFFIX,stackoverflow.com,${PROXY}`,
  `DOMAIN-SUFFIX,npmjs.org,${PROXY}`,
  `DOMAIN-SUFFIX,pypi.org,${PROXY}`,
  `DOMAIN-SUFFIX,pythonhosted.org,${PROXY}`,
  `DOMAIN-SUFFIX,vercel.com,${PROXY}`,
  `DOMAIN-SUFFIX,medium.com,${PROXY}`,
  `DOMAIN-SUFFIX,wikipedia.org,${PROXY}`,

  // 5.2 国际社交与流媒体
  `GEOSITE,telegram,${PROXY}`,
  `GEOSITE,twitter,${PROXY}`,
  `GEOSITE,discord,${PROXY}`,
  `GEOSITE,reddit,${PROXY}`,
  `GEOSITE,netflix,${PROXY}`,
  `GEOSITE,spotify,${PROXY}`,
  `GEOSITE,disney,${PROXY}`,

  // 5.3 通用被墙海外站点全集 (GFW List)
  `GEOSITE,gfw,${PROXY}`,

  // === 6. 其余未命中流量默认走原生直连 (DIRECT) ===
  `GEOIP,CN,DIRECT`,
  "MATCH,DIRECT",
];

function uniqueList(arr) {
  const seen = new Set();
  const out = [];
  for (let i = 0; i < arr.length; i++) {
    const item = arr[i];
    if (item && !seen.has(item)) {
      seen.add(item);
      out.push(item);
    }
  }
  return out;
}

function sanitizeRules(rules, validTargets, fallbackTarget) {
  const trailingFlags = new Set(["no-resolve", "src"]);
  const out = [];
  for (let i = 0; i < rules.length; i++) {
    const raw = rules[i];
    if (typeof raw !== "string") continue;
    const parts = raw.split(",").map((s) => s.trim());
    if (parts.length < 2) continue;

    let targetIdx = parts.length - 1;
    while (targetIdx > 1 && trailingFlags.has(parts[targetIdx].toLowerCase())) {
      targetIdx--;
    }

    const ruleType = parts[0].toUpperCase();
    if (ruleType === "MATCH") {
      targetIdx = 1;
    }

    if (!validTargets.has(parts[targetIdx])) {
      parts[targetIdx] = fallbackTarget;
    }
    out.push(parts.join(","));
  }
  return out;
}

function buildFakeIpWhitelist(rules) {
  const directTargets = new Set(["DIRECT", "REJECT", "REJECT-DROP", "PASS"]);
  const trailingFlags = new Set(["no-resolve", "src"]);
  const entries = [];

  for (let i = 0; i < rules.length; i++) {
    const raw = rules[i];
    if (typeof raw !== "string") continue;
    const parts = raw.split(",").map((s) => s.trim());
    if (parts.length < 3) continue;

    let targetIdx = parts.length - 1;
    while (targetIdx > 1 && trailingFlags.has(parts[targetIdx].toLowerCase())) {
      targetIdx--;
    }
    const target = parts[targetIdx];
    if (!target || directTargets.has(target.toUpperCase())) continue;

    const rType = parts[0].toUpperCase();
    const rVal = parts[1];
    if (!rVal) continue;

    if (rType === "DOMAIN-SUFFIX") {
      entries.push("+." + rVal.replace(/^\.+/, ""));
    } else if (rType === "DOMAIN") {
      entries.push(rVal);
    } else if (rType === "GEOSITE") {
      entries.push("geosite:" + rVal);
    } else if (rType === "DOMAIN-KEYWORD") {
      entries.push("*" + rVal + "*");
    }
  }
  return uniqueList(entries);
}

function main(config, profileName) {
  try {
    if (!config || typeof config !== "object") return config;

    const rawProxies = Array.isArray(config.proxies) ? config.proxies : [];
    const providerNames =
      config["proxy-providers"] && typeof config["proxy-providers"] === "object"
        ? Object.keys(config["proxy-providers"])
        : [];

    const allProxyNames = uniqueList(
      rawProxies.map((p) => (p && typeof p.name === "string" ? p.name.trim() : "")).filter(Boolean)
    );

    // 空订阅或异常内容保护：既没有节点也没有 proxy-providers 时原样放行
    if (allProxyNames.length === 0 && providerNames.length === 0) {
      return config;
    }

    const INFO_RE = /(剩余流量|套餐到期|过期时间|到期时间|重置时间|距离下次|官网|网址|更新订阅|续费|邀请|通知|客服|流量重置|Traffic|Expire|Reset|Website)/i;
    const US_RE = /(美国|美西|美东|洛杉矶|圣何塞|硅谷|西雅图|纽约|达拉斯|芝加哥|凤凰城|阿什本|休斯顿|迈阿密|拉斯维加斯|旧金山|盐湖城|夏洛特|斯波坎|檀香山|(?:^|[^A-Za-z])(?:US|USA)(?=$|[^A-Za-z])|United\s*States|America|🇺🇲|🇺🇸)/i;
    const SG_RE = /(新加坡|狮城|(?:^|[^A-Za-z])SG(?=$|[^A-Za-z])|Singapore|🇸🇬)/i;
    const AI_EXCLUDE_RE = /(香港|(?:^|[^A-Za-z])HK(?=$|[^A-Za-z])|Hong\s*Kong|🇭🇰|中国|大陆|(?:^|[^A-Za-z])CN(?=$|[^A-Za-z])|China|澳门|(?:^|[^A-Za-z])MO(?=$|[^A-Za-z])|Macau|🇲🇴|俄罗斯|(?:^|[^A-Za-z])RU(?=$|[^A-Za-z])|Russia|🇷🇺)/i;
    const AUTO_SKIP_RE = /(下载专用|仅下载|Download|星链|家宽|住宅|实验节点|(?:^|[\s|丨x×])(?:[5-9]|[1-9]\d)(?:x|倍)(?=$|[\s|丨\])】]))/i;

    const TEST_URL = "https://www.gstatic.com/generate_204";
    const US_AUTO_GROUP = "🇺🇸 美国自动";
    const SG_AUTO_GROUP = "🇸🇬 新加坡自动";
    const AI_FALLBACK_GROUP = "⚡ AI 故障转移";

    const injectedGroups = [];
    const managedNames = new Set([PROXY, AI_PROXY, US_AUTO_GROUP, SG_AUTO_GROUP, AI_FALLBACK_GROUP]);

    if (allProxyNames.length > 0) {
      let validNodes = allProxyNames.filter((n) => !INFO_RE.test(n));
      if (validNodes.length === 0) validNodes = allProxyNames.slice();

      const usNodes = validNodes.filter((n) => US_RE.test(n) && !AI_EXCLUDE_RE.test(n));
      const sgNodes = validNodes.filter((n) => SG_RE.test(n) && !US_RE.test(n) && !AI_EXCLUDE_RE.test(n));
      const otherAiNodes = validNodes.filter(
        (n) => !US_RE.test(n) && !SG_RE.test(n) && !AI_EXCLUDE_RE.test(n)
      );

      // 自动测速组尽量避开下载专用/高倍率/实验节点；若过滤后为空则保留全部
      const usAutoNodes = usNodes.filter((n) => !AUTO_SKIP_RE.test(n));
      const sgAutoNodes = sgNodes.filter((n) => !AUTO_SKIP_RE.test(n));
      const otherAutoNodes = otherAiNodes.filter((n) => !AUTO_SKIP_RE.test(n));

      const effectiveUsAuto = usAutoNodes.length > 0 ? usAutoNodes : usNodes;
      const effectiveSgAuto = sgAutoNodes.length > 0 ? sgAutoNodes : sgNodes;
      const effectiveOtherAuto = otherAutoNodes.length > 0 ? otherAutoNodes : otherAiNodes;

      // 1) 主代理组：全部有效节点 + DIRECT 兜底
      injectedGroups.push({
        name: PROXY,
        type: "select",
        proxies: uniqueList([...validNodes, "DIRECT"]),
      });

      // 2) AI / Google 专用自动子组（严格：美国优先 -> 新加坡 -> 其他非港中俄 -> 主代理兜底）
      const fallbackEntries = [];
      const aiSelectEntries = [];

      if (effectiveUsAuto.length > 0) {
        injectedGroups.push({
          name: US_AUTO_GROUP,
          type: "url-test",
          proxies: effectiveUsAuto,
          url: TEST_URL,
          interval: 300,
          tolerance: 50,
        });
        fallbackEntries.push(US_AUTO_GROUP);
      }

      if (effectiveSgAuto.length > 0) {
        injectedGroups.push({
          name: SG_AUTO_GROUP,
          type: "url-test",
          proxies: effectiveSgAuto,
          url: TEST_URL,
          interval: 300,
          tolerance: 50,
        });
        fallbackEntries.push(SG_AUTO_GROUP);
      }

      for (let i = 0; i < effectiveOtherAuto.length; i++) {
        fallbackEntries.push(effectiveOtherAuto[i]);
      }
      fallbackEntries.push(PROXY);

      injectedGroups.push({
        name: AI_FALLBACK_GROUP,
        type: "fallback",
        proxies: uniqueList(fallbackEntries),
        url: TEST_URL,
        interval: 300,
      });

      aiSelectEntries.push(AI_FALLBACK_GROUP);
      if (effectiveUsAuto.length > 0) aiSelectEntries.push(US_AUTO_GROUP);
      if (effectiveSgAuto.length > 0) aiSelectEntries.push(SG_AUTO_GROUP);
      for (let i = 0; i < usNodes.length; i++) aiSelectEntries.push(usNodes[i]);
      for (let i = 0; i < sgNodes.length; i++) aiSelectEntries.push(sgNodes[i]);
      for (let i = 0; i < otherAiNodes.length; i++) aiSelectEntries.push(otherAiNodes[i]);
      aiSelectEntries.push(PROXY);

      // 将 🤖 AI / Google 放在 🚀 主代理之后（顶部第 2 个，方便随时查看或手动指定）
      injectedGroups.splice(1, 0, {
        name: AI_PROXY,
        type: "select",
        proxies: uniqueList(aiSelectEntries),
      });
    } else {
      // 兼容仅使用 proxy-providers 的订阅
      injectedGroups.push({
        name: PROXY,
        type: "select",
        use: providerNames,
        proxies: ["DIRECT"],
      });
      injectedGroups.push({
        name: AI_PROXY,
        type: "select",
        proxies: [AI_FALLBACK_GROUP, US_AUTO_GROUP, SG_AUTO_GROUP, PROXY],
      });
      injectedGroups.push({
        name: US_AUTO_GROUP,
        type: "url-test",
        use: providerNames,
        filter: "(?i)美国|美西|美东|洛杉矶|圣何塞|硅谷|西雅图|纽约|\\bUS\\b|\\bUSA\\b|United States|🇺🇲|🇺🇸",
        proxies: [PROXY],
        url: TEST_URL,
        interval: 300,
        tolerance: 50,
      });
      injectedGroups.push({
        name: SG_AUTO_GROUP,
        type: "url-test",
        use: providerNames,
        filter: "(?i)新加坡|狮城|\\bSG\\b|Singapore|🇸🇬",
        proxies: [PROXY],
        url: TEST_URL,
        interval: 300,
        tolerance: 50,
      });
      injectedGroups.push({
        name: AI_FALLBACK_GROUP,
        type: "fallback",
        proxies: [US_AUTO_GROUP, SG_AUTO_GROUP, PROXY],
        url: TEST_URL,
        interval: 300,
      });
    }

    const existingGroups = Array.isArray(config["proxy-groups"]) ? config["proxy-groups"] : [];
    const remainingGroups = existingGroups.filter((g) => g && !managedNames.has(g.name));
    config["proxy-groups"] = [...injectedGroups, ...remainingGroups];

    // 收集当前配置中全部合法出口，输出规则前逐条校验并自动降级异常目标
    const validTargets = new Set(["DIRECT", "REJECT", "REJECT-DROP", "PASS"]);
    for (let i = 0; i < allProxyNames.length; i++) validTargets.add(allProxyNames[i]);
    for (let i = 0; i < config["proxy-groups"].length; i++) {
      const g = config["proxy-groups"][i];
      if (g && g.name) validTargets.add(g.name);
    }

    const fallbackTarget = validTargets.has(PROXY) ? PROXY : "DIRECT";
    config.rules = sanitizeRules(myRules, validTargets, fallbackTarget);

    // 统一 DNS 配置：纯 UDP + Fake-IP 白名单模式
    // 仅对走代理的海外/AI 域名下发 Fake-IP，国内站点及未列入规则的域名全部返回真实 IP（防 SSRF 误拦截）
    if (!config.dns || typeof config.dns !== "object") {
      config.dns = {};
    }
    config.dns.enable = true;
    config.dns["enhanced-mode"] = "fake-ip";
    if (!config.dns["fake-ip-range"]) {
      config.dns["fake-ip-range"] = "198.18.0.1/16";
    }
    config.dns["default-nameserver"] = ["223.5.5.5", "119.29.29.29"];
    config.dns["nameserver"] = ["223.5.5.5", "119.29.29.29"];
    const fakeIpWhitelist = buildFakeIpWhitelist(config.rules);
    if (fakeIpWhitelist.length > 0) {
      config.dns["fake-ip-filter-mode"] = "whitelist";
      config.dns["fake-ip-filter"] = fakeIpWhitelist;
    }

    return config;
  } catch (e) {
    // 终极防死锁兜底：脚本异常时直接放行原订阅配置
    return config;
  }
}
