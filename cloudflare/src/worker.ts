import { handleLibrary } from "./library.ts";

interface DemoEnv extends Env {
  TUNNEL_ORIGIN_URL?: string;
  EDGE_SHARED_SECRET?: string;
}

function stripCookie(cookieHeader: string | null, name: string): string | null {
  if (!cookieHeader) return null;
  const kept = cookieHeader.split(";").map(c => c.trim()).filter(c => c && !c.startsWith(name + "="));
  return kept.length ? kept.join("; ") : null;
}

function offline(env: DemoEnv): Response {
  return Response.json({
    code: "DEMO_OFFLINE",
    error: "The local AI origin is currently offline.",
    contactEmail: env.PUBLIC_DEMO_EMAIL,
  }, { status: 503, headers: { "Cache-Control": "no-store" } });
}

function endToEndHeaders(source: Headers): Headers {
  const headers = new Headers(source);
  for (const name of (headers.get("Connection") ?? "").split(",")) {
    if (/^[a-z0-9_-]+$/i.test(name.trim())) headers.delete(name.trim());
  }
  for (const name of ["Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
    "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade"]) {
    headers.delete(name);
  }
  return headers;
}

export async function handleProxyRequest(request: Request, env: DemoEnv): Promise<Response> {
  const url = new URL(request.url);
  if (url.pathname === "/api/library" || url.pathname.startsWith("/api/library/")) {
    return handleLibrary(request, env);
  }
  if (!url.pathname.startsWith("/api/") && !url.pathname.startsWith("/health")) {
    return env.ASSETS.fetch(request);
  }

  const origin = URL.parse(env.TUNNEL_ORIGIN_URL?.trim() ?? "");
  if (!origin || !["https:", "http:"].includes(origin.protocol) || origin.host === url.host
      || origin.username || origin.password || origin.pathname !== "/" || origin.search || origin.hash) {
    return offline(env);
  }
  origin.pathname = url.pathname;
  origin.search = url.search;

  const headers = endToEndHeaders(request.headers);
  headers.delete("Host");
  headers.delete("Forwarded");
  headers.delete("X-Forwarded-For");
  headers.delete("X-DocMind-Edge-Secret");
  headers.delete("X-DocMind-Client-IP");
  const filteredCookie = stripCookie(headers.get("Cookie"), "dm_library");
  if (filteredCookie) headers.set("Cookie", filteredCookie);
  else headers.delete("Cookie");
  const clientIp = request.headers.get("CF-Connecting-IP");
  if (clientIp) headers.set("X-DocMind-Client-IP", clientIp);
  if (env.EDGE_SHARED_SECRET) headers.set("X-DocMind-Edge-Secret", env.EDGE_SHARED_SECRET);
  headers.set("X-Forwarded-Proto", "https");
  headers.set("X-Forwarded-Host", url.host);

  let upstream: Response;
  try {
    upstream = await fetch(origin.toString(), {
      method: request.method,
      headers,
      body: request.body,
      redirect: "manual",
      signal: request.signal,
    });
  } catch (error) {
    if (request.signal.aborted) throw error;
    return offline(env);
  }
  if ([502, 504, 520, 521, 522, 523, 524, 530].includes(upstream.status)) {
    await upstream.body?.cancel();
    return offline(env);
  }

  const responseHeaders = endToEndHeaders(upstream.headers);
  responseHeaders.set("Cache-Control", "no-store");
  responseHeaders.set("X-Frame-Options", "DENY");
  responseHeaders.set("X-Content-Type-Options", "nosniff");
  responseHeaders.set("Referrer-Policy", "no-referrer");
  return new Response(upstream.body, {
    status: upstream.status,
    statusText: upstream.statusText,
    headers: responseHeaders,
  });
}

export default { fetch: handleProxyRequest } satisfies ExportedHandler<DemoEnv>;
