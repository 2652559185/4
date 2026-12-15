/**
 * 酷狗音频反代入口。
 *
 * 为什么需要它：酷狗 CDN 给出的播放地址是 `http://fs.<节点>.kugou.com/...`，
 * 在 HTTPS 页面里会被浏览器自动升级到 HTTPS，而该 CDN 的 443 证书与域名不匹配，
 * 播放会在 TLS 阶段失败。这里把音频字节以本站域名 + 合法证书转出去。
 *
 * 路由形态：与 api/qq.js 一致，用扁平入口 + vercel.json rewrite，
 * 因为 frameworkless 项目里带嵌套的 catch-all 会被当成字面路由。
 * `/api/kg-audio/fs.xxx.kugou.com/2026.../a.mp3`
 *   → rewrite 成 `/api/kg-audio?path=/fs.xxx.kugou.com/2026.../a.mp3`
 *
 * 跑 Edge Runtime：可流式返回、没有服务端函数的响应体积缓冲限制。
 */
export const config = { runtime: 'edge' };

/** 只放行酷狗音频节点，避免 Open Proxy。 */
const ALLOWED_HOST = /^fs\.[a-z0-9.-]+\.kugou\.com$/i;

/** 允许引用音频的站点：默认本站；要加自建域名用 KG_AUDIO_ALLOWED_ORIGINS 追加（逗号分隔）。 */
const DEFAULT_ALLOWED_ORIGINS = ['https://www.265255.xyz', 'https://265255.xyz'];

const allowedOrigins = () => {
  const extra = (process.env.KG_AUDIO_ALLOWED_ORIGINS || '')
    .split(',')
    .map((item) => item.trim())
    .filter(Boolean);
  return new Set([...DEFAULT_ALLOWED_ORIGINS, ...extra]);
};

const originOf = (value) => {
  try {
    return new URL(value).origin;
  } catch {
    return '';
  }
};

/**
 * 只让本站页面用这个反代。
 *
 * 别的站点把地址嵌进页面时，浏览器会带对方的 Referer，这里直接拒，避免被当免费音频 CDN。
 * 没有 Referer 也不带 sec-fetch-site 的请求（地址栏直开、curl 调试）放行——否则排查很麻烦，
 * 而这类请求本来也拿不到地址（需要先有带签名的播放地址）。
 */
const isAllowedCaller = (request) => {
  const referer = request.headers.get('referer');
  if (referer) return allowedOrigins().has(originOf(referer));
  const site = request.headers.get('sec-fetch-site');
  if (site) return site === 'same-origin' || site === 'same-site';
  return true;
};

/** 单次最多回传 1 MB：开放的 Range 会被收窄，避免一个请求拖整首歌。 */
const WINDOW = 1024 * 1024;

/** 上游超时，超时按 504 返回，避免函数挂到平台上限。 */
const TIMEOUT_MS = 20000;

const FORWARD_HEADERS = [
  'content-type',
  'content-range',
  'content-length',
  'accept-ranges',
  'etag',
  'last-modified',
];

export default async function handler(request) {
  if (request.method !== 'GET' && request.method !== 'HEAD') {
    return new Response('method not allowed', { status: 405 });
  }

  if (!isAllowedCaller(request)) {
    return new Response('origin not allowed', { status: 403 });
  }

  const url = new URL(request.url);
  const params = new URLSearchParams(url.search);
  const raw = params.get('path') ?? '';
  params.delete('path');

  const clean = raw.replace(/^\/+/, '');
  const slash = clean.indexOf('/');
  if (slash < 1) return new Response('bad request', { status: 400 });

  const host = clean.slice(0, slash);
  const path = clean.slice(slash + 1);
  if (!ALLOWED_HOST.test(host) || !path) return new Response('forbidden', { status: 403 });

  const extra = params.toString();
  const upstreamUrl = `http://${host}/${path}${extra ? `?${extra}` : ''}`;

  // 客户端带了 Range 才收窄成 1 MB 窗口；没带就整段透传，
  // 避免给一个没要 Range 的请求回 206（不合规范，部分客户端会直接判失败）。
  const rangeMatch = (request.headers.get('range') || '').match(/bytes=(\d+)-(\d*)/);
  const hasRange = Boolean(rangeMatch);
  const start = rangeMatch ? Number(rangeMatch[1]) : 0;
  const wantedEnd = rangeMatch && rangeMatch[2] ? Number(rangeMatch[2]) : Infinity;
  const end = Math.min(wantedEnd, start + WINDOW - 1);

  const headers = {
    Host: host,
    'User-Agent': 'Mozilla/5.0',
  };
  if (hasRange) headers.Range = `bytes=${start}-${end}`;
  const ifRange = request.headers.get('if-range');
  if (ifRange) headers['If-Range'] = ifRange;

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), TIMEOUT_MS);
  let upstream;
  try {
    upstream = await fetch(upstreamUrl, { headers, signal: controller.signal });
  } catch (error) {
    return new Response(`upstream failed: ${error?.name || 'error'}`, { status: 504 });
  } finally {
    clearTimeout(timer);
  }

  const out = new Headers();
  for (const key of FORWARD_HEADERS) {
    const value = upstream.headers.get(key);
    if (value) out.set(key, value);
  }
  // 地址里带设备指纹和过期时间，同一地址的字节是稳定的：让浏览器自己存 5 分钟，
  // 拖动进度时不必每次回源。用 private 不让 CDN 缓存，避免不同 Range 命中同一份内容。
  out.set('cache-control', 'private, max-age=300');
  out.set('access-control-allow-origin', '*');

  return new Response(upstream.body, { status: upstream.status, headers: out });
}