// Крошечный CORS-proxy для opencode-go: сайт (GitHub Pages) -> этот Worker -> opencode.ai
// Зачем: opencode.ai не отдаёт CORS-заголовки, браузер блокирует прямой запрос с сайта.
//
// Как поставить (один раз, бесплатно, без карты):
// 1. https://dash.cloudflare.com -> Workers & Pages -> Create Worker
// 2. Заменить код на содержимое этого файла -> Deploy
// 3. Отправить мне полученный URL вида https://deutsch-cards-proxy.<аккаунт>.workers.dev
//    Я впишу его в приложение — дальше нужно будет только вставить API-ключ.

const TARGET = "https://opencode.ai/inference/go/openai/v1/chat/completions";

const CORS = {
  "Access-Control-Allow-Origin": "*",
  "Access-Control-Allow-Methods": "POST, OPTIONS",
  "Access-Control-Allow-Headers": "Authorization, Content-Type, x-opencode-session, Accept",
  "Access-Control-Max-Age": "86400",
};

export default {
  async fetch(request) {
    if (request.method === "OPTIONS") {
      return new Response(null, { status: 204, headers: CORS });
    }
    if (request.method !== "POST") {
      return new Response("Method not allowed", { status: 405, headers: CORS });
    }

    const headers = new Headers();
    for (const h of ["Authorization", "Content-Type", "x-opencode-session", "Accept"]) {
      const v = request.headers.get(h);
      if (v) headers.set(h, v);
    }
    headers.set("User-Agent", "deutsch-cards/1.0");

    const resp = await fetch(TARGET, { method: "POST", headers, body: request.body });
    const outHeaders = new Headers(resp.headers);
    for (const [k, v] of Object.entries(CORS)) outHeaders.set(k, v);
    return new Response(resp.body, { status: resp.status, headers: outHeaders });
  },
};
