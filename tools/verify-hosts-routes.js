// Проверка маршрутов в файле hosts: работает ли адрес для своего имени.
//
//   node tools/verify-hosts-routes.js <файл> [--limit N] [--all] [--offline]
//                                     [--threads N] [--attempts N] [--timeout MS]
//                                     [--no-http] [--no-trust] [--json <файл>]
//
// Зачем. В hosts можно записать любой адрес, и файл будет выглядеть правильно.
// Но если сервер по этому адресу не отвечает или отдаёт ЧУЖОЙ сертификат,
// браузер получит ошибку вместо сайта — то есть запись не помогает, а вредит:
// имя, которое и так резолвилось, теперь ведёт в никуда.
//
// История вопроса. Первая версия проверки спрашивала только «сертификат
// подходит по имени» и пропускала случай, ради которого написана: сервер с
// САМОПОДПИСАННЫМ сертификатом на правильное имя считался рабочим (в отчёте
// «ok (не доверенный)»), потому что цепочка не проверялась вовсе
// (rejectUnauthorized: false). Второй провал — один вердикт «нет ответа» на
// четыре разные причины: блок по адресу, блок по имени, мёртвый адрес и
// сетевая моргалка лечатся по-разному, а чинились одинаково — никак.
//
// Что проверяется теперь, для каждой пары (адрес, имя):
//
//   1. ЦЕПОЧКА СЕРТИФИКАТА ОБЯЗАТЕЛЬНА. rejectUnauthorized: true, плюс своя
//      сверка SAN. Невалидная цепочка — это провал, а не «ok (не доверенный)».
//      Вердикт называет причину: истёк / неизвестный ЦС / самоподписанный /
//      не сходится имя. Ровно так выглядела подмена 191.217.212.16, который на
//      148 имён отвечал сертификатом для bretthart.top.
//
//   2. ТРОЙНАЯ ПРОБА (как в classify_dead.py нашего же прогона по Ростелекому):
//        tcp    — TCP на 443;
//        right  — TLS с настоящим SNI имени;
//        wrong  — TLS с example.org на ТОТ ЖЕ адрес.
//      Отсюда четыре разных вердикта вместо одного «не отвечает»:
//        tcp не прошёл                   -> no-tcp        (блок по адресу)
//        tcp ок, right рвётся, wrong ок  -> sni-filter    (блок по имени)
//        tcp ок, right рвётся, wrong нет -> dead-endpoint (адрес мёртв)
//        всё прошло                      -> works
//      Плюс пятый, которого не было: сервер ответил, но сертификат плохой
//        -> bad-cert.
//
//   3. РАЗДЕЛЕНИЕ 403/451. 403 — это НЕ «геоблок»: Cloudflare-заглушка,
//      «Access Denied» от Akamai и «not available in your region» — три разные
//      вещи с разными выводами. Вердикты: geo / challenge / bot-detect /
//      blocked-451. Проверка имеет смысл только если линия вообще нас пускает,
//      поэтому прогоняется контрольный набор (canary): если контрольные тоже
//      получают 403, вердикты по 403 недействительны и это пишется прямо.
//
//   4. ПОВТОРЫ И ЗАМЕР. Две попытки на имя, берётся лучший результат, задержка
//      TLS-хендшейка пишется в отчёт. Потоков 8–16 (при 30 RTT завышается в
//      3–4 раза: 529 мс против 154 на том же наборе). Canary до, во время и
//      после прогона: если до прошёл, а после нет — прогон выброшен, а не
//      превращён в список «мёртвых» имён. Именно на этом rescue_all2.py
//      вернул 0/248, а через секунды те же адреса отвечали.
//
//   5. НАСТОЯЩИЙ ЛИ ЭТО EDGE. Если адрес отвечает валидным сертификатом на
//      ЧУЖОЕ имя (www.google.com, www.microsoft.com, www.wikipedia.org) — это
//      не Cloudflare, а SNI-прокси. Если он поднимает TLS на несуществующем
//      имени — у него сертификат «на всё». Так 8.6.112.0 и 8.47.69.0 были
//      признаны настоящими адресами Cloudflare (AS13335), а не подменой.
//
// Чего проверка НЕ делает: не ходит в whois/ASN (дорого и требует внешней
// программы) и не гадает про геоблок по одному лишь коду 403.
//
// Код возврата:
//   0 — негодных сертификатов нет (мёртвые записи перечислены, но это свойство
//       линии, а не ошибка файла: «адрес не отвечает» ≠ «адрес мёртв»);
//   1 — есть записи с негодным сертификатом: браузер покажет ошибку;
//   2 — ошибка вызова;
//   3 — замер недействителен (canary не прошёл): результат не является
//       приговором файлу, повторить прогон.
const fs = require("fs");
const path = require("path");
const tls = require("tls");
const net = require("net");
const dns = require("dns");
const https = require("https");

// ---- настройки по умолчанию ------------------------------------------------

const OPTS = {
  limit: 40,
  threads: 10,
  attempts: 2,
  timeout: 6000,
  all: false,
  offline: false,
  http: true,
  trust: true,
  json: null,
  wrongName: "example.org"
};

// ---- константы проверки ----------------------------------------------------

const UA =
  "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
  "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

// Контроль линии: имена, которые не зависят ни от проверяемого файла, ни друг
// от друга. Адреса для них берём свежим резолвом, а не из константы: жёсткий
// IP устаревает молча и превращает canary в вечный провал.
const CANARY_TLS = ["github.com", "www.microsoft.com", "www.apple.com"];

// Контроль «линия нас пускает». Если эти отвечают 2xx, то 403 на конкретном
// имени — это вердикт самого имени, а не свойство линии. Именно так 135 имён
// Akamai «Access Denied» не были признаны геоблоком в final_classify.py.
const CANARY_HTTP = ["www.microsoft.com", "www.apple.com", "www.ibm.com", "www.bing.com"];

// Имена, которых на настоящем edge быть не может. Валидный сертификат на них
// означает SNI-прокси: настоящий Cloudflare так не умеет.
const TRUST_FOREIGN = ["www.google.com", "www.microsoft.com", "www.wikipedia.org"];
const TRUST_NONEXISTENT = "nonexistent-abcxyz-12345.com";

// Ошибки, означающие «сервер прислал сертификат, но он негодный». После них
// имеет смысл ещё раз поднять TLS без проверки и посмотреть, НА ЧТО он выписан:
// человеку нужно имя, а не код ошибки.
const CHAIN_ERRORS = new Set([
  "DEPTH_ZERO_SELF_SIGNED_CERT",
  "SELF_SIGNED_CERT_IN_CHAIN",
  "UNABLE_TO_VERIFY_LEAF_SIGNATURE",
  "UNABLE_TO_GET_ISSUER_CERT",
  "UNABLE_TO_GET_ISSUER_CERT_LOCALLY",
  "CERT_HAS_EXPIRED",
  "CERT_NOT_YET_VALID",
  "CERT_UNTRUSTED",
  "CERT_SIGNATURE_FAILURE",
  "ERR_TLS_CERT_SIGNATURE_FAILURE"
]);

// Слова геоблока — только явное заявление сервиса о стране/регионе.
// (final_classify.py: «только явное упоминание страны считается доказанным».)
const GEO_RE = new RegExp(
  "(not|isn'?t|is\\s+not|are\\s+not)\\s+(currently\\s+)?(available|supported|accessible)" +
    "\\s+(in|from|for)\\s+your" +
    "|in\\s+your\\s+(region|country|location)" +
    "|(blocked|restricted|unavailable)\\s+in\\s+your\\s+(region|country|location)" +
    "|unsupported_country|country_region_territory" +
    "|access\\s+blocked\\s+in\\s+your" +
    "|available\\s+in\\s+the\\s+eu" +
    "|block\\s+access\\s+from\\s+your\\s+country" +
    "|not\\s+available\\s+in\\s+your\\s+location",
  "i"
);

const CHALLENGE_RE = new RegExp(
  "just\\s+a\\s+moment|checking\\s+your\\s+browser|enable\\s+javascript\\s+and\\s+cookies" +
    "|cf-browser-verification|js_challenge|verify\\s+you\\s+are\\s+(a\\s+)?human",
  "i"
);

// ---- общие помощники -------------------------------------------------------

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function mapLimit(items, limit, fn) {
  const out = new Array(items.length);
  let next = 0;

  const worker = async () => {
    for (;;) {
      const i = next++;
      if (i >= items.length) return;
      out[i] = await fn(items[i], i);
    }
  };

  const workers = [];
  for (let i = 0; i < Math.min(limit, items.length); i++) workers.push(worker());

  return Promise.all(workers).then(() => out);
}

function pad(s, n) {
  s = String(s);
  return s + " ".repeat(Math.max(0, n - s.length));
}

// Резолверы: Яндекс отдаёт гео-DNS для РФ (то есть «что видит человек здесь»),
// Cloudflare — «что видит европеец». Расхождение — не ошибка само по себе, но
// знать о нём надо.
function makeResolver(servers) {
  const r = new dns.promises.Resolver({ timeout: 4000, tries: 1 });
  r.setServers(servers);
  return r;
}

const resolvers = [makeResolver(["77.88.8.8"]), makeResolver(["1.1.1.1"])];

async function resolve4(host) {
  for (const r of resolvers) {
    try {
      const a = await r.resolve4(host);
      if (a && a.length) return a;
    } catch (e) {
      // пробуем следующий
    }
  }
  try {
    const a = await dns.promises.resolve4(host);
    if (a && a.length) return a;
  } catch (e) {
    // имени нет
  }
  return [];
}

function sanList(cert) {
  if (!cert || !cert.subjectaltname) return [];

  return String(cert.subjectaltname)
    .split(",")
    .map((s) => s.trim())
    .filter((s) => /^DNS:/i.test(s))
    .map((s) => s.slice(4).trim().toLowerCase().replace(/\.$/, ""))
    .filter(Boolean);
}

// Подстановочное имя покрывает РОВНО один уровень: *.example.com подходит для
// a.example.com, но не для a.b.example.com и не для самого example.com.
function nameMatches(names, host) {
  const h = String(host).toLowerCase();

  for (const raw of names) {
    // DNS-имена регистронезависимы, и сертификат вправе прийти в любом регистре
    const n = String(raw).toLowerCase();
    if (n === h) return true;

    if (n.startsWith("*.")) {
      const base = n.slice(2);
      if (!base || !h.endsWith("." + base)) continue;
      const head = h.slice(0, h.length - base.length - 1);
      if (head.includes(".")) continue;
      return true;
    }
  }

  return false;
}

function certInfo(cert) {
  if (!cert || !cert.raw) return null;

  return {
    cn: (cert.subject && cert.subject.CN) || "",
    issuer: (cert.issuer && (cert.issuer.O || cert.issuer.CN)) || "",
    san: sanList(cert),
    validTo: cert.valid_to || ""
  };
}

// ---- пробы ----------------------------------------------------------------

function tcpProbe(ip, port, timeout) {
  return new Promise((resolve) => {
    const started = Date.now();
    const socket = net.connect({ host: ip, port: port, timeout: timeout });
    let settled = false;

    const done = (ok, code) => {
      if (settled) return;
      settled = true;
      try {
        socket.destroy();
      } catch (e) {
        // уже закрыт
      }
      resolve({ ok: ok, code: code || null, ms: Date.now() - started });
    };

    socket.on("connect", () => done(true, null));
    socket.on("timeout", () => done(false, "timeout"));
    socket.on("error", (e) => done(false, e.code || e.message));
  });
}

// strict: true  — цепочка и имя проверяются, невалидный сертификат = провал;
// strict: false — только «поднимается ли TLS вообще» (проба wrong и подглядывание
// за сертификатом). Для вердикта такая проба не годится никогда.
function tlsProbe(ip, host, options) {
  const strict = options.strict !== false;
  const timeout = options.timeout || OPTS.timeout;
  const port = options.port || 443;

  return new Promise((resolve) => {
    const started = Date.now();
    const state = { sanMatch: null, san: [] };
    let settled = false;
    let socket = null;

    const done = (result) => {
      if (settled) return;
      settled = true;
      try {
        if (socket) socket.destroy();
      } catch (e) {
        // уже закрыт
      }
      resolve(Object.assign({ host: host, ip: ip, ms: Date.now() - started }, result));
    };

    const connectOptions = {
      host: ip,
      port: port,
      servername: host,
      rejectUnauthorized: strict,
      timeout: timeout
    };

    // Своя сверка SAN. Нельзя передать undefined: Node отвергает такое значение.
    if (strict) {
      connectOptions.checkServerIdentity = (servername, cert) => {
        const names = sanList(cert);
        state.san = names;
        state.sanMatch = nameMatches(names, servername);
        // Сертификат уже здесь: в обработчике ошибки его взять будет неоткуда,
        // а человеку нужно «выписан на bretthart.top», а не код ошибки.
        state.cert = certInfo(cert);

        if (state.sanMatch) return undefined;

        // Имя не сошлось — это провал, даже если цепочка цела.
        const err = new Error("сертификат выписан не на " + servername);
        err.code = "ERR_TLS_CERT_ALTNAME_INVALID";
        return err;
      };
    }

    socket = tls.connect(connectOptions, () => {
      done({
        ok: true,
        authorized: socket.authorized === true,
        code: null,
        cert: certInfo(socket.getPeerCertificate()),
        sanMatch: state.sanMatch
      });
    });

    socket.on("error", (e) => {
      done({
        ok: false,
        authorized: false,
        code: e.code || e.message || "error",
        cert: state.cert || null,
        sanMatch: state.sanMatch
      });
    });

    socket.on("timeout", () => {
      done({
        ok: false,
        authorized: false,
        code: "timeout",
        cert: state.cert || null,
        sanMatch: state.sanMatch
      });
    });
  });
}

function isCertError(code) {
  return code === "ERR_TLS_CERT_ALTNAME_INVALID" || CHAIN_ERRORS.has(code);
}

// Строгая проба имени. Если цепочка не сошлась, сервер всё равно прислал
// сертификат — поднимаем TLS второй раз без проверки и читаем, НА ЧТО он
// выписан. Человеку нужно «выписан на bretthart.top», а не код ошибки.
async function rightProbe(ip, host, timeout) {
  const r = await tlsProbe(ip, host, { strict: true, timeout: timeout });

  if (r.ok) return r;

  if (CHAIN_ERRORS.has(r.code)) {
    const peek = await tlsProbe(ip, host, { strict: false, timeout: timeout });

    if (peek.ok) {
      r.cert = peek.cert;
      r.sanMatch = nameMatches(peek.cert ? peek.cert.san : [], host);
      r.peeked = true;
    }
  }

  return r;
}

function certReason(r) {
  const cn = r.cert && r.cert.cn ? r.cert.cn : "";
  const san = r.cert && r.cert.san && r.cert.san.length ? r.cert.san.slice(0, 3).join(", ") : "";

  let who;
  if (cn) who = "сертификат выписан на " + cn;
  else if (san) who = "SAN: " + san;
  else who = "что именно выписано — прочитать не удалось";

  switch (r.code) {
    case "ERR_TLS_CERT_ALTNAME_INVALID":
      return "не сходится имя — " + who;
    case "CERT_HAS_EXPIRED":
      return "сертификат истёк — " + who;
    case "CERT_NOT_YET_VALID":
      return "сертификат ещё не действует — " + who;
    case "DEPTH_ZERO_SELF_SIGNED_CERT":
    case "SELF_SIGNED_CERT_IN_CHAIN":
      return "самоподписанный сертификат — " + who;
    case "UNABLE_TO_VERIFY_LEAF_SIGNATURE":
    case "UNABLE_TO_GET_ISSUER_CERT":
    case "UNABLE_TO_GET_ISSUER_CERT_LOCALLY":
      return "неизвестный ЦС — " + who;
    case "CERT_UNTRUSTED":
      return "сертификат не доверенный — " + who;
    default:
      return "проверка сертификата: " + r.code + " — " + who;
  }
}

// ---- HTTP: что именно отвечает сервис --------------------------------------

function bodyText(html) {
  return String(html || "")
    .replace(/<script[\s\S]*?<\/script>/gi, " ")
    .replace(/<style[\s\S]*?<\/style>/gi, " ")
    .replace(/<[^>]+>/g, " ")
    .replace(/&nbsp;/gi, " ")
    .replace(/\s+/g, " ")
    .trim();
}

function baseDomain(h) {
  return String(h).toLowerCase().split(".").slice(-2).join(".");
}

function sameBaseDomain(a, b) {
  return baseDomain(a) === baseDomain(b);
}

function parseLocation(loc, current) {
  try {
    const u = new URL(loc, "https://" + current + "/");
    return { host: u.hostname, path: (u.pathname || "/") + (u.search || "") };
  } catch (e) {
    return null;
  }
}

function httpProbe(ip, host, options) {
  const timeout = options.timeout || OPTS.timeout;

  return new Promise((resolve) => {
    const started = Date.now();

    const req = https.request(
      {
        host: ip,
        port: 443,
        path: options.path || "/",
        method: "GET",
        servername: host,
        rejectUnauthorized: true,
        agent: false, // агент переиспользует сокет по адресу и смешал бы имена
        timeout: timeout,
        headers: {
          Host: host,
          "User-Agent": UA,
          Accept: "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
          "Accept-Language": "ru-RU,ru;q=0.9,en-US;q=0.8,en;q=0.7",
          "Accept-Encoding": "identity",
          Connection: "close"
        }
      },
      (res) => {
        let body = "";
        res.setEncoding("utf8");
        res.on("data", (c) => {
          if (body.length < 20000) body += c;
        });
        res.on("end", () => {
          resolve({
            ok: true,
            status: res.statusCode,
            headers: res.headers,
            body: body,
            ms: Date.now() - started
          });
        });
      }
    );

    req.on("error", (e) => resolve({ ok: false, code: e.code || e.message }));
    req.on("timeout", () => {
      req.destroy();
      resolve({ ok: false, code: "timeout" });
    });
    req.end();
  });
}

// 301 на www.<домен> — обычное дело, и вердикт живёт на цели перехода: без
// перехода «serves» на редиректе скрывает геоблок за ним (http_check2.py).
async function httpCheck(ip, host, timeout) {
  let curHost = host;
  let curPath = "/";
  const chain = [];

  for (let hop = 0; hop < 3; hop++) {
    const r = await httpProbe(ip, curHost, { path: curPath, timeout: timeout });

    if (!r.ok) {
      // неудача на переходе не отменяет уже полученный ответ
      if (chain.length === 0) chain.push({ host: curHost, err: r.code });
      break;
    }

    chain.push({
      host: curHost,
      status: r.status,
      headers: r.headers,
      body: r.body,
      ms: r.ms
    });

    const loc = r.headers.location;
    if (!loc || [301, 302, 303, 307, 308].indexOf(r.status) < 0) break;

    const next = parseLocation(loc, curHost);
    if (!next || !sameBaseDomain(next.host, host)) break;

    curHost = next.host;
    curPath = next.path;
  }

  return chain;
}

function httpVerdict(hop) {
  const st = hop.status;
  const headers = hop.headers || {};
  const hay = String(hop.body || "").slice(0, 20000).toLowerCase();
  const textLen = bodyText(hop.body).length;

  // 451 — блокировка по требованию закона, отдельный вердикт, а не «геоблок»
  if (st === 451) return "blocked-451";

  // Явное заявление о стране. На странице с кодом 2xx такие слова бывают и в
  // мирном тексте, поэтому там требуем ещё и «страница похожа на заглушку».
  if (GEO_RE.test(hay) && (st >= 400 || textLen < 1500)) return "geo";

  if (String(headers["cf-mitigated"] || "").toLowerCase() === "challenge") return "challenge";
  if (CHALLENGE_RE.test(hay)) return "challenge";

  if (st === 401 || st === 407) return "auth";
  if (st >= 500) return "server-error";
  if (st >= 200 && st < 400) return "serves";
  if (st === 403 || st === 444) return "bot-detect";
  if (st === 404) return "not-found";

  return "other-" + st;
}

function classifyHttp(chain) {
  const good = (chain || []).filter((h) => !h.err);

  if (good.length === 0) {
    const first = (chain || [])[0];
    return { verdict: null, note: "http не ответил: " + (first ? first.err : "нет пробы") };
  }

  // геоблок на любом шаге цепочки считается
  for (const hop of good) {
    if (httpVerdict(hop) === "geo") return { verdict: "geo", hop: hop };
  }

  const last = good[good.length - 1];
  return { verdict: httpVerdict(last), hop: last };
}

// ---- вердикты --------------------------------------------------------------

function rank(verdict) {
  switch (verdict) {
    case "works":
      return 5;
    case "bad-cert":
      return 4;
    case "sni-filter":
      return 3;
    case "dead-endpoint":
      return 2;
    default:
      return 1;
  }
}

// Сервер ответил сертификатом, но годным его назвать нельзя. Цепочка или имя —
// всё равно провал: браузер покажет ошибку.
function classifyTls(triple) {
  const tcp = triple.tcp;
  const right = triple.right;
  const wrong = triple.wrong;

  if (!tcp || !tcp.ok) {
    return { verdict: "no-tcp", reason: "TCP 443 не поднялся: " + (tcp ? tcp.code : "нет пробы") };
  }

  if (right && right.ok) {
    return { verdict: "works", reason: "" };
  }

  if (right && isCertError(right.code)) {
    return { verdict: "bad-cert", reason: certReason(right) };
  }

  if (wrong && wrong.ok) {
    // ERR_SSL_* — это TLS-alert ОТ СЕРВЕРА: адрес живой и говорит по TLS, но
    // именно это имя не обслуживает (у Cloudflare нет такой зоны). Это не блок
    // по имени: DPI рвёт соединение раньше, таймаутом или RST.
    if (/^ERR_SSL_/.test(right.code || "")) {
      return {
        verdict: "dead-endpoint",
        reason: "адрес отвечает, но сам отказывает в TLS для этого имени (" + right.code + ")"
      };
    }

    return {
      verdict: "sni-filter",
      reason: "TLS с настоящим именем рвётся, с " + OPTS.wrongName + " на тот же адрес проходит"
    };
  }

  return {
    verdict: "dead-endpoint",
    reason:
      "TCP есть, TLS не поднимается ни на одном имени" +
      (right && right.code ? " (" + right.code + ")" : "")
  };
}

async function tripleProbe(ip, host) {
  const tcp = await tcpProbe(ip, 443, OPTS.timeout);

  if (!tcp.ok) {
    const triple = { tcp: tcp, right: null, wrong: null };
    return Object.assign(triple, classifyTls(triple));
  }

  const [right, wrong] = await Promise.all([
    rightProbe(ip, host, OPTS.timeout),
    // Проба wrong намеренно без проверки сертификата: вопрос только «отвечает
    // ли адрес вообще, когда имя не то, которое режут».
    // Оговорка: example.org живёт на Cloudflare, поэтому на CF-edge адресе
    // проба проходит и без фильтрации. Для адресов, которые не edge, она
    // различает sni-filter и dead-endpoint (проверено на 82 именах Meta).
    tlsProbe(ip, OPTS.wrongName, { strict: false, timeout: OPTS.timeout })
  ]);

  const triple = { tcp: tcp, right: right, wrong: wrong };
  return Object.assign(triple, classifyTls(triple));
}

// ---- canary ----------------------------------------------------------------

async function tlsCanary() {
  for (const host of CANARY_TLS) {
    const ips = await resolve4(host);
    if (!ips.length) continue;

    for (const ip of ips.slice(0, 2)) {
      const r = await tlsProbe(ip, host, { strict: true, timeout: Math.min(OPTS.timeout, 8000) });
      if (r.ok && r.authorized) return { ok: true, host: host, ip: ip, ms: r.ms };
    }
  }

  return { ok: false, host: null, ip: null, ms: null };
}

async function httpCanary() {
  const results = await mapLimit(CANARY_HTTP, 4, async (host) => {
    const ips = await resolve4(host);
    if (!ips.length) return { host: host, verdict: null, note: "не резолвится" };

    const chain = await httpCheck(ips[0], host, OPTS.timeout);
    const c = classifyHttp(chain);

    return {
      host: host,
      ip: ips[0],
      verdict: c.verdict,
      status: c.hop ? c.hop.status : null,
      note: c.note || ""
    };
  });

  const serves = results.filter((r) => r.verdict === "serves").length;

  // Один ответивший контрольный — это «повезло», а не «линия нас пускает».
  return { results: results, serves: serves, valid: serves >= 2 };
}

// ---- 5. настоящий ли это edge ---------------------------------------------

// Ответ «обслуживает ли этот адрес ЛЮБОЕ имя». Настоящий edge так не умеет:
// у Cloudflare нет зоны www.google.com, значит TLS обязан оборваться.
//   sni-proxy — валидный сертификат на все чужие имена сразу;
//   mitm      — валидный сертификат на НЕСУЩЕСТВУЮЩЕЕ имя: настоящий ЦС такое
//               не подпишет, значит доверие подменено;
//   partial   — обслуживает часть чужих имён (крупный CDN, проверять вручную);
//   real-edge — чужие имена не обслуживает, то есть ведёт себя как edge.
// Отдельно запоминается «поднял ли TLS на несуществующем имени»: сервер с
// сертификатом по умолчанию это делает и ничего не нарушает, поэтому это
// уточнение, а не приговор.
function trustVerdictOf(foreign, ghost) {
  const answered = foreign.filter((f) => f.ok).length;

  if (answered === foreign.length) return "sni-proxy";
  if (ghost && ghost.ok && ghost.authorized === true) return "mitm";
  if (answered > 0) return "partial";
  return "real-edge";
}

async function trustAddress(ip, timeout) {
  const foreign = await mapLimit(TRUST_FOREIGN, 3, async (name) => {
    const r = await tlsProbe(ip, name, { strict: true, timeout: timeout });
    return { name: name, ok: r.ok && r.authorized === true, code: r.code || null };
  });

  // Без проверки сертификата: вопрос «поднимает ли он TLS на несуществующем
  // имени». Настоящий edge так не делает, сертификат «на всё» — делает.
  const ghost = await tlsProbe(ip, TRUST_NONEXISTENT, { strict: false, timeout: timeout });

  return {
    ip: ip,
    verdict: trustVerdictOf(foreign, ghost),
    foreign: foreign,
    ghost: ghost.ok,
    ghostAuthorized: ghost.authorized === true,
    ghostCode: ghost.code
  };
}

const TRUST_TEXT = {
  "real-edge": "чужие имена не обслуживает — ведёт себя как edge",
  "sni-proxy": "отвечает валидным сертификатом на ЛЮБОЕ имя — это прокси, а не edge",
  mitm: "валидный сертификат на несуществующее имя — доверие подменено",
  partial: "обслуживает часть чужих имён — проверьте вручную"
};

// ---- разбор файла ----------------------------------------------------------

function parseHostsFile(target) {
  const entries = []; // { ip, host }
  const skipped = { block: 0, private: 0, v6: 0, bad: 0 };

  for (const raw of fs.readFileSync(target, "utf8").split("\n")) {
    const line = raw.trim();
    if (!line || line.startsWith("#")) continue;

    const parts = line.split(/\s+/);
    if (parts.length < 2) {
      skipped.bad++;
      continue;
    }

    const ip = parts[0];

    if (ip === "0.0.0.0" || ip === "::1" || ip.startsWith("127.")) {
      skipped.block++;
      continue;
    }

    // приватные адреса вне чужой сети не работают — проверять сертификат бессмысленно
    const m = ip.match(/^(\d+)\.(\d+)\./);
    if (m) {
      const a = +m[1];
      const b = +m[2];
      if (a === 10 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168)) {
        skipped.private++;
        continue;
      }
    }

    if (ip.includes(":")) {
      skipped.v6++;
      continue;
    }

    for (const host of parts.slice(1)) {
      const h = host.toLowerCase();
      if (!/^[a-z0-9][a-z0-9.-]*\.[a-z]{2,}$/.test(h)) {
        skipped.bad++;
        continue;
      }
      entries.push({ ip: ip, host: h });
    }
  }

  return { entries: entries, skipped: skipped };
}

// ---- аргументы -------------------------------------------------------------

const VALUE_FLAGS = new Set(["--limit", "--threads", "--attempts", "--timeout", "--json", "--wrong-name"]);

function parseArgs(argv) {
  const positional = [];

  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];

    if (VALUE_FLAGS.has(a)) {
      const v = argv[i + 1];
      if (v === undefined) {
        console.error("у флага " + a + " нет значения");
        process.exit(2);
      }
      i++;
      const key = a.slice(2).replace(/-([a-z])/g, (_, c) => c.toUpperCase());
      OPTS[key] = v;
      continue;
    }

    if (a === "--all") OPTS.all = true;
    else if (a === "--offline") OPTS.offline = true;
    else if (a === "--no-http") OPTS.http = false;
    else if (a === "--no-trust") OPTS.trust = false;
    else if (a.startsWith("--")) {
      console.error("неизвестный флаг: " + a);
      process.exit(2);
    } else positional.push(a);
  }

  OPTS.limit = Math.max(1, parseInt(OPTS.limit, 10) || 40);
  OPTS.attempts = Math.max(1, Math.min(4, parseInt(OPTS.attempts, 10) || 2));
  OPTS.timeout = Math.max(1000, parseInt(OPTS.timeout, 10) || 6000);

  // Потоков больше 16 не бывает намеренно: при 30 RTT завышается в 3–4 раза,
  // то есть замер перестаёт быть замером.
  const asked = parseInt(OPTS.threads, 10) || 10;
  OPTS.threads = Math.max(1, Math.min(16, asked));
  if (asked > 16) {
    console.log("(потоков больше 16 не бывает: RTT завышается в 3–4 раза, ставлю 16)");
  }

  return positional;
}

// ---- основной прогон -------------------------------------------------------

async function main(argv) {
  const positional = parseArgs(argv);
  const file = positional[0];

  if (!file) {
    console.error("использование: node tools/verify-hosts-routes.js <файл> [--limit N] [--all] [--offline]");
    console.error(
      "              [--threads 8..16] [--attempts 2] [--timeout 6000] [--no-http] [--no-trust] [--json out.json]"
    );
    process.exit(2);
  }

  const target = path.resolve(file);

  if (!fs.existsSync(target)) {
    console.error("нет файла: " + target);
    process.exit(2);
  }

  const parsed = parseHostsFile(target);
  const entries = parsed.entries;

  console.log("файл: " + path.basename(target));
  console.log("пар (адрес, имя): " + entries.length);
  console.log(
    "пропущено: блокировок " +
      parsed.skipped.block +
      ", приватных " +
      parsed.skipped.private +
      ", IPv6 " +
      parsed.skipped.v6 +
      ", мусора " +
      parsed.skipped.bad
  );
  console.log("");

  if (OPTS.offline) {
    console.log("--offline: проверка не выполнялась");
    process.exit(0);
  }

  if (entries.length === 0) {
    console.log("проверять нечего: в файле нет пар (адрес, имя), кроме блокировок и приватных");
    process.exit(0);
  }

  // выборка: равномерно по файлу, а не первые N (иначе проверим один сервис)
  let sample = entries;
  if (!OPTS.all && entries.length > OPTS.limit) {
    sample = [];
    const step = entries.length / OPTS.limit;
    for (let i = 0; i < OPTS.limit; i++) sample.push(entries[Math.floor(i * step)]);
  }

  // ---- canary до прогона
  console.log("=== контроль линии ===");
  const canaryBefore = await tlsCanary();

  if (!canaryBefore.ok) {
    console.log("  ни одно контрольное имя не открылось: " + CANARY_TLS.join(", "));
    console.log("");
    console.log("RESULT: замер недействителен — линия недоступна.");
    console.log("        Это НЕ приговор файлу hosts: проверять было нечем.");
    console.log("        Проверьте сеть и повторите прогон.");
    process.exit(3);
  }

  console.log("  " + pad(canaryBefore.host, 22) + canaryBefore.ip + "   TLS ok, " + canaryBefore.ms + " мс");

  let httpCan = null;

  if (OPTS.http) {
    httpCan = await httpCanary();

    for (const r of httpCan.results) {
      console.log(
        "  " + pad(r.host, 22) + pad(r.status === null ? "—" : String(r.status), 5) + (r.verdict || r.note)
      );
    }

    if (!httpCan.valid) {
      console.log("");
      console.log("  ВНИМАНИЕ: контрольные отвечают не 2xx (" + httpCan.serves + " из " + httpCan.results.length + ").");
      console.log("  Значит линия нас не пускает, и вердикты geo/challenge/bot-detect");
      console.log("  по 403 ничего не доказывают. Это будет сказано и в отчёте ниже.");
    }
  }

  console.log("");
  console.log(
    "проверяю " +
      sample.length +
      " пар" +
      (OPTS.all ? " (все)" : " (выборка)") +
      ", потоков " +
      OPTS.threads +
      ", попыток " +
      OPTS.attempts
  );
  console.log("");

  // ---- прогон
  let completed = 0;
  let canaryFails = 0;

  const results = await mapLimit(sample, OPTS.threads, async (entry) => {
    const ip = entry.ip;
    const host = entry.host;

    const dnsIps = await resolve4(host);

    const attempts = [];
    for (let a = 0; a < OPTS.attempts; a++) {
      if (a > 0) await sleep(300); // два запроса подряд — это один замер, а не два
      attempts.push(await tripleProbe(ip, host));
    }

    // Лучший результат из попыток: одна попытка может попасть в моргание линии.
    const best = attempts.slice().sort((x, y) => rank(y.verdict) - rank(x.verdict))[0];
    const passed = attempts.filter((x) => x.verdict === best.verdict).length;

    const ms = best.right && best.right.ok ? best.right.ms : best.tcp && best.tcp.ok ? best.tcp.ms : null;

    let http = null;
    if (OPTS.http && best.verdict === "works") {
      const chain = await httpCheck(ip, host, OPTS.timeout);
      const c = classifyHttp(chain);
      http = {
        verdict: c.verdict,
        status: c.hop ? c.hop.status : null,
        server: c.hop && c.hop.headers ? c.hop.headers.server || "" : "",
        cfCountry: c.hop && c.hop.headers ? c.hop.headers["cf-ipcountry"] || "" : "",
        note: c.note || ""
      };
    }

    completed++;

    // canary посреди прогона: моргание линии видно сразу, а не в конце
    if (completed % 10 === 0) {
      const mid = await tlsCanary();
      if (!mid.ok) canaryFails++;
      console.log("  " + completed + " из " + sample.length + (mid.ok ? "" : "   canary не прошёл!"));
    }

    return {
      host: host,
      ip: ip,
      verdict: best.verdict,
      reason: best.reason,
      ms: ms,
      passed: passed,
      attempts: attempts.length,
      http: http,
      sameDns: dnsIps.indexOf(ip) >= 0,
      dnsIps: dnsIps
    };
  });

  // ---- canary после прогона
  const canaryAfter = await tlsCanary();
  const runValid = canaryAfter.ok && canaryFails < 2;

  console.log("");
  console.log("=== контроль линии после прогона ===");
  console.log(
    "  " +
      (canaryAfter.ok
        ? canaryAfter.host + " " + canaryAfter.ip + "   TLS ok, " + canaryAfter.ms + " мс"
        : "НЕ ПРОШЁЛ")
  );
  if (canaryFails > 0) console.log("  провалов canary во время прогона: " + canaryFails);

  // ---- 5. доверие к адресам
  const trust = new Map();

  if (OPTS.trust) {
    const ips = [...new Set(results.filter((r) => r.verdict === "works").map((r) => r.ip))];

    if (ips.length > 0) {
      const checked = await mapLimit(ips, 4, (ip) => trustAddress(ip, OPTS.timeout));
      for (const t of checked) trust.set(t.ip, t);
    }
  }

  // ---- отчёт
  const buckets = { works: [], "bad-cert": [], "sni-filter": [], "dead-endpoint": [], "no-tcp": [] };
  for (const r of results) {
    if (!buckets[r.verdict]) buckets[r.verdict] = [];
    buckets[r.verdict].push(r);
  }

  const httpBuckets = new Map();
  for (const r of results) {
    if (!r.http || !r.http.verdict) continue;
    if (!httpBuckets.has(r.http.verdict)) httpBuckets.set(r.http.verdict, []);
    httpBuckets.get(r.http.verdict).push(r);
  }

  console.log("");
  console.log("=== итог ===");
  console.log("works          " + pad(buckets.works.length, 4) + "запись работает: валидный сертификат на это имя");
  console.log(
    "bad-cert       " + pad(buckets["bad-cert"].length, 4) + "сертификат негодный — браузер покажет ошибку"
  );
  console.log(
    "sni-filter     " +
      pad(buckets["sni-filter"].length, 4) +
      "блок по ИМЕНИ: hosts не поможет, нужен DPI-обход"
  );
  console.log(
    "dead-endpoint  " +
      pad(buckets["dead-endpoint"].length, 4) +
      "адрес мёртв: TCP есть, TLS ни на чём не встаёт"
  );
  console.log(
    "no-tcp         " + pad(buckets["no-tcp"].length, 4) + "блок по АДРЕСУ: TCP 443 не поднимается, нужен туннель"
  );

  if (buckets["bad-cert"].length > 0) {
    console.log("");
    console.log("=== bad-cert: записи, которые ломают браузер ===");
    for (const r of buckets["bad-cert"]) {
      console.log("  " + pad(r.host, 40) + " -> " + pad(r.ip, 16) + r.reason);
    }
  }

  if (buckets["sni-filter"].length > 0) {
    console.log("");
    console.log("=== sni-filter: адрес живой, имя режут по SNI ===");
    for (const r of buckets["sni-filter"]) {
      console.log("  " + pad(r.host, 40) + " -> " + pad(r.ip, 16) + (r.ms === null ? "" : r.ms + " мс"));
    }
    console.log("  Менять адрес бессмысленно: нужен обход DPI (движок) или прокси.");
  }

  if (buckets["dead-endpoint"].length > 0) {
    console.log("");
    console.log("=== dead-endpoint: адрес не обслуживает это имя ===");
    for (const r of buckets["dead-endpoint"]) {
      console.log("  " + pad(r.host, 40) + " -> " + pad(r.ip, 16) + r.reason);
    }
  }

  if (buckets["no-tcp"].length > 0) {
    console.log("");
    console.log("=== no-tcp: до адреса не достучаться ===");
    for (const r of buckets["no-tcp"]) {
      console.log(
        "  " +
          pad(r.host, 40) +
          " -> " +
          pad(r.ip, 16) +
          r.reason +
          (r.sameDns ? "  (адрес из DNS — имя сломано само по себе)" : "")
      );
    }
  }

  // ---- HTTP
  if (httpBuckets.size > 0) {
    console.log("");
    console.log("=== что отвечает сервис (HTTP) ===");

    for (const key of [
      "serves",
      "geo",
      "challenge",
      "bot-detect",
      "blocked-451",
      "auth",
      "server-error",
      "not-found"
    ]) {
      const list = httpBuckets.get(key);
      if (list) console.log("  " + pad(key, 13) + list.length);
    }

    const geo = httpBuckets.get("geo") || [];
    if (geo.length > 0) {
      console.log("");
      console.log("  geo — сервис сам говорит про страну (hosts не исправит):");
      for (const r of geo) console.log("    " + pad(r.host, 40) + r.http.status);
    }

    const challenge = httpBuckets.get("challenge") || [];
    if (challenge.length > 0) {
      console.log("");
      console.log("  challenge — проверка браузера, обычный браузер проходит сам:");
      for (const r of challenge) console.log("    " + pad(r.host, 40) + r.http.status + "  " + r.http.server);
    }

    const bot = httpBuckets.get("bot-detect") || [];
    if (bot.length > 0) {
      console.log("");
      console.log("  bot-detect — 403 без слов про страну: это про клиента, а не про географию");
      console.log("  (www.intel.com и www.dell.com отвечают так же и открываются в браузере):");
      for (const r of bot) {
        console.log(
          "    " + pad(r.host, 40) + r.http.status + "  " + r.http.server + "  " + (r.http.cfCountry || "")
        );
      }
    }

    const by451 = httpBuckets.get("blocked-451") || [];
    if (by451.length > 0) {
      console.log("");
      console.log("  blocked-451 — блокировка по требованию закона:");
      for (const r of by451) console.log("    " + pad(r.host, 40) + "451");
    }

    if (httpCan && !httpCan.valid) {
      console.log("");
      console.log("  ВНИМАНИЕ: контрольные имена не открылись, поэтому geo/challenge/bot-detect");
      console.log("  выше — НЕ доказательство. Повторите прогон, когда линия начнёт пускать.");
    }
  }

  // ---- доверие к адресам
  if (trust.size > 0) {
    console.log("");
    console.log("=== адреса: настоящий edge или прокси ===");

    const byVerdict = new Map();
    for (const t of trust.values()) {
      if (!byVerdict.has(t.verdict)) byVerdict.set(t.verdict, []);
      byVerdict.get(t.verdict).push(t);
    }

    for (const [verdict, list] of byVerdict) {
      console.log("  " + pad(verdict, 13) + list.length + "  — " + TRUST_TEXT[verdict]);
      for (const t of list) {
        const names = t.foreign.filter((f) => f.ok).map((f) => f.name);
        const ghost = t.ghost
          ? "на несуществующем имени TLS поднялся" + (t.ghostAuthorized ? " С ВАЛИДНЫМ СЕРТИФИКАТОМ" : " (сертификат по умолчанию)")
          : "на несуществующем имени TLS не поднялся";
        console.log(
          "    " +
            pad(t.ip, 16) +
            "чужие имена " +
            (names.length ? "отвечают: " + names.join(", ") : "не обслуживает") +
            "; " +
            ghost
        );
      }
    }
  }

  // ---- сводка по DNS
  const sameDns = results.filter((r) => r.sameDns).length;

  console.log("");
  console.log("адрес = DNS сейчас:  " + sameDns + "  (запись ничего не меняет)");
  console.log("адрес ≠ DNS сейчас:  " + (results.length - sameDns) + "  (запись перенаправляет)");

  const unstable = results.filter((r) => r.verdict === "works" && r.passed < r.attempts);
  if (unstable.length > 0) {
    console.log("");
    console.log("работают нестабильно (не все попытки прошли):");
    for (const r of unstable) {
      console.log("  " + pad(r.host, 40) + " -> " + pad(r.ip, 16) + r.passed + " из " + r.attempts);
    }
  }

  // ---- вердикт прогона
  console.log("");

  if (!runValid) {
    console.log(
      "RESULT: замер недействителен — canary не прошёл " +
        (canaryAfter.ok ? "во время прогона" : "после прогона") +
        "."
    );
    console.log("        Сеть моргнула: «мёртвые» записи выше — это свойство момента,");
    console.log("        а не файла. Повторите прогон, прежде чем что-то удалять.");
  } else if (buckets["bad-cert"].length > 0) {
    console.log("RESULT: есть записи с негодным сертификатом — браузер покажет ошибку");
  } else {
    const notWorking = results.length - buckets.works.length;
    console.log(
      "RESULT: ok — негодных сертификатов нет" +
        (notWorking > 0 ? " (но " + notWorking + " записей не работают на этой линии — см. выше)" : "")
    );
  }

  // ---- json
  if (OPTS.json) {
    const out = {
      file: path.basename(target),
      checkedAt: new Date().toISOString(),
      threads: OPTS.threads,
      attempts: OPTS.attempts,
      timeout: OPTS.timeout,
      valid: runValid,
      canary: { before: canaryBefore, after: canaryAfter, midFails: canaryFails },
      httpCanary: httpCan ? { serves: httpCan.serves, valid: httpCan.valid, results: httpCan.results } : null,
      summary: {
        works: buckets.works.length,
        "bad-cert": buckets["bad-cert"].length,
        "sni-filter": buckets["sni-filter"].length,
        "dead-endpoint": buckets["dead-endpoint"].length,
        "no-tcp": buckets["no-tcp"].length
      },
      trust: [...trust.values()],
      entries: results
    };

    fs.writeFileSync(path.resolve(OPTS.json), JSON.stringify(out, null, 1) + "\n", "utf8");
    console.log("");
    console.log("json: " + path.resolve(OPTS.json));
  }

  if (!runValid) process.exit(3);
  process.exit(buckets["bad-cert"].length > 0 ? 1 : 0);
}

// ---- точка входа -----------------------------------------------------------

if (require.main === module) {
  main(process.argv.slice(2)).catch((e) => {
    console.error("сбой проверки: " + (e && e.stack ? e.stack : e));
    process.exit(2);
  });
}

// Логика вердиктов вынесена наружу: её можно проверить на подготовленных данных
// без сети (require() этого файла не запускает прогон).
module.exports = {
  OPTS: OPTS,
  nameMatches: nameMatches,
  sanList: sanList,
  certReason: certReason,
  classifyTls: classifyTls,
  classifyHttp: classifyHttp,
  httpVerdict: httpVerdict,
  trustVerdictOf: trustVerdictOf,
  rank: rank,
  tlsProbe: tlsProbe,
  tcpProbe: tcpProbe
};
