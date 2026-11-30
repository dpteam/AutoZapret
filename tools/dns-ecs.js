#!/usr/bin/env node
// tools/dns-ecs.js — адреса через EDNS Client Subnet и, главное, СОГЛАСИЕ ГОЛОСОВ.
//
//   node tools/dns-ecs.js <файл-с-именами | имена...> [--json файл] [--verbose]
//   node tools/dns-ecs.js --selftest     проверки на подготовленных пакетах, без сети
//   node tools/dns-ecs.js --probe        жив ли DoH вообще
//
// Зачем это нужно.
// Свой резолвер видит один адрес имени — тот, который выбрал geo-DNS для нашей
// сети. Если этот адрес заблокирован, хочется «взять другой». EDNS Client Subnet
// (RFC 7871) позволяет спросить публичный DoH так, будто запрос пришёл из другой
// страны, и получить адрес, который эта страна видит у себя.
//
// Почему согласие голосов важнее числа адресов.
// Больше адресов — это ещё не выбор: у крупных сайтов anycast и geo-DNS, поэтому
// 18 стран честно отдают 18 разных адресов, и любой из них так же близок/далёк,
// как остальные. Ценность появляется, когда адрес ОДИН и его подтверждают все:
// все подсети из списка сказали `149.154.167.99` — значит это настоящий адрес
// зоны (так вытащили Telegram DC и Notion), и его можно ставить в hosts. Если
// голоса разошлись — выбор адреса ничего не даёт, и это надо сказать прямо, а
// не выдавать список из 18 адресов как «кандидатов».
//
// Поэтому вывод у каждого имени — не список, а вердикт:
//   stable  — есть адрес, за который согласно подавляющее большинство стран;
//   geodns  — адреса разбросаны, выбор адреса не поможет;
//   single  — известен один адрес, но подтверждения нет (мало голосов);
//   none    — адреса нет: имя не резолвится или ответ пустой.
//
// Свой DNS-парсер обязателен: ответы сжаты указателями 0xC0, а имена в CNAME
// приходят как ссылки внутрь пакета. Без разбора сжатия и цепочек CNAME мы бы
// видели «0 адресов» там, где резолвер всё ответил.
"use strict";

const fs = require("fs");
const path = require("path");
const https = require("https");
const os = require("os");
const zlib = require("zlib");

// ---------------------------------------------------------------- константы

// Подсети для ECS. Это не «все адреса страны», а точки замера: по одной
// заведомо местной сети на страну. Задача — не покрыть страну, а получить
// независимые голоса из разных регионов.
const SUBNETS = [
  { cc: "AU", subnet: "1.0.0.0/24" },      // APNIC, Австралия
  { cc: "US", subnet: "8.8.8.0/24" },      // Google, США
  { cc: "RU", subnet: "77.88.8.0/24" },    // Яндекс, Россия
  { cc: "DE", subnet: "5.0.0.0/24" },      // Deutsche Telekom, Германия
  { cc: "NL", subnet: "212.0.0.0/24" },    // RIPE, Нидерланды
  { cc: "GB", subnet: "81.2.0.0/24" },     // Британия
  { cc: "FR", subnet: "2.0.0.0/24" },      // Orange, Франция
  { cc: "SG", subnet: "116.12.0.0/24" },   // Сингапур
  { cc: "JP", subnet: "126.0.0.0/24" },    // Япония
  { cc: "TR", subnet: "88.224.0.0/24" },   // Турция
  { cc: "KZ", subnet: "2.72.0.0/24" },     // Казахстан
  { cc: "AE", subnet: "94.200.0.0/24" },   // ОАЭ
  { cc: "BR", subnet: "200.128.0.0/24" },  // Бразилия
  { cc: "FI", subnet: "85.76.0.0/24" },    // Финляндия
  { cc: "PL", subnet: "83.0.0.0/24" },     // Польша
  { cc: "CA", subnet: "24.0.0.0/24" },     // Канада
  { cc: "IN", subnet: "49.32.0.0/24" },    // Индия
  { cc: "CN", subnet: "1.180.0.0/24" }     // Китай
];

const RESOLVERS = {
  cloudflare: { name: "cloudflare", url: "https://cloudflare-dns.com/dns-query" },
  google: { name: "google", url: "https://dns.google/dns-query" }
};

// Порог согласия. 0.9 — это «19 из 19», «18 из 19», «17 из 18», но уже НЕ
// «15 из 18». Порог намеренно строгий: у Akamai и CloudFront набор адресов
// гуляет от замера к замеру (у www.amazon.com один прогон дал 11/18, другой
// 15/18), и объявлять это «стабильным адресом для hosts» значит обещать
// больше, чем есть. Меньше 3 голосов — не согласие, а совпадение.
const CONSENSUS_SHARE = 0.9;
const MIN_VOTERS = 3;

const RCODE_NAMES = {
  0: "NOERROR",
  1: "FORMERR",
  2: "SERVFAIL",
  3: "NXDOMAIN",
  4: "NOTIMP",
  5: "REFUSED"
};

// ---------------------------------------------------------------- DNS: сборка

// Кодирует подсеть вида "8.8.8.0/24" в EDNS-опцию 8 (Client Subnet, RFC 7871).
// Формат опции: FAMILY(2) SOURCE-PREFIX(1) SCOPE(1) ADDRESS(ceil(prefix/8)).
// ADDRESS — только значащие байты: для /24 это три байта, а не четыре.
function encodeEcs(subnet) {
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\/(\d{1,2})$/.exec(String(subnet || ""));
  if (!m) throw new Error("плохая подсеть для ECS: " + subnet);

  const octets = [Number(m[1]), Number(m[2]), Number(m[3]), Number(m[4])];
  const prefix = Number(m[5]);
  if (octets.some((o) => o > 255) || prefix > 32) throw new Error("плохая подсеть для ECS: " + subnet);

  const byteCount = Math.ceil(prefix / 8);
  const address = [];
  for (let i = 0; i < byteCount; i++) address.push(octets[i]);
  // Обнуляем биты за пределами префикса, иначе в ECS уедет «8.8.9.0/24» из «8.8.8.0/23».
  const rest = prefix % 8;
  if (rest !== 0 && address.length > 0) {
    address[address.length - 1] &= (0xff << (8 - rest)) & 0xff;
  }

  const data = [0x00, 0x01, prefix, 0x00, ...address]; // family 1 = IPv4, scope 0
  return [0x00, 0x08, (data.length >> 8) & 0xff, data.length & 0xff, ...data];
}

// Собирает DNS-запрос A. ID = 0 — так рекомендует RFC 8484 для DoH (он не нужен,
// потому что ответ приходит в том же HTTP-ответе).
function buildQuery(name, subnet) {
  const labels = String(name).replace(/\.$/, "").split(".");
  if (labels.length === 0 || labels.some((l) => l.length === 0 || l.length > 63)) {
    throw new Error("плохое имя: " + name);
  }

  const parts = [
    0x00, 0x00,             // ID
    0x01, 0x00,             // флаги: RD
    0x00, 0x01,             // вопросов: 1
    0x00, 0x00,             // ответов: 0
    0x00, 0x00,             // authority: 0
    0x00, subnet ? 0x01 : 0x00 // additional: 1, если кладём OPT с ECS
  ];

  for (const label of labels) {
    parts.push(label.length);
    for (let i = 0; i < label.length; i++) parts.push(label.charCodeAt(i) & 0xff);
  }
  parts.push(0x00);         // конец имени
  parts.push(0x00, 0x01);   // QTYPE = A
  parts.push(0x00, 0x01);   // QCLASS = IN

  if (subnet) {
    const option = encodeEcs(subnet);
    parts.push(0x00);                     // имя OPT — корень
    parts.push(0x00, 0x29);               // TYPE = OPT (41)
    parts.push(0x10, 0x00);               // CLASS = размер UDP 4096
    parts.push(0x00, 0x00, 0x00, 0x00);   // extended rcode, version, flags
    parts.push((option.length >> 8) & 0xff, option.length & 0xff);
    parts.push(...option);
  }

  return Buffer.from(parts);
}

// ---------------------------------------------------------------- DNS: разбор

// Читает имя, начиная с offset. Понимает сжатие: указатель 0xC0 — это ссылка
// на ранее записанное имя внутри ЭТОГО ЖЕ пакета. Возвращает имя и позицию,
// следующую за именем в исходном месте (а не там, куда указывал указатель).
function readName(buf, offset) {
  const labels = [];
  let pos = offset;
  let next = offset;
  let jumped = false;
  let guard = 0;

  for (;;) {
    if (guard++ > 128) throw new Error("петля указателей в имени");
    if (pos >= buf.length) throw new Error("имя выходит за границу пакета");

    const len = buf[pos];

    if (len === 0) {
      pos += 1;
      if (!jumped) next = pos;
      break;
    }

    if ((len & 0xc0) === 0xc0) {
      if (pos + 1 >= buf.length) throw new Error("обрезанный указатель имени");
      const ptr = ((len & 0x3f) << 8) | buf[pos + 1];
      if (!jumped) next = pos + 2;
      jumped = true;
      if (ptr >= buf.length) throw new Error("указатель имени за границей пакета");
      pos = ptr;
      continue;
    }

    if ((len & 0xc0) !== 0) throw new Error("неизвестный тип метки в имени");
    if (pos + 1 + len > buf.length) throw new Error("метка имени выходит за границу пакета");

    labels.push(buf.toString("latin1", pos + 1, pos + 1 + len));
    pos += 1 + len;
  }

  return { name: labels.join("."), offset: next };
}

// Разбирает ответ DNS. Нужны только A-записи и CNAME, но заголовок читаем
// целиком: без rcode нельзя отличить NXDOMAIN от пустого ответа.
function parseDnsPacket(buf) {
  if (!Buffer.isBuffer(buf)) throw new TypeError("ожидался Buffer с ответом DNS");
  if (buf.length < 12) throw new Error("пакет короче заголовка DNS (12 байт)");

  const id = buf.readUInt16BE(0);
  const flags = buf.readUInt16BE(2);
  const qdcount = buf.readUInt16BE(4);
  const ancount = buf.readUInt16BE(6);
  const nscount = buf.readUInt16BE(8);
  const arcount = buf.readUInt16BE(10);

  let offset = 12;
  const questions = [];

  for (let i = 0; i < qdcount; i++) {
    const r = readName(buf, offset);
    offset = r.offset;
    if (offset + 4 > buf.length) throw new Error("обрезанный вопрос DNS");
    questions.push({
      name: r.name,
      type: buf.readUInt16BE(offset),
      class: buf.readUInt16BE(offset + 2)
    });
    offset += 4;
  }

  const answers = [];

  for (let i = 0; i < ancount; i++) {
    const r = readName(buf, offset);
    offset = r.offset;
    if (offset + 10 > buf.length) throw new Error("обрезанная запись ответа");

    const type = buf.readUInt16BE(offset);
    const cls = buf.readUInt16BE(offset + 2);
    const ttl = buf.readUInt32BE(offset + 4);
    const rdlength = buf.readUInt16BE(offset + 8);
    offset += 10;

    if (offset + rdlength > buf.length) throw new Error("rdata выходит за границу пакета");

    const rr = { name: r.name, type, class: cls, ttl, rdlength };

    if (type === 1 && rdlength === 4) {
      rr.address = [buf[offset], buf[offset + 1], buf[offset + 2], buf[offset + 3]].join(".");
    } else if (type === 5) {
      // Цель CNAME может быть сжата указателем в любое место пакета.
      rr.target = readName(buf, offset).name;
    }

    answers.push(rr);
    offset += rdlength;
  }

  const qname = questions.length > 0 ? questions[0].name : "";
  const chain = resolveChain(qname, answers);
  const aRecords = answers.filter((a) => a.type === 1 && a.address);

  return {
    id,
    flags,
    rcode: flags & 0x0f,
    truncated: (flags & 0x0200) !== 0,
    questions,
    answers,
    aRecords,
    chain: chain.chain,
    ips: chain.ips,
    fallback: chain.fallback,
    strays: chain.strays,
    qdcount,
    ancount,
    nscount,
    arcount
  };
}

// Идёт по CNAME от имени запроса и собирает A-записи, которые относятся
// ИМЕННО к этой цепочке. Если по цепочке адресов нет (некоторые резолверы
// отдают только конечное имя без CNAME), берём A-записи из ответа как есть —
// но помечаем это флагом fallback, чтобы отчёт не выдавал догадку за факт.
function resolveChain(qname, answers) {
  const cname = new Map();
  for (const a of answers) {
    if (a.type === 5 && a.target) cname.set(a.name.toLowerCase(), a.target.toLowerCase());
  }

  const chain = [String(qname || "").toLowerCase()];
  const seen = new Set(chain);
  let current = chain[0];

  for (let i = 0; i < 16; i++) {
    const target = cname.get(current);
    if (!target || seen.has(target)) break;
    chain.push(target);
    seen.add(target);
    current = target;
  }

  const wanted = new Set(chain);
  const ips = [];
  const strays = [];

  for (const a of answers) {
    if (a.type !== 1 || !a.address) continue;
    if (wanted.has(a.name.toLowerCase())) {
      if (!ips.includes(a.address)) ips.push(a.address);
    } else {
      strays.push(a.address);
    }
  }

  if (ips.length === 0 && strays.length > 0) {
    const unique = [];
    for (const ip of strays) if (!unique.includes(ip)) unique.push(ip);
    return { chain, ips: unique, fallback: true, strays: [] };
  }

  return { chain, ips, fallback: false, strays };
}

// ---------------------------------------------------------------- голоса

function unique(values) {
  const out = [];
  for (const v of values) if (!out.includes(v)) out.push(v);
  return out;
}

// Считает, сколько РАЗНЫХ голосующих назвали адрес.
// voters — массив голосов: либо строки (один адрес от одного резолвера),
// либо массивы (всё, что вернул один участник, например страна).
// Внутри одного голоса повторы не считаются: страна, вернувшая адрес дважды,
// всё равно страна, а не два голоса.
function voteCounts(voters) {
  const counts = new Map();
  for (const voter of voters || []) {
    const list = Array.isArray(voter) ? unique(voter) : [voter];
    for (const ip of list) {
      if (!ip) continue;
      counts.set(ip, (counts.get(ip) || 0) + 1);
    }
  }
  return counts;
}

// Вердикт. total — сколько участников ответили хоть чем-то (не сколько
// запросов сделано): пустой ответ не голосует «против», он просто молчит.
function judge(noEcs, votes, total) {
  const plain = Array.isArray(noEcs) ? noEcs : [];
  const entries = votes instanceof Map ? Array.from(votes.entries()) : Object.entries(votes || {});
  const voters = Number.isFinite(total) ? total : 0;

  if (entries.length === 0) return plain.length > 0 ? "single" : "none";
  if (voters <= 0) return "single";

  const top = entries.reduce((max, e) => Math.max(max, e[1]), 0);
  const share = top / voters;

  if (voters < MIN_VOTERS) return entries.length === 1 ? "single" : "geodns";
  if (entries.length === 1) return share >= CONSENSUS_SHARE ? "stable" : "single";
  return share >= CONSENSUS_SHARE ? "stable" : "geodns";
}

// ---------------------------------------------------------------- DoH

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function dohPost(url, body, timeoutMs) {
  return new Promise((resolve) => {
    let done = false;
    const finish = (result) => {
      if (done) return;
      done = true;
      resolve(result);
    };

    let parsedUrl;
    try {
      parsedUrl = new URL(url);
    } catch (e) {
      return finish({ ok: false, error: "плохой URL: " + url });
    }

    const req = https.request({
      hostname: parsedUrl.hostname,
      port: parsedUrl.port || 443,
      path: parsedUrl.pathname + parsedUrl.search,
      method: "POST",
      headers: {
        "content-type": "application/dns-message",
        accept: "application/dns-message",
        "content-length": body.length,
        "user-agent": "AutoZapret-dns-ecs/1.0"
      },
      timeout: timeoutMs
    }, (res) => {
      const chunks = [];
      res.on("data", (chunk) => chunks.push(chunk));
      res.on("end", () => {
        if (res.statusCode !== 200) {
          return finish({ ok: false, status: res.statusCode, error: "HTTP " + res.statusCode });
        }

        let buf = Buffer.concat(chunks);
        const encoding = String(res.headers["content-encoding"] || "").toLowerCase();

        try {
          if (encoding === "gzip") buf = zlib.gunzipSync(buf);
          else if (encoding === "deflate") buf = zlib.inflateSync(buf);
          else if (encoding === "br") buf = zlib.brotliDecompressSync(buf);
        } catch (e) {
          return finish({ ok: false, error: "не распаковался ответ: " + e.message });
        }

        try {
          finish({ ok: true, parsed: parseDnsPacket(buf), bytes: buf.length });
        } catch (e) {
          finish({ ok: false, error: "не разобрался ответ: " + e.message });
        }
      });
      res.on("error", (e) => finish({ ok: false, error: e.code || e.message }));
    });

    req.on("error", (e) => finish({ ok: false, error: e.code || e.message }));
    req.on("timeout", () => {
      req.destroy();
      finish({ ok: false, error: "таймаут" });
    });

    req.end(body);
  });
}

async function dohWithRetry(url, body, timeoutMs, retries) {
  let last = null;

  for (let attempt = 0; attempt <= retries; attempt++) {
    last = await dohPost(url, body, timeoutMs);
    if (last.ok) return last;

    // 4xx (кроме 429) — это не сеть, а неправильный запрос: повтор не поможет.
    if (last.status && last.status !== 429 && last.status < 500) return last;

    if (attempt < retries) await sleep(250 + attempt * 250);
  }

  return last;
}

// ---------------------------------------------------------------- живой прогон

async function mapLimit(items, limit, worker) {
  const results = new Array(items.length);
  let next = 0;

  const runners = Array.from({ length: Math.max(1, Math.min(limit, items.length)) }, async () => {
    for (;;) {
      const index = next++;
      if (index >= items.length) return;
      results[index] = await worker(items[index], index);
    }
  });

  await Promise.all(runners);
  return results;
}

function rcodeName(rcode) {
  return RCODE_NAMES[rcode] || ("RCODE " + rcode);
}

async function probeName(name, opts) {
  const tasks = [];

  for (const resolver of opts.resolvers) {
    tasks.push({ kind: "plain", resolver });
  }
  for (const subnet of opts.subnets) {
    for (const resolver of opts.resolvers) {
      tasks.push({ kind: "ecs", subnet, resolver });
    }
  }

  const results = await mapLimit(tasks, opts.concurrency, async (task) => {
    const body = buildQuery(name, task.kind === "ecs" ? task.subnet.subnet : null);
    const res = await dohWithRetry(task.resolver.url, body, opts.timeout, opts.retries);
    return { task, res };
  });

  const plainIps = [];
  const plainChains = [];
  const byCountry = new Map();
  const errors = [];
  let plainRcode = null;
  let failed = 0;
  let fallback = 0;

  for (const { task, res } of results) {
    if (!res.ok) {
      failed++;
      if (errors.length < 3) errors.push(res.error);
      continue;
    }

    const parsed = res.parsed;
    if (parsed.fallback) fallback++;

    if (task.kind === "plain") {
      if (plainRcode === null) plainRcode = parsed.rcode;
      for (const ip of parsed.ips) if (!plainIps.includes(ip)) plainIps.push(ip);
      if (parsed.chain.length > 1) plainChains.push(parsed.chain);
      continue;
    }

    const cc = task.subnet.cc;
    if (!byCountry.has(cc)) byCountry.set(cc, []);
    const bucket = byCountry.get(cc);
    for (const ip of parsed.ips) if (!bucket.includes(ip)) bucket.push(ip);
  }

  const voters = [];
  for (const subnet of opts.subnets) {
    voters.push(byCountry.get(subnet.cc) || []);
  }

  const votes = voteCounts(voters);
  const total = Array.from(byCountry.values()).filter((list) => list.length > 0).length;
  const verdict = judge(plainIps, votes, total);

  const addresses = Array.from(votes.entries())
    .map(([ip, count]) => ({ ip, votes: count, share: total > 0 ? count / total : 0 }))
    .sort((a, b) => b.votes - a.votes || a.ip.localeCompare(b.ip));

  return {
    name,
    verdict,
    noEcs: plainIps,
    noEcsRcode: plainRcode,
    chain: plainChains.length > 0 ? plainChains[0] : [],
    votes,
    total,
    attempted: opts.subnets.length,
    failed,
    fallback,
    requests: tasks.length,
    errors: unique(errors),
    byCountry: Object.fromEntries(Array.from(byCountry.entries()).filter((e) => e[1].length > 0)),
    addresses
  };
}

// ---------------------------------------------------------------- отчёт

function tieCount(result) {
  if (result.addresses.length === 0) return 0;
  const top = result.addresses[0].votes;
  let count = 0;
  for (const a of result.addresses) if (a.votes === top) count++;
  return count;
}

function isTied(result) {
  return tieCount(result) > 1;
}

function verdictAdvice(verdict, tied, tiedCount) {
  if (verdict === "stable" && tied) {
    return "все страны подтверждают набор из " + tiedCount +
           " адресов — в hosts можно взять любой из них";
  }
  if (verdict === "stable") return "адрес стабилен — можно ставить в hosts";
  if (verdict === "geodns") return "geo-DNS — адреса разбросаны, выбор адреса ничего не даёт";
  if (verdict === "single") return "известен один адрес, но подтверждения от других стран нет — ставить можно, гарантии нет";
  return "адреса нет — имя не резолвится или ответ пустой";
}

function verdictLabel(verdict, total, topVotes) {
  if (verdict === "stable" && total > 0 && topVotes === total) return "  [согласие полное]";
  if (verdict === "stable") return "  [согласие сильное]";
  return "";
}

function formatReport(name, result, opts) {
  const lines = [];
  lines.push(name);

  if (result.noEcs.length > 0) {
    lines.push("  без ECS:  " + result.noEcs.join(", "));
  } else if (result.noEcsRcode !== null) {
    lines.push("  без ECS:  нет адреса (" + rcodeName(result.noEcsRcode) + ")");
  } else {
    lines.push("  без ECS:  запрос не удался");
  }

  if (result.chain.length > 1) {
    lines.push("  цепочка:  " + result.chain.join(" -> "));
  }

  if (result.addresses.length > 0) {
    const top = result.addresses[0];
    lines.push("  " + top.votes + "/" + result.total + " стран -> " + top.ip +
               verdictLabel(result.verdict, result.total, top.votes));

    for (const extra of result.addresses.slice(1, 8)) {
      lines.push("  " + extra.votes + "/" + result.total + " стран -> " + extra.ip);
    }
    if (result.addresses.length > 8) {
      lines.push("  ... ещё " + (result.addresses.length - 8) + " адрес(ов)");
    }

    // Отдельно и честно: ECS нужен ради НОВЫХ адресов. Если набор тот же,
    // что без ECS, то инструмент ничего не добавил — и это надо сказать,
    // иначе восемь старых адресов выглядят как восемь найденных.
    const fresh = result.addresses.filter((a) => !result.noEcs.includes(a.ip)).length;
    if (result.noEcs.length > 0 && fresh === 0) {
      lines.push("  ECS не добавил адресов — набор тот же, что без ECS");
    } else if (fresh > 0) {
      lines.push("  ECS добавил " + fresh + " адрес(ов) сверх видимых без ECS");
    }
  } else {
    lines.push("  ни одна из " + result.attempted + " подсетей адреса не вернула");
  }

  if (result.total > 0 && result.total < MIN_VOTERS) {
    lines.push("  (мало голосов: " + result.total + " — вывод слабый)");
  }

  if (result.failed > 0) {
    lines.push("  не ответили: " + result.failed + " из " + result.requests + " запросов" +
               (result.errors.length > 0 ? " (" + result.errors.join("; ") + ")" : ""));
  }

  // Ответ без CNAME, где адрес пришёл для другого имени: принимаем, но
  // говорим об этом — иначе догадка выглядела бы как точный факт.
  if (result.fallback > 0) {
    lines.push("  в " + result.fallback + " ответ(ах) не было CNAME — адрес взят по остатку ответа");
  }

  if (result.verdict === "stable" && result.noEcs.length > 0) {
    const topIp = result.addresses[0].ip;
    if (!result.noEcs.includes(topIp)) {
      lines.push("  внимание: без ECS другой адрес (" + result.noEcs.join(", ") +
                 ") — вероятно, локальный geo-DNS");
    }
  }

  if (opts.verbose) {
    for (const subnet of opts.subnets) {
      const ips = result.byCountry[subnet.cc];
      lines.push("    " + subnet.cc + " " + subnet.subnet + " -> " +
                 (ips && ips.length > 0 ? ips.join(", ") : "—"));
    }
  }

  lines.push("  вывод: " + verdictAdvice(result.verdict, isTied(result), tieCount(result)));
  return lines.join("\n");
}

function buildJson(results, opts) {
  const names = {};
  const summary = { stable: 0, geodns: 0, single: 0, none: 0 };

  for (const result of results) {
    summary[result.verdict]++;
    names[result.name] = {
      verdict: result.verdict,
      noEcs: result.noEcs,
      noEcsRcode: result.noEcsRcode === null ? null : rcodeName(result.noEcsRcode),
      chain: result.chain,
      votes: Object.fromEntries(result.addresses.map((a) => [a.ip, a.votes])),
      total: result.total,
      attempted: result.attempted,
      failed: result.failed,
      fallback: result.fallback,
      byCountry: result.byCountry,
      addresses: result.addresses,
      newViaEcs: result.addresses.filter((a) => !result.noEcs.includes(a.ip)).length,
      tied: isTied(result),
      tiedCount: tieCount(result),
      advice: verdictAdvice(result.verdict, isTied(result), tieCount(result))
    };
  }

  return {
    tool: "dns-ecs",
    version: 1,
    generated: new Date().toISOString(),
    resolvers: opts.resolvers.map((r) => r.name),
    subnets: opts.subnets,
    thresholds: { consensusShare: CONSENSUS_SHARE, minVoters: MIN_VOTERS },
    summary,
    names
  };
}

// ---------------------------------------------------------------- selftest

// Пакеты ниже — РЕАЛЬНЫЕ ответы Cloudflare DoH (POST, /dns-query), снятые один
// раз и записанные как есть. Специально не собираются кодом, который проверяем:
// иначе тест доказывал бы, что парсер согласен сам с собой.
const FIXTURES = {
  // example.org, A, две записи, имя во второй записи сжато указателем c00c.
  // 172.66.157.237, 104.20.26.136
  exampleOrg:
    "123481800001000200000000076578616d706c65036f72670000010001" +
    "c00c000100010000004f0004ac429ded" +
    "c00c000100010000004f000468141a88",

  // www.github.com: CNAME (c010 -> github.com) и A для github.com.
  // 4.225.189.240
  githubCname:
    "123481800001000200000000037777770667697468756203636f6d0000010001" +
    "c00c0005000100000dd60002c010" +
    "c0100001000100000002000404e1bdf0",

  // www.microsoft.com: цепочка из двух CNAME до Akamai и A-запись.
  // www.microsoft.com -> www.microsoft.com-c-3.edgekey.net -> e13678.dscb.akamaiedge.net
  // 23.12.158.97
  microsoftChain:
    "12348180000100030000000003777777096d6963726f736f667403636f6d0000010001" +
    "c00c0005000100000ded0023" +
    "03777777096d6963726f736f667407636f6d2d632d3307656467656b6579036e657400" +
    "c02f00050001000003610019" +
    "0665313336373804647363620a616b616d616965646765c04d" +
    "c05e00010001000000050004170c9e61",

  // t.me: одна A-запись. 149.154.167.99
  tme:
    "1234818000010001000000000174026d650000010001" +
    "c00c00010001000000110004959aa763",

  // Несуществующее имя: NXDOMAIN, ответов 0, в authority одна SOA.
  nxdomain:
    "123481830001000000010000" +
    "1d746869732d6e616d652d646f65732d6e6f742d65786973742d7a7a7a39" +
    "076578616d706c650000010001" +
    "000006000100015180004001610c726f6f742d73657276657273036e657400" +
    "056e73746c640c766572697369676e2d67727303636f6d00" +
    "78c407e8000007080000038400093a8000015180",

  // Синтетический пакет (не из сети): имя ответа — указатель на самого себя.
  // Так выглядит битый/враждебный ответ; парсер обязан сказать «петля»,
  // а не зависнуть. Проверяется именно защита, а не данные.
  pointerLoop:
    "000081800001000100000000" +
    "036162630000010001" +
    "c0150001000100000000000401020304",

  // Синтетический пакет (не из сети): A-запись пришла для ДРУГОГО имени и без
  // CNAME. Так бывает у резолверов, которые «дотягивают» ответ сами. Парсер
  // обязан взять адрес (иначе потеряет рабочий ответ), но пометить fallback,
  // чтобы отчёт не выдал догадку за точный факт.
  strayAddress:
    "000081800001000100000000" +
    "0161076578616d706c650000010001" +     // вопрос: a.example A IN
    "0162076578616d706c650000010001" +     // ответ: b.example A IN
    "0000003c000401020304"                 // TTL 60, A 1.2.3.4
};

function runSelftest() {
  let passed = 0;
  const failures = [];

  function check(title, fn) {
    try {
      fn();
      passed++;
      console.log("[ok]   " + title);
    } catch (e) {
      failures.push(title + ": " + e.message);
      console.log("[FAIL] " + title + " — " + e.message);
    }
  }

  function assert(condition, message) {
    if (!condition) throw new Error(message);
  }

  function assertEqual(actual, expected, message) {
    const a = JSON.stringify(actual);
    const b = JSON.stringify(expected);
    if (a !== b) throw new Error((message || "не совпало") + ": получили " + a + ", ждали " + b);
  }

  console.log("=== dns-ecs selftest (без сети) ===\n");

  check("разбор: example.org — две A-записи, сжатое имя (c00c)", () => {
    const p = parseDnsPacket(Buffer.from(FIXTURES.exampleOrg, "hex"));
    assertEqual(p.rcode, 0, "rcode");
    assertEqual(p.ips, ["172.66.157.237", "104.20.26.136"], "адреса");
    assertEqual(p.chain, ["example.org"], "цепочка без CNAME");
  });

  check("разбор: CNAME www.github.com -> github.com + A", () => {
    const p = parseDnsPacket(Buffer.from(FIXTURES.githubCname, "hex"));
    assertEqual(p.chain, ["www.github.com", "github.com"], "цепочка");
    assertEqual(p.ips, ["4.225.189.240"], "адрес");
  });

  check("разбор: цепочка из двух CNAME (www.microsoft.com -> edgekey -> akamai)", () => {
    const p = parseDnsPacket(Buffer.from(FIXTURES.microsoftChain, "hex"));
    assertEqual(p.chain, [
      "www.microsoft.com",
      "www.microsoft.com-c-3.edgekey.net",
      "e13678.dscb.akamaiedge.net"
    ], "цепочка");
    assertEqual(p.ips, ["23.12.158.97"], "адрес");
  });

  check("разбор: t.me — одна A-запись", () => {
    const p = parseDnsPacket(Buffer.from(FIXTURES.tme, "hex"));
    assertEqual(p.ips, ["149.154.167.99"], "адрес");
    assertEqual(p.answers.length, 1, "записей в ответе");
  });

  check("разбор: NXDOMAIN — rcode 3, адресов 0, без падения", () => {
    const p = parseDnsPacket(Buffer.from(FIXTURES.nxdomain, "hex"));
    assertEqual(p.rcode, 3, "rcode");
    assertEqual(p.ips, [], "адреса");
    assertEqual(judge(p.ips, voteCounts([]), 0), "none", "вердикт");
  });

  check("разбор: указатель-петля -> внятная ошибка, а не зависание", () => {
    let message = "";
    try {
      parseDnsPacket(Buffer.from(FIXTURES.pointerLoop, "hex"));
    } catch (e) {
      message = e.message;
    }
    assert(message.includes("петля"), "ждали ошибку про петлю, получили: " + (message || "нет ошибки"));
  });

  check("разбор: A для чужого имени без CNAME -> адрес берём, но помечаем fallback", () => {
    const p = parseDnsPacket(Buffer.from(FIXTURES.strayAddress, "hex"));
    assertEqual(p.ips, ["1.2.3.4"], "адрес");
    assertEqual(p.fallback, true, "флаг fallback");
    assertEqual(p.chain, ["a.example"], "цепочка без CNAME");
  });

  check("разбор: пустой буфер -> понятная ошибка", () => {
    let message = "";
    try {
      parseDnsPacket(Buffer.alloc(0));
    } catch (e) {
      message = e.message;
    }
    assert(message.length > 0, "ждали ошибку, получили разбор пустоты");
  });

  check("сборка запроса: ECS 8.8.8.0/24 совпадает с эталонными байтами", () => {
    // Байты расписаны руками по RFC 1035 / RFC 7871, а не сняты с нашего же
    // buildQuery: заголовок, вопрос t.me/A/IN, затем OPT с опцией 8.
    const expected = [
      "000001000001000000000001", // ID 0, RD, 1 вопрос, 1 доп. запись
      "0174026d65", "00",          // t.me.
      "0001", "0001",              // A, IN
      "00", "0029", "1000", "00000000", "000b", // OPT: root, 41, 4096, ttl, rdlen 11
      "0008", "0007",              // ECS, длина 7
      "0001", "18", "00", "080808" // family 1, /24, scope 0, адрес 8.8.8.0
    ].join("");
    const actual = buildQuery("t.me", "8.8.8.0/24").toString("hex");
    assertEqual(actual, expected, "байты запроса");
  });

  check("сборка запроса: без ECS нет OPT-записи", () => {
    const hex = buildQuery("t.me", null).toString("hex");
    assert(hex.endsWith("00010001"), "запрос должен кончаться вопросом, а не OPT");
    assert(!hex.includes("0029"), "в запросе без ECS не должно быть OPT");
  });

  check("voteCounts: 3 голоса, один адрес дважды -> 2 и 1", () => {
    const counts = voteCounts(["1.1.1.1", "2.2.2.2", "1.1.1.1"]);
    assertEqual(Array.from(counts.entries()).sort(), [["1.1.1.1", 2], ["2.2.2.2", 1]], "счётчики");
  });

  check("voteCounts: страна, вернувшая адрес дважды, голосует один раз", () => {
    const counts = voteCounts([["1.1.1.1", "1.1.1.1"], ["1.1.1.1"], []]);
    assertEqual(Array.from(counts.entries()), [["1.1.1.1", 2]], "счётчики");
  });

  check("judge: 19/19 одинаковых -> stable", () => {
    assertEqual(judge(["149.154.167.99"], new Map([["149.154.167.99", 19]]), 19), "stable");
  });

  check("judge: 7/19 и разброс -> geodns", () => {
    const voters = [];
    for (let i = 0; i < 7; i++) voters.push(["9.9.9.9"]);
    for (let i = 0; i < 12; i++) voters.push(["10.0.0." + (i + 1)]);
    const votes = voteCounts(voters);
    assertEqual(judge([], votes, 19), "geodns");
  });

  check("judge: один адрес всего -> single", () => {
    assertEqual(judge(["1.2.3.4"], new Map([["1.2.3.4", 1]]), 1), "single");
  });

  check("judge: пусто -> none", () => {
    assertEqual(judge([], new Map(), 0), "none");
  });

  check("judge: один адрес без согласия (1 из 19) -> single, а не stable", () => {
    assertEqual(judge([], new Map([["1.2.3.4", 1]]), 19), "single");
  });

  check("judge: 18 из 19 за один адрес -> stable", () => {
    const votes = new Map([["5.6.7.8", 18], ["9.9.9.9", 1]]);
    assertEqual(judge(["5.6.7.8"], votes, 19), "stable");
  });

  check("judge: 15 из 18 за один адрес -> geodns (как у Akamai)", () => {
    // Ровно тот случай, ради которого порог 0.9: у www.amazon.com 3 страны
    // видят другой край, и «стабильный адрес» здесь — обещание, которого нет.
    const votes = new Map([["5.6.7.8", 15], ["9.9.9.9", 3]]);
    assertEqual(judge(["5.6.7.8"], votes, 18), "geodns");
  });

  console.log("");
  console.log(failures.length === 0
    ? "SELFTEST: ok (" + passed + " проверок)"
    : "SELFTEST: провалено " + failures.length + " из " + (passed + failures.length));

  return failures.length === 0 ? 0 : 1;
}

// ---------------------------------------------------------------- probe

async function runProbe(opts) {
  console.log("=== проверка DoH (RFC 8484, POST) ===\n");

  let okCount = 0;

  for (const resolver of opts.resolvers) {
    const body = buildQuery("example.org", null);
    const res = await dohPost(resolver.url, body, opts.timeout);

    if (res.ok) {
      okCount++;
      console.log("[ok]   " + resolver.name + ": HTTP 200, " + res.bytes + " байт, " +
                  "example.org -> " + (res.parsed.ips.join(", ") || "адресов нет") +
                  " (" + rcodeName(res.parsed.rcode) + ")");
    } else {
      console.log("[FAIL] " + resolver.name + ": " + res.error);
    }
  }

  console.log("");
  console.log(okCount === 0
    ? "DoH не работает — живой замер будет пустым, и это не поломка инструмента"
    : "DoH отвечает: " + okCount + " из " + opts.resolvers.length);

  return okCount > 0 ? 0 : 2;
}

// ---------------------------------------------------------------- CLI

function usage() {
  console.log("использование:");
  console.log("  node tools/dns-ecs.js <файл | имена...> [--json файл] [--verbose]");
  console.log("  node tools/dns-ecs.js --selftest");
  console.log("  node tools/dns-ecs.js --probe");
  console.log("");
  console.log("флаги:");
  console.log("  --json <файл>     куда писать JSON (по умолчанию — временный каталог)");
  console.log("  --no-json         не писать JSON");
  console.log("  --verbose, -v     показать ответ каждой подсети");
  console.log("  --timeout <мс>    таймаут одного запроса (6000)");
  console.log("  --retries <n>     повторов при сетевой ошибке (1)");
  console.log("  --concurrency <n> одновременных запросов (10)");
  console.log("  --resolvers <a,b> cf|google (по умолчанию оба)");
  console.log("  --limit <n>       проверить не больше N имён");
}

function parseResolvers(value) {
  const list = String(value || "").split(",").map((s) => s.trim().toLowerCase()).filter(Boolean);
  const out = [];

  for (const item of list) {
    const key = item === "cf" ? "cloudflare" : item === "gg" ? "google" : item;
    if (!RESOLVERS[key]) throw new Error("неизвестный резолвер: " + item + " (есть cf, google)");
    if (!out.includes(RESOLVERS[key])) out.push(RESOLVERS[key]);
  }

  if (out.length === 0) throw new Error("пустой список резолверов");
  return out;
}

function isDomainName(name) {
  if (!name || name.length > 253) return false;
  if (/\s/.test(name)) return false;
  const labels = name.split(".");
  if (labels.length < 2) return false;
  return labels.every((l) => l.length > 0 && l.length <= 63 && /^[A-Za-z0-9_-]+$/.test(l));
}

async function main() {
  const argv = process.argv.slice(2);
  const opts = {
    selftest: false,
    probe: false,
    verbose: false,
    // По умолчанию JSON пишется во временный каталог: инструмент не должен
    // оставлять мусор в репозитории, а `git add -A` не должен его затянуть.
    json: "auto",
    timeout: 6000,
    retries: 1,
    concurrency: 10,
    resolvers: [RESOLVERS.cloudflare, RESOLVERS.google],
    subnets: SUBNETS,
    limit: 0
  };
  const positional = [];

  function number(value, fallback) {
    const n = parseInt(value, 10);
    return Number.isFinite(n) && n >= 0 ? n : fallback;
  }

  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];

    if (arg === "--selftest") opts.selftest = true;
    else if (arg === "--probe") opts.probe = true;
    else if (arg === "--verbose" || arg === "-v") opts.verbose = true;
    else if (arg === "--no-json") opts.json = null;
    else if (arg === "--json") {
      const value = argv[++i];
      if (!value) {
        console.error("--json требует имя файла");
        return 2;
      }
      opts.json = value;
    } else if (arg === "--timeout") opts.timeout = number(argv[++i], opts.timeout);
    else if (arg === "--retries") opts.retries = number(argv[++i], opts.retries);
    else if (arg === "--concurrency") opts.concurrency = Math.max(1, number(argv[++i], opts.concurrency));
    else if (arg === "--limit") opts.limit = number(argv[++i], 0);
    else if (arg === "--resolvers") opts.resolvers = parseResolvers(argv[++i]);
    else if (arg === "--help" || arg === "-h") {
      usage();
      return 0;
    } else if (arg.startsWith("--")) {
      console.error("неизвестный флаг: " + arg);
      usage();
      return 2;
    } else {
      positional.push(arg);
    }
  }

  if (opts.selftest) return runSelftest();
  if (opts.probe) return runProbe(opts);

  // Вход: файл(ы) с именами по строке и/или имена в аргументах.
  const names = [];
  for (const item of positional) {
    let isFile = false;
    try {
      isFile = fs.existsSync(item) && fs.statSync(item).isFile();
    } catch (e) {
      isFile = false;
    }

    if (isFile) {
      for (const line of fs.readFileSync(item, "utf8").split(/\r?\n/)) {
        const value = line.trim();
        if (!value || value.startsWith("#")) continue;
        names.push(value.replace(/\.$/, "").toLowerCase());
      }
    } else {
      names.push(item.replace(/\.$/, "").toLowerCase());
    }
  }

  const uniqueNames = unique(names);
  const bad = uniqueNames.filter((n) => !isDomainName(n));

  if (bad.length > 0) {
    console.error("это не похоже на имена доменов: " + bad.slice(0, 5).join(", "));
    return 2;
  }

  if (uniqueNames.length === 0) {
    console.error("нечего проверять: укажите файл с именами или имена в аргументах");
    usage();
    return 2;
  }

  const targets = opts.limit > 0 ? uniqueNames.slice(0, opts.limit) : uniqueNames;

  console.log("=== dns-ecs: согласие голосов по EDNS Client Subnet ===");
  console.log("имён: " + targets.length + " | подсетей: " + opts.subnets.length +
              " | резолверы: " + opts.resolvers.map((r) => r.name).join("+") +
              " | таймаут: " + opts.timeout + " мс");
  console.log("");

  const started = Date.now();
  const results = [];

  for (const name of targets) {
    const result = await probeName(name, opts);
    results.push(result);
    console.log(formatReport(name, result, opts));
    console.log("");
  }

  const summary = { stable: 0, geodns: 0, single: 0, none: 0 };
  for (const result of results) summary[result.verdict]++;

  console.log("итог: " + results.length + " имён — stable " + summary.stable +
              ", geodns " + summary.geodns + ", single " + summary.single +
              ", none " + summary.none + "  (" + ((Date.now() - started) / 1000).toFixed(1) + " с)");
  console.log("в hosts стоит ставить stable; single — только если другого варианта нет");

  const allFailed = results.length > 0 && results.every((r) => r.failed === r.requests);
  if (allFailed) {
    console.log("");
    console.log("ВНИМАНИЕ: ни один запрос не удался — это недействительный замер, а не");
    console.log("отсутствие адресов. Проверьте DoH: node tools/dns-ecs.js --probe");
  } else if (summary.stable + summary.single === 0) {
    console.log("");
    console.log("ни одного адреса не получено: возможно, сеть недоступна или имена не резолвятся.");
    console.log("проверьте DoH отдельно: node tools/dns-ecs.js --probe");
  }

  if (opts.json) {
    const target = opts.json === "auto"
      ? path.join(os.tmpdir(), "dns-ecs-" + Date.now() + ".json")
      : path.resolve(opts.json);
    fs.writeFileSync(target, JSON.stringify(buildJson(results, opts), null, 2) + "\n", "utf8");
    console.log("JSON: " + target);
  }

  return allFailed ? 2 : 0;
}

if (require.main === module) {
  main().then((code) => {
    process.exitCode = code;
  }).catch((e) => {
    console.error("ошибка: " + (e && e.message ? e.message : e));
    process.exitCode = 1;
  });
}

module.exports = {
  buildQuery,
  encodeEcs,
  parseDnsPacket,
  readName,
  resolveChain,
  voteCounts,
  judge,
  CONSENSUS_SHARE,
  MIN_VOTERS
};
