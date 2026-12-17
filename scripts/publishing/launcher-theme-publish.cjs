#!/usr/bin/env node
// 发布官方主题包（.vitheme）到 Cloudflare R2，并更新 theme-packs/themes.json 目录。
// 用法：
//   node launcher-theme-publish.cjs <spec.json> [--dry-run] [--public-origin <url>]
//   node launcher-theme-publish.cjs <spec.json> --dry-run
//
// spec.json（单个对象或 { "packs": [...] } 都收）：
//   {
//     "packs": [
//       {
//         "file": "C:/packs/vi-classic.vitheme",   // 本机 .vitheme（ZIP）
//         "id": "vi-classic",                      // 小写 slug，必须与包内 theme.json 的 id 一致
//         "version": "20261203_1",                 // 发布版本，同 id 换版本 = 客户端显示「有更新」
//         "displayName": "GTA VI",
//         "gameVariant": "vi",                     // iv / v / v-legacy / v-new / ol / vi
//         "description": { "zh-CN": "…", "en": "…" },
//         "previewImage": "C:/packs/preview.webp"  // 可选
//       }
//     ]
//   }
//
// 顺序不能换（目录永远最后改）：
//   1. 本地实测 sizeBytes / sha256 / md5，spec 与实测不一致直接失败；
//   2. SigV4 签名 PUT 到 R2（对象键 theme-packs/<id>/<version>/<file>.vitheme）；
//   3. 公开地址 HEAD 核对 Content-Length 与 ETag(md5)，再 Range GET 头 64 字节比对内容；
//   4. 回读 themes.json → 同 id 替换 / 新 id 插入 / 按 displayName 排序 → PUT → 回读校验。
// 任何一步失败：删除本次上传的对象，并把 themes.json 恢复成上传前的原文。
// 凭证只从环境变量读，仓库里不出现任何账号或密钥：
//   LAUNCHER_R2_ACCOUNT_ID / LAUNCHER_R2_ACCESS_KEY_ID / LAUNCHER_R2_SECRET_ACCESS_KEY / LAUNCHER_R2_BUCKET
'use strict';

const crypto = require('node:crypto');
const fs = require('node:fs');
const https = require('node:https');
const path = require('node:path');

const PUBLIC_ORIGIN = 'https://dl.ramirinko.top';
const DEFAULT_BUCKET = 'launcher-assets';
const CATALOG_KEY = 'theme-packs/themes.json';
const SCHEMA_VERSION = 1;
const MAX_PACK_BYTES = 256 * 1024 * 1024;
const MAX_CATALOG_BYTES = 1024 * 1024;
const UPLOAD_TIMEOUT_MS = 30 * 60 * 1000;
const READ_TIMEOUT_MS = 60 * 1000;
const VERIFY_PREFIX_BYTES = 64;
const VARIANTS = new Set(['iv', 'v', 'v-legacy', 'v-new', 'ol', 'vi', 'minecraft']);
const ID_PATTERN = /^[a-z0-9]+(?:-[a-z0-9]+)*$/;
const VERSION_PATTERN = /^[0-9A-Za-z][0-9A-Za-z._-]{0,63}$/;
const PREVIEW_EXTENSIONS = new Set(['.webp', '.png', '.jpg', '.jpeg']);

const USAGE = [
  'node launcher-theme-publish.cjs <spec.json> [--dry-run] [--public-origin <url>]',
  '',
  '环境变量：LAUNCHER_R2_ACCOUNT_ID / LAUNCHER_R2_ACCESS_KEY_ID /',
  '          LAUNCHER_R2_SECRET_ACCESS_KEY / LAUNCHER_R2_BUCKET',
].join('\n');

function parseArgs(argv) {
  const options = { specPath: '', dryRun: false, publicOrigin: '', help: false };
  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    if (arg === '--dry-run') options.dryRun = true;
    else if (arg === '--public-origin') options.publicOrigin = String(argv[++index] || '');
    else if (arg === '--help' || arg === '-h') options.help = true;
    else if (arg.startsWith('-')) throw new Error(`未知参数：${arg}`);
    else if (!options.specPath) options.specPath = arg;
    else throw new Error(`多余的参数：${arg}（spec 只收一个）`);
  }
  return options;
}

// ---- HTTP（只走 node:https，不引依赖） -------------------------------------

function request(url, { method = 'GET', headers = {}, body = null, timeout = READ_TIMEOUT_MS, redirects = 0 } = {}) {
  return new Promise((resolve, reject) => {
    const target = new URL(url);
    if (target.protocol !== 'https:') {
      reject(new Error(`只支持 https：${url}`));
      return;
    }

    const requestOptions = {
      protocol: target.protocol,
      hostname: target.hostname,
      path: `${target.pathname}${target.search}`,
      method,
      headers,
    };
    if (target.port) requestOptions.port = Number(target.port);

    const req = https.request(requestOptions, (res) => {
      const location = res.headers.location;
      if (location && redirects < 5 && (method === 'GET' || method === 'HEAD')) {
        res.resume();
        request(new URL(location, target).href, { method, headers, timeout, redirects: redirects + 1 }).then(resolve, reject);
        return;
      }
      resolve(res);
    });
    req.setTimeout(timeout, () => req.destroy(new Error(`${method} ${url} 超时（${Math.round(timeout / 1000)}s）`)));
    req.on('error', reject);
    if (body && typeof body.pipe === 'function') {
      body.on('error', (error) => req.destroy(error));
      body.pipe(req);
    } else {
      if (body) req.write(body);
      req.end();
    }
  });
}

function readText(response, maxBytes = MAX_CATALOG_BYTES) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let size = 0;
    response.on('data', (chunk) => {
      size += chunk.length;
      if (size > maxBytes) {
        response.destroy();
        reject(new Error(`响应超过 ${maxBytes} 字节`));
        return;
      }
      chunks.push(chunk);
    });
    response.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
    response.on('error', reject);
  });
}

function readBuffer(response, maxBytes = MAX_CATALOG_BYTES) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let size = 0;
    response.on('data', (chunk) => {
      size += chunk.length;
      if (size > maxBytes) {
        response.destroy();
        reject(new Error(`响应超过 ${maxBytes} 字节`));
        return;
      }
      chunks.push(chunk);
    });
    response.on('end', () => resolve(Buffer.concat(chunks)));
    response.on('error', reject);
  });
}

function readJson(file) {
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

async function readResponseText(response, label) {
  const text = await readText(response);
  return { status: response.statusCode, text, label };
}

function publicUrlFor(publicOrigin, key) {
  return `${publicOrigin.replace(/\/+$/, '')}/${key.split('/').map(encodeURIComponent).join('/')}`;
}

async function headPublic(url) {
  const response = await request(url, { method: 'HEAD', timeout: READ_TIMEOUT_MS });
  response.resume();
  const rawLength = response.headers['content-length'];
  const length = rawLength === undefined ? NaN : Number(rawLength);
  const etag = typeof response.headers.etag === 'string' ? response.headers.etag.replace(/"/g, '').toLowerCase() : '';
  return { status: response.statusCode, contentLength: Number.isFinite(length) ? length : null, etag };
}

async function fetchText(url) {
  const response = await request(url, { method: 'GET', timeout: READ_TIMEOUT_MS });
  if (response.statusCode === 404) {
    response.resume();
    return null;
  }
  if (response.statusCode !== 200) {
    const { text } = await readResponseText(response, url);
    throw new Error(`GET ${url} 失败：HTTP ${response.statusCode} ${text.slice(0, 200)}`);
  }
  return readText(response);
}

// 只读文件开头几十字节做内容比对，别把 90 MB 的主题包整个读进内存。
function readPrefix(file, length) {
  const buffer = Buffer.alloc(length);
  const descriptor = fs.openSync(file, 'r');
  try {
    const read = fs.readSync(descriptor, buffer, 0, length, 0);
    return buffer.subarray(0, read);
  } finally {
    fs.closeSync(descriptor);
  }
}

// ---- 哈希 -----------------------------------------------------------------

function sha256Hex(data) {
  return crypto.createHash('sha256').update(data).digest('hex');
}

// 一遍读完，sha256 和 md5 一起算（R2 的 etag 就是单段 PUT 的 MD5）。
function hashFile(file) {
  const sha256 = crypto.createHash('sha256');
  const md5 = crypto.createHash('md5');
  return new Promise((resolve, reject) => {
    const stream = fs.createReadStream(file);
    stream.on('data', (chunk) => { sha256.update(chunk); md5.update(chunk); });
    stream.on('error', reject);
    stream.on('end', () => resolve({ sha256: sha256.digest('hex'), md5: md5.digest('hex') }));
  });
}

// ---- R2 / S3 SigV4 -------------------------------------------------------

function encodeSegment(segment) {
  return encodeURIComponent(segment).replace(/[!'()*]/g, (character) =>
    `%${character.charCodeAt(0).toString(16).toUpperCase()}`);
}

function hmac(key, value, encoding) {
  const digest = crypto.createHmac('sha256', key).update(value, 'utf8');
  return encoding ? digest.digest(encoding) : digest.digest();
}

function signRequest({ method, host, objectPath, payloadHash, credentials, contentType, cacheControl }) {
  const now = new Date();
  const amzDate = now.toISOString().replace(/[:-]|\.\d{3}/g, '');
  const dateStamp = amzDate.slice(0, 8);

  const headers = {
    host,
    'x-amz-content-sha256': payloadHash,
    'x-amz-date': amzDate,
  };
  if (contentType) headers['content-type'] = contentType;
  if (cacheControl) headers['cache-control'] = cacheControl;

  const names = Object.keys(headers).map((name) => name.toLowerCase()).sort();
  const canonicalHeaders = names.map((name) => `${name}:${String(headers[name]).trim()}\n`).join('');
  const signedHeaders = names.join(';');
  const canonicalRequest = [method, objectPath, '', canonicalHeaders, signedHeaders, payloadHash].join('\n');

  const scope = `${dateStamp}/auto/s3/aws4_request`;
  const stringToSign = ['AWS4-HMAC-SHA256', amzDate, scope, sha256Hex(canonicalRequest)].join('\n');
  const signingKey = hmac(hmac(hmac(hmac(`AWS4${credentials.secretAccessKey}`, dateStamp), 'auto'), 's3'), 'aws4_request');
  const signature = hmac(signingKey, stringToSign, 'hex');

  return Object.assign(headers, {
    authorization: `AWS4-HMAC-SHA256 Credential=${credentials.accessKeyId}/${scope}, ` +
      `SignedHeaders=${signedHeaders}, Signature=${signature}`,
  });
}

function bucketPath(bucket, key) {
  return `/${[bucket, ...key.split('/')].map(encodeSegment).join('/')}`;
}

function endpointHost(accountId) {
  return `${accountId}.r2.cloudflarestorage.com`;
}

// PUT 一个已算好哈希的本地文件；调用方负责传入实测 sizeBytes（Content-Length 必须显式给，
// 否则 Node 会走 chunked，R2 对分块上传有额外要求）。
async function uploadFile({ file, key, sizeBytes, sha256, credentials, bucket, accountId, contentType, cacheControl }) {
  const host = endpointHost(accountId);
  const objectPath = bucketPath(bucket, key);
  const headers = signRequest({
    method: 'PUT',
    host,
    objectPath,
    payloadHash: sha256,
    credentials,
    contentType,
    cacheControl,
  });
  headers['content-length'] = String(sizeBytes);

  const response = await request(`https://${host}${objectPath}`, {
    method: 'PUT',
    headers,
    body: fs.createReadStream(file),
    timeout: UPLOAD_TIMEOUT_MS,
  });
  const text = await readText(response, 64 * 1024);
  if (response.statusCode !== 200) {
    throw new Error(`R2 上传失败 ${key}：HTTP ${response.statusCode} ${text.slice(0, 400)}`);
  }
  const etag = typeof response.headers.etag === 'string' ? response.headers.etag.replace(/"/g, '').toLowerCase() : '';
  return { key, etag };
}

async function uploadBuffer({ buffer, key, credentials, bucket, accountId, contentType, cacheControl }) {
  const host = endpointHost(accountId);
  const objectPath = bucketPath(bucket, key);
  const payloadHash = sha256Hex(buffer);
  const headers = signRequest({
    method: 'PUT',
    host,
    objectPath,
    payloadHash,
    credentials,
    contentType,
    cacheControl,
  });
  headers['content-length'] = String(buffer.length);

  const response = await request(`https://${host}${objectPath}`, {
    method: 'PUT',
    headers,
    body: buffer,
    timeout: UPLOAD_TIMEOUT_MS,
  });
  const text = await readText(response, 64 * 1024);
  if (response.statusCode !== 200) {
    throw new Error(`R2 上传失败 ${key}：HTTP ${response.statusCode} ${text.slice(0, 400)}`);
  }
  const etag = typeof response.headers.etag === 'string' ? response.headers.etag.replace(/"/g, '').toLowerCase() : '';
  return { key, etag, payloadHash };
}

// 回滚用：删对象失败只记一行，不能盖住真正的错误。
async function deleteObject({ key, credentials, bucket, accountId }) {
  const host = endpointHost(accountId);
  const objectPath = bucketPath(bucket, key);
  const headers = signRequest({
    method: 'DELETE',
    host,
    objectPath,
    payloadHash: sha256Hex(Buffer.alloc(0)),
    credentials,
  });

  const response = await request(`https://${host}${objectPath}`, {
    method: 'DELETE',
    headers,
    timeout: READ_TIMEOUT_MS,
  });
  const text = await readText(response, 16 * 1024);
  if (response.statusCode !== 204 && response.statusCode !== 200) {
    throw new Error(`HTTP ${response.statusCode} ${text.slice(0, 300)}`);
  }
}

// ---- spec 校验（与客户端同一套规则） -------------------------------------

function requireString(value, field, maxLength) {
  if (typeof value !== 'string' || !value.trim()) throw new Error(`spec 缺少 ${field}`);
  const text = value.trim();
  if (text.length > maxLength) throw new Error(`spec.${field} 超过 ${maxLength} 个字符`);
  if (/[\u0000-\u001f\u007f]/.test(text)) throw new Error(`spec.${field} 含控制字符`);
  return text;
}

function normalizePack(raw, index) {
  if (!raw || typeof raw !== 'object') throw new Error(`第 ${index + 1} 个 pack 不是对象`);

  const id = requireString(raw.id, `packs[${index}].id`, 64);
  if (!ID_PATTERN.test(id)) throw new Error(`spec.id 必须是小写 ASCII slug：${id}`);

  const version = requireString(raw.version, `packs[${index}].version`, 64);
  if (!VERSION_PATTERN.test(version) || version === '.' || version === '..') {
    throw new Error(`spec.version 只能包含字母数字 . _ -：${version}`);
  }

  const displayName = requireString(raw.displayName, `packs[${index}].displayName`, 128);
  const gameVariant = requireString(raw.gameVariant, `packs[${index}].gameVariant`, 16);
  if (!VARIANTS.has(gameVariant)) {
    throw new Error(`spec.gameVariant 只能是 ${[...VARIANTS].join(' / ')}：${gameVariant}`);
  }

  const file = path.resolve(requireString(raw.file, `packs[${index}].file`, 4096));
  if (path.extname(file).toLowerCase() !== '.vitheme') throw new Error(`spec.file 必须是 .vitheme：${file}`);

  const description = {};
  if (raw.description !== undefined) {
    if (!raw.description || typeof raw.description !== 'object' || Array.isArray(raw.description)) {
      throw new Error(`spec.description 必须是 { 语言: 文本 } 对象`);
    }
    for (const [language, text] of Object.entries(raw.description)) {
      if (!language.trim() || language.length > 16) throw new Error(`spec.description 的语言键不合法：${language}`);
      if (typeof text !== 'string' || !text.trim() || text.length > 512) {
        throw new Error(`spec.description.${language} 必须是非空字符串（≤512）`);
      }
      description[language] = text.trim();
    }
  }

  const preview = raw.previewImage
    ? path.resolve(requireString(raw.previewImage, `packs[${index}].previewImage`, 4096))
    : '';
  if (preview && !PREVIEW_EXTENSIONS.has(path.extname(preview).toLowerCase())) {
    throw new Error(`spec.previewImage 只能是 webp / png / jpg：${preview}`);
  }

  const minLauncherVersion = raw.minLauncherVersion === undefined ? '' :
    requireString(raw.minLauncherVersion, 'minLauncherVersion', 32).replace(/^v/i, '');
  if (minLauncherVersion && (!/^\d+(?:\.\d+){1,3}$/.test(minLauncherVersion) ||
      minLauncherVersion.split('.').some(part => Number(part) > 2147483647))) {
    throw new Error('Invalid minLauncherVersion');
  }
  return { id, version, displayName, gameVariant, file, preview, description, minLauncherVersion };
}

function normalizeSpec(spec) {
  const list = Array.isArray(spec) ? spec : Array.isArray(spec.packs) ? spec.packs : [spec];
  if (list.length === 0) throw new Error('spec 里没有任何主题包');
  const packs = list.map(normalizePack);
  const seen = new Set();
  for (const pack of packs) {
    if (seen.has(pack.id)) throw new Error(`spec 里 id 重复：${pack.id}`);
    seen.add(pack.id);
  }
  return packs;
}

function requireEnv() {
  const missing = [];
  const accountId = String(process.env.LAUNCHER_R2_ACCOUNT_ID || '').trim();
  const accessKeyId = String(process.env.LAUNCHER_R2_ACCESS_KEY_ID || '').trim();
  const secretAccessKey = String(process.env.LAUNCHER_R2_SECRET_ACCESS_KEY || '').trim();
  const bucket = String(process.env.LAUNCHER_R2_BUCKET || DEFAULT_BUCKET).trim() || DEFAULT_BUCKET;
  if (!accountId) missing.push('LAUNCHER_R2_ACCOUNT_ID');
  if (!accessKeyId) missing.push('LAUNCHER_R2_ACCESS_KEY_ID');
  if (!secretAccessKey) missing.push('LAUNCHER_R2_SECRET_ACCESS_KEY');
  if (missing.length) throw new Error(`缺少环境变量：${missing.join(', ')}`);
  return { accountId, accessKeyId, secretAccessKey, bucket };
}

// ---- 本地体检 -------------------------------------------------------------

async function inspectPack(pack, publicOrigin) {
  let stat;
  try {
    stat = fs.statSync(pack.file);
  } catch {
    throw new Error(`本地主题包不存在：${pack.file}`);
  }
  if (!stat.isFile()) throw new Error(`本地主题包不是文件：${pack.file}`);
  if (stat.size <= 0) throw new Error(`本地主题包是空文件：${pack.file}`);
  if (stat.size > MAX_PACK_BYTES) {
    throw new Error(`主题包 ${stat.size} 字节，超过客户端 256 MB 上限：${pack.file}`);
  }

  const hash = await hashFile(pack.file);
  const fileName = path.basename(pack.file);
  const key = `${pack.id}/${pack.version}/${fileName}`;
  const objectKey = `theme-packs/${key}`;
  const entry = {
    id: pack.id,
    displayName: pack.displayName,
    gameVariant: pack.gameVariant,
    version: pack.version,
    sizeBytes: stat.size,
    sha256: hash.sha256,
    url: objectKey,
  };

  let preview = null;
  if (pack.preview) {
    let previewStat;
    try {
      previewStat = fs.statSync(pack.preview);
    } catch {
      throw new Error(`预览图不存在：${pack.preview}`);
    }
    if (!previewStat.isFile() || previewStat.size <= 0) throw new Error(`预览图不是有效文件：${pack.preview}`);
    if (previewStat.size > 2 * 1024 * 1024) throw new Error(`预览图超过 2 MB：${pack.preview}`);
    const previewKey = `theme-packs/${pack.id}/preview${path.extname(pack.preview).toLowerCase()}`;
    preview = {
      file: pack.preview,
      key: previewKey,
      sizeBytes: previewStat.size,
      sha256: (await hashFile(pack.preview)).sha256,
      url: publicUrlFor(publicOrigin, previewKey),
    };
    entry.previewImage = previewKey;
  }

  if (Object.keys(pack.description).length) entry.description = pack.description;
  if (pack.minLauncherVersion) entry.minLauncherVersion = pack.minLauncherVersion;

  return {
    entry,
    file: pack.file,
    key: objectKey,
    sizeBytes: stat.size,
    sha256: hash.sha256,
    md5: hash.md5,
    url: publicUrlFor(publicOrigin, objectKey),
    preview,
  };
}

function contentTypeFor(file) {
  const extension = path.extname(file).toLowerCase();
  switch (extension) {
    case '.webp': return 'image/webp';
    case '.png': return 'image/png';
    case '.jpg':
    case '.jpeg': return 'image/jpeg';
    default: return 'application/octet-stream';
  }
}

// ---- 目录 -----------------------------------------------------------------

function parseCatalogDocument(text, source) {
  let document;
  try {
    document = JSON.parse(text);
  } catch {
    throw new Error(`${source} 不是有效 JSON，拒绝覆盖（请先人工检查）`);
  }
  if (!document || typeof document !== 'object' || !Array.isArray(document.packs)) {
    throw new Error(`${source} 没有 packs 数组，拒绝覆盖（请先人工检查）`);
  }
  return document;
}

function comparePacks(left, right) {
  const byName = String(left.displayName || '').localeCompare(String(right.displayName || ''), 'en', { sensitivity: 'base' });
  if (byName !== 0) return byName;
  return String(left.id || '').localeCompare(String(right.id || ''));
}

function mergeCatalog(document, entries) {
  const byId = new Map();
  // 其他主题包的字段原样保留：只替换/插入本次发布的条目。
  for (const pack of document.packs) {
    if (pack && typeof pack === 'object' && typeof pack.id === 'string') byId.set(pack.id, pack);
  }
  for (const entry of entries) {
    const previous = byId.get(entry.id) || {};
    byId.set(entry.id, Object.assign({}, previous, entry));
  }
  const packs = [...byId.values()].sort(comparePacks);
  return { schemaVersion: SCHEMA_VERSION, updatedAt: new Date().toISOString(), packs };
}

function catalogText(document) {
  return `${JSON.stringify(document, null, 2)}\n`;
}

// ---- 校验回读 -------------------------------------------------------------

async function verifyObject({ url, key, sizeBytes, md5, localHead }) {
  const head = await headPublic(url);
  if (head.status !== 200) throw new Error(`${url} 回读失败：HTTP ${head.status}`);
  if (head.contentLength !== sizeBytes) {
    throw new Error(`${url} Content-Length ${head.contentLength} ≠ ${sizeBytes}`);
  }
  if (head.etag && md5 && head.etag !== md5) {
    throw new Error(`${url} ETag ${head.etag} ≠ 本地 md5 ${md5}`);
  }

  if (localHead) {
    const response = await request(url, {
      method: 'GET',
      headers: { Range: `bytes=0-${VERIFY_PREFIX_BYTES - 1}` },
      timeout: READ_TIMEOUT_MS,
    });
    if (response.statusCode !== 200 && response.statusCode !== 206) {
      response.resume();
      throw new Error(`${url} 头 ${VERIFY_PREFIX_BYTES} 字节读取失败：HTTP ${response.statusCode}`);
    }
    const prefix = await readBuffer(response, VERIFY_PREFIX_BYTES * 4);
    if (!prefix.equals(localHead)) throw new Error(`${url} 回读的前 ${VERIFY_PREFIX_BYTES} 字节与本地不一致`);
  }

  return { key, status: head.status, contentLength: head.contentLength, etag: head.etag };
}

// ---- 主流程 ---------------------------------------------------------------

async function publish(options) {
  if (!options.specPath) throw new Error(`缺少 spec 文件\n${USAGE}`);

  const spec = readJson(options.specPath);
  const packs = normalizeSpec(spec);
  const publicOrigin = options.publicOrigin || PUBLIC_ORIGIN;
  const prepared = [];
  for (const pack of packs) prepared.push(await inspectPack(pack, publicOrigin));

  if (options.dryRun) {
    const catalogEntries = prepared.map((item) => item.entry);
    console.log(JSON.stringify({
      dryRun: true,
      publicOrigin,
      catalogKey: CATALOG_KEY,
      catalogUrl: publicUrlFor(publicOrigin, CATALOG_KEY),
      uploads: prepared.map((item) => ({
        key: item.key,
        file: item.file,
        sizeBytes: item.sizeBytes,
        sha256: item.sha256,
        md5: item.md5,
        url: item.url,
        preview: item.preview
          ? { key: item.preview.key, sizeBytes: item.preview.sizeBytes, sha256: item.preview.sha256, url: item.preview.url }
          : null,
      })),
      entries: catalogEntries,
    }, null, 2));
    return 0;
  }

  const credentials = requireEnv();
  const previousCatalogText = await fetchText(publicUrlFor(publicOrigin, CATALOG_KEY));
  const document = previousCatalogText === null
    ? { schemaVersion: SCHEMA_VERSION, packs: [] }
    : parseCatalogDocument(previousCatalogText, CATALOG_KEY);

  const uploaded = [];
  const rollback = async () => {
    for (const key of uploaded.reverse()) {
      try {
        await deleteObject({ key, credentials, bucket: credentials.bucket, accountId: credentials.accountId });
        process.stderr.write(`已删除刚上传的对象：${key}\n`);
      } catch (error) {
        process.stderr.write(`回滚删除失败（请手动删 ${key}）：${error.message}\n`);
      }
    }
    if (previousCatalogText !== null) {
      try {
        await uploadBuffer({
          buffer: Buffer.from(previousCatalogText, 'utf8'),
          key: CATALOG_KEY,
          credentials,
          bucket: credentials.bucket,
          accountId: credentials.accountId,
          contentType: 'application/json; charset=utf-8',
          cacheControl: 'public, max-age=60',
        });
        process.stderr.write(`已恢复上传前的 ${CATALOG_KEY}\n`);
      } catch (error) {
        process.stderr.write(`回滚恢复目录失败（请手动重传 ${CATALOG_KEY}）：${error.message}\n`);
      }
    }
  };

  try {
    const verifications = [];
    for (const item of prepared) {
      process.stderr.write(`本地校验通过：${path.basename(item.file)} ${item.sizeBytes}B sha256=${item.sha256.slice(0, 12)}…\n`);

      await uploadFile({
        file: item.file,
        key: item.key,
        sizeBytes: item.sizeBytes,
        sha256: item.sha256,
        credentials,
        bucket: credentials.bucket,
        accountId: credentials.accountId,
        contentType: 'application/octet-stream',
        cacheControl: 'public, max-age=31536000, immutable',
      });
      uploaded.push(item.key);
      process.stderr.write(`已上传：${item.key}\n`);

      const localHead = readPrefix(item.file, VERIFY_PREFIX_BYTES);
      verifications.push(await verifyObject({
        url: item.url,
        key: item.key,
        sizeBytes: item.sizeBytes,
        md5: item.md5,
        localHead,
      }));
      process.stderr.write(`回读校验通过：${item.url} 200 ${item.sizeBytes}B\n`);

      if (item.preview) {
        await uploadFile({
          file: item.preview.file,
          key: item.preview.key,
          sizeBytes: item.preview.sizeBytes,
          sha256: item.preview.sha256,
          credentials,
          bucket: credentials.bucket,
          accountId: credentials.accountId,
          contentType: contentTypeFor(item.preview.file),
          cacheControl: 'public, max-age=86400',
        });
        uploaded.push(item.preview.key);
        const previewHead = readPrefix(item.preview.file, VERIFY_PREFIX_BYTES);
        await verifyObject({
          url: item.preview.url,
          key: item.preview.key,
          sizeBytes: item.preview.sizeBytes,
          md5: null,
          localHead: previewHead,
        });
        process.stderr.write(`已上传预览图：${item.preview.key}\n`);
      }
    }

    const merged = mergeCatalog(document, prepared.map((item) => item.entry));
    const nextCatalogText = catalogText(merged);
    if (nextCatalogText.length > MAX_CATALOG_BYTES) throw new Error(`themes.json 超过 ${MAX_CATALOG_BYTES} 字节`);

    const catalogWrite = await uploadBuffer({
      buffer: Buffer.from(nextCatalogText, 'utf8'),
      key: CATALOG_KEY,
      credentials,
      bucket: credentials.bucket,
      accountId: credentials.accountId,
      contentType: 'application/json; charset=utf-8',
      cacheControl: 'public, max-age=60',
    });
    uploaded.push(CATALOG_KEY);
    process.stderr.write(`已更新目录：${CATALOG_KEY}\n`);

    // 回读：目录必须能取到、能解析，且本次每个条目的哈希与体积都对得上。
    const catalogUrl = publicUrlFor(publicOrigin, CATALOG_KEY);
    const readBack = await fetchText(catalogUrl);
    if (readBack === null) throw new Error(`回读失败：${catalogUrl} 404`);
    const checkDocument = parseCatalogDocument(readBack, catalogUrl);
    for (const item of prepared) {
      const entry = checkDocument.packs.find((pack) => pack && pack.id === item.entry.id);
      if (!entry) throw new Error(`回读校验失败：目录里没有 ${item.entry.id}`);
      if (entry.sha256 !== item.entry.sha256) throw new Error(`回读校验失败：${item.entry.id} sha256 不一致`);
      if (Number(entry.sizeBytes) !== item.sizeBytes) throw new Error(`回读校验失败：${item.entry.id} sizeBytes 不一致`);
      if (entry.version !== item.entry.version) throw new Error(`回读校验失败：${item.entry.id} version 不一致`);
      if (entry.url !== item.entry.url) throw new Error(`回读校验失败：${item.entry.id} url 不一致`);
    }

    const summary = {
      publicOrigin,
      catalogKey: CATALOG_KEY,
      catalogUrl,
      catalogEtag: catalogWrite.etag,
      catalogSha256: catalogWrite.payloadHash,
      packs: prepared.map((item, index) => ({
        id: item.entry.id,
        version: item.entry.version,
        key: item.key,
        url: item.url,
        sizeBytes: item.sizeBytes,
        sha256: item.sha256,
        headStatus: verifications[index].status,
        headContentLength: verifications[index].contentLength,
        headEtag: verifications[index].etag,
      })),
      catalogPacks: merged.packs.map((pack) => pack.id),
    };
    console.log(JSON.stringify(summary, null, 2));
    return 0;
  } catch (error) {
    await rollback();
    throw error;
  }
}

async function main(argv) {
  const options = parseArgs(argv);
  if (options.help) {
    process.stdout.write(`${USAGE}\n`);
    return 0;
  }
  return publish(options);
}

if (require.main === module) {
  // 用 exitCode 而不是 process.exit：Windows 上管道输出还没刷完就被 exit 会截断报告。
  main(process.argv.slice(2))
    .then((code) => { process.exitCode = code; })
    .catch((error) => {
      process.stderr.write(`publish error: ${error.message}\n`);
      process.exitCode = 1;
    });
}

module.exports = {
  main,
  publish,
  parseArgs,
  normalizeSpec,
  mergeCatalog,
  catalogText,
  publicUrlFor,
  bucketPath,
  signRequest,
  CATALOG_KEY,
  PUBLIC_ORIGIN,
};
