const CLASH_MONITOR_API = "http://127.0.0.1:17890";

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

function isIpHost(host) {
  if (!host) return false;
  if (/^\d{1,3}(\.\d{1,3}){3}$/.test(host)) return true;
  if (host.includes(":")) return true;
  return false;
}

function isLocalOrPrivateHost(host) {
  if (!host) return true;
  const h = host.toLowerCase();
  if (h === "localhost" || h.endsWith(".local") || h.endsWith(".localhost")) return true;
  if (/^(127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)/.test(h)) return true;
  if (h === "::1" || h.startsWith("[")) return true;
  return false;
}

function parseUrlHost(rawUrl) {
  if (!rawUrl || typeof rawUrl !== "string") return "";
  try {
    const u = new URL(rawUrl);
    if (u.protocol !== "http:" && u.protocol !== "https:") return "";
    return (u.hostname || "").trim().toLowerCase().replace(/\.+$/, "");
  } catch {
    return "";
  }
}

function extractRootDomain(host) {
  const clean = (host || "").trim().toLowerCase().replace(/\.+$/, "");
  if (!clean || isIpHost(clean)) return clean;
  const parts = clean.split(".").filter(Boolean);
  if (parts.length <= 2) return clean;

  const lastTwo = parts.slice(-2).join(".");
  if (MULTI_PART_SUFFIXES.has(lastTwo) && parts.length >= 3) {
    return parts.slice(-3).join(".");
  }
  return lastTwo;
}
