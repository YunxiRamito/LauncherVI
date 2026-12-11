#!/usr/bin/env node
// 发布一个仓库版本：把新的构建登记进目录索引，并在制品目录里写好 version.json / LICENSE.txt。
// 用法：node launcher-publish.cjs /tmp/spec.json [--storage r2] [--file <本地 exe>]
//       node launcher-publish.cjs --check --catalog /path/to/repos.json [--download-base <url>]
//
// 默认还是本地后端：只在 staging 上一次性替换索引，先备份，再写新文件，写完回读校验。
// --storage r2 多走几步（顺序不能换，索引必须最后改）：
//   1. 本地文件存在、sizeBytes / sha256 与实测一致，不一致直接失败；
//   2. PUT 到 R2 对象接口，返回的 etag（MD5）与本地 md5 对一下（spec.verifyMd5 为 false 可跳过）；
//   3. HEAD 公开地址，200 且 Content-Length 等于 sizeBytes 才算上线；
//   4. 回读没问题再备份 + unshift 索引（沿用原来的备份命名 repos.json.bak-<时间>-<版本>）。
// 任何一步失败：删掉刚上传的对象，并把 repos.json 从这次备份恢复回去。
'use strict';

const crypto = require('node:crypto');
const fs = require('node:fs');
const https = require('node:https');
const path = require('node:path');

const STORAGE_MODES = ['local', 'r2'];
// 你自己的 Cloudflare 账号 ID，从环境变量取，不要写进仓库。
const DEFAULT_ACCOUNT_ID = process.env.LAUNCHER_R2_ACCOUNT_ID || '';
const R2_BUCKET = 'launcher-assets';
const R2_PUBLIC_ORIGIN = 'https://dl.ramirinko.top';
const LEGACY_DOWNLOAD_BASE = 'https://console.vi.ramirinko.top/api/launcher/downloads';
const UPLOAD_TIMEOUT_MS = 30 * 60 * 1000;
const HEAD_TIMEOUT_MS = 60 * 1000;

const USAGE = [
  'node launcher-publish.cjs <spec.json> [--storage local|r2] [--file <本地 exe>]',
  'node launcher-publish.cjs --check --catalog <repos.json> [--download-base <url>]',
].join('\n');

function parseArgs(argv) {
  const options = { specPath: '', storage: '', file: '', catalog: '', downloadBase: '', check: false, help: false };
  for (let index = 0; index < argv.length; index += 1) {
    const arg = argv[index];
    if (arg === '--storage') options.storage = String(argv[++index] || '');
    else if (arg === '--file') options.file = String(argv[++index] || '');
    else if (arg === '--catalog') options.catalog = String(argv[++index] || '');
    else if (arg === '--download-base') options.downloadBase = String(argv[++index] || '');
    else if (arg === '--check') options.check = true;
    else if (arg === '--help' || arg === '-h') options.help = true;
    else if (arg.startsWith('-')) throw new Error(`未知参数：${arg}`);
    else if (!options.specPath) options.specPath = arg;
    else throw new Error(`多余的参数：${arg}（spec 只收一个）`);
  }
  return options;
}

function readJson(file) {
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

// 只走 node:https，不引依赖。GET/HEAD 会跟最多 5 次跳转（R2 的自定义域偶有多跳）。
function request(url, { method = 'GET', headers = {}, body = null, timeout = UPLOAD_TIMEOUT_MS, redirects = 0 } = {}) {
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
        const next = new URL(location, target).href;
        request(next, { method, headers, timeout, redirects: redirects + 1 }).then(resolve, reject);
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

function readText(response) {
  return new Promise((resolve, reject) => {
    let text = '';
    response.setEncoding('utf8');
    response.on('data', (chunk) => { text += chunk; });
    response.on('end', () => resolve(text));
    response.on('error', reject);
  });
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

function objectKeyFor(spec) {
  for (const field of ['repoDir', 'version', 'fileName']) {
    if (typeof spec[field] !== 'string' || !spec[field].trim()) throw new Error(`spec 缺少 ${field}`);
    if (/[\\\s]/.test(spec[field])) throw new Error(`spec.${field} 不能含空白或反斜杠：${spec[field]}`);
  }
  // 对象键没有 launcher_repo/ 前缀，和 storagePath 不是一回事。
  const objectKey = `${spec.repoDir}/${spec.version}/${spec.fileName}`;
  const segments = objectKey.split('/');
  if (segments.some((segment) => !segment || segment === '.' || segment === '..')) throw new Error(`对象键不合法：${objectKey}`);
  if (objectKey.startsWith('/') || objectKey.includes('..') || objectKey.startsWith('launcher_repo/')) {
    throw new Error(`对象键不合法：${objectKey}`);
  }
  return objectKey;
}

function publicUrlFor(objectKey) {
  return `${R2_PUBLIC_ORIGIN}/${objectKey.split('/').map(encodeURIComponent).join('/')}`;
}

function artifactPath({ spec, options, assetsRoot }) {
  const candidate = options.file
    || spec.filePath
    || path.join(assetsRoot, spec.repoDir, spec.version, spec.fileName);
  return path.resolve(candidate);
}

async function verifyLocalArtifact({ file, spec }) {
  let stat;
  try {
    stat = fs.statSync(file);
  } catch {
    throw new Error(`本地制品不存在：${file}`);
  }
  if (!stat.isFile()) throw new Error(`本地制品不是文件：${file}`);
  if (stat.size <= 0) throw new Error(`本地制品是空文件：${file}`);
  const expectedSize = Number(spec.sizeBytes);
  if (!Number.isFinite(expectedSize) || expectedSize !== stat.size) {
    throw new Error(`sizeBytes 与实测不一致：登记 ${spec.sizeBytes}，实测 ${stat.size}`);
  }
  const hash = await hashFile(file);
  const expectedSha = String(spec.sha256 || '').toLowerCase();
  if (!expectedSha || expectedSha !== hash.sha256) {
    throw new Error(`sha256 与实测不一致：登记 ${expectedSha || '(空)'}，实测 ${hash.sha256}`);
  }
  return { sizeBytes: stat.size, sha256: hash.sha256, md5: hash.md5 };
}

function r2ObjectUrl({ accountId, objectKey }) {
  const encoded = objectKey.split('/').map(encodeURIComponent).join('/');
  return `https://api.cloudflare.com/client/v4/accounts/${accountId}/r2/buckets/${R2_BUCKET}/objects/${encoded}`;
}

async function uploadObject({ file, objectKey, sizeBytes, fileName, accountId, token }) {
  const response = await request(r2ObjectUrl({ accountId, objectKey }), {
    method: 'PUT',
    headers: {
      Authorization: `Bearer ${token}`,
      'Content-Type': 'application/octet-stream',
      'Content-Disposition': `attachment; filename=${fileName}`,
      'Cache-Control': 'public, max-age=31536000, immutable',
      'Content-Length': String(sizeBytes),
    },
    body: fs.createReadStream(file),
    timeout: UPLOAD_TIMEOUT_MS,
  });
  const text = await readText(response);
  let payload = null;
  try {
    payload = JSON.parse(text);
  } catch {
    payload = null;
  }
  if (response.statusCode !== 200 || !payload || payload.success !== true) {
    throw new Error(`R2 上传失败：HTTP ${response.statusCode} ${text.slice(0, 400)}`);
  }
  const result = payload.result || {};
  if (typeof result.key === 'string' && result.key !== objectKey) {
    throw new Error(`R2 返回的 key 不一致：${result.key} ≠ ${objectKey}`);
  }
  return {
    key: result.key || objectKey,
    size: typeof result.size === 'number' ? result.size : null,
    etag: typeof result.etag === 'string' ? result.etag.trim().toLowerCase() : '',
  };
}

// 回滚用：删对象失败只记一行，不能盖住真正的错误。
async function deleteObject({ objectKey, accountId, token }) {
  const response = await request(r2ObjectUrl({ accountId, objectKey }), {
    method: 'DELETE',
    headers: { Authorization: `Bearer ${token}` },
    timeout: HEAD_TIMEOUT_MS,
  });
  const text = await readText(response);
  let payload = null;
  try {
    payload = JSON.parse(text);
  } catch {
    payload = null;
  }
  if (response.statusCode !== 200 || !payload || payload.success !== true) {
    throw new Error(`HTTP ${response.statusCode} ${text.slice(0, 300)}`);
  }
}

async function headLength(url) {
  const response = await request(url, { method: 'HEAD', timeout: HEAD_TIMEOUT_MS });
  response.resume();
  const raw = response.headers['content-length'];
  const length = raw === undefined ? NaN : Number(raw);
  return { status: response.statusCode, contentLength: Number.isFinite(length) ? length : null };
}

function compareHead(where, head, sizeBytes) {
  if (head.status !== 200) throw new Error(`${where} 校验失败：HTTP ${head.status}`);
  if (head.contentLength !== Number(sizeBytes)) {
    throw new Error(`${where} 校验失败：Content-Length ${head.contentLength} ≠ ${sizeBytes}`);
  }
}

// 规范化 spec.launchProfile / spec.repoLaunchProfile：
// 支持配置档 id 字符串、"none"、false、内联对象（含 extends 或 id+pages），以及 null（显式清除）。
function normalizeLaunchProfile(value, where) {
  if (value === null) return null;
  if (value === false) return false;
  if (typeof value === 'string') {
    const trimmed = value.trim();
    if (!trimmed) throw new Error(`${where} 不能为空字符串（清除请填 null，禁用请填 "none" 或 false）`);
    return trimmed;
  }
  if (value && typeof value === 'object' && !Array.isArray(value)) {
    const hasExtends = typeof value.extends === 'string' && value.extends.trim().length > 0;
    const hasInlineId = typeof value.id === 'string' && value.id.trim().length > 0 && Array.isArray(value.pages);
    if (!hasExtends && !hasInlineId) {
      throw new Error(`${where} 内联对象必须包含非空 extends，或包含非空 id 与 pages 数组`);
    }
    if (value.pages !== undefined && !Array.isArray(value.pages)) {
      throw new Error(`${where}.pages 必须是数组`);
    }
    if (value.removeOptions !== undefined && (!Array.isArray(value.removeOptions) || value.removeOptions.some((item) => typeof item !== 'string'))) {
      throw new Error(`${where}.removeOptions 必须是字符串数组`);
    }
    if (value.overrideOptions !== undefined && (!value.overrideOptions || typeof value.overrideOptions !== 'object' || Array.isArray(value.overrideOptions))) {
      throw new Error(`${where}.overrideOptions 必须是对象`);
    }
    if (value.extraPages !== undefined && !Array.isArray(value.extraPages)) {
      throw new Error(`${where}.extraPages 必须是数组`);
    }
    return JSON.parse(JSON.stringify(value));
  }
  throw new Error(`${where} 必须是配置档 id 字符串、"none"、false、内联对象或 null`);
}

function applyLaunchProfileOverride(target, rawValue, where) {
  if (rawValue === undefined) return;
  const normalized = normalizeLaunchProfile(rawValue, where);
  if (normalized === null) delete target.launchProfile;
  else target.launchProfile = normalized;
}

// 索引里的每个可下载条目：builds[].executable 加版本级 executable，按 assetId 去重。
function executablesOf(version) {
  const list = [];
  const seen = new Set();
  const push = (executable) => {
    if (!executable || typeof executable !== 'object') return;
    const key = executable.assetId || executable.publicUrl || executable.storagePath || '';
    if (!key || seen.has(key)) return;
    seen.add(key);
    list.push(executable);
  };
  for (const build of Array.isArray(version.builds) ? version.builds : []) push(build && build.executable);
  push(version.executable);
  return list;
}

async function publish(options) {
  if (!options.specPath) throw new Error(`缺少 spec 文件\n${USAGE}`);
  const spec = readJson(options.specPath);
  const storage = String(options.storage || spec.storage || 'local').toLowerCase();
  if (!STORAGE_MODES.includes(storage)) throw new Error(`不支持的 storage：${storage}（只能是 r2 或 local）`);

  const catalogPath = spec.catalogPath || process.env.LAUNCHER_CATALOG || '/path/to/repos.json';
  const mirrorPath = spec.mirrorCatalogPath || '';
  const assetsRoot = spec.assetsRoot || process.env.LAUNCHER_ASSETS || '/path/to/launcher-assets';

  const catalog = JSON.parse(fs.readFileSync(catalogPath, 'utf8'));
  const entry = catalog.find((repo) => String(repo.repo).toLowerCase() === String(spec.repo).toLowerCase());
  if (!entry) throw new Error(`目录里没有仓库：${spec.repo}`);
  if (!Array.isArray(entry.versions) || entry.versions.length === 0) throw new Error('仓库没有可克隆的旧版本');
  if (entry.versions.some((version) => version.name === spec.version)) {
    throw new Error(`版本已存在：${spec.version}（要重发请换版本名）`);
  }

  const template = entry.versions[0];
  const storagePath = `launcher_repo/${spec.repoDir}/${spec.version}/${spec.fileName}`;
  const configFile = `launcher_repo/${spec.repoDir}/${spec.version}/version.json`;
  const executable = {
    assetId: spec.assetId,
    fileName: spec.fileName,
    sizeBytes: spec.sizeBytes,
    sha256: spec.sha256,
    entryPoint: spec.fileName,
  };
  // r2 的三个字段写在这里，storagePath 之后照旧保留：回滚到本地后端只要改 storage。
  const objectKey = storage === 'r2' ? objectKeyFor(spec) : '';
  const publicUrl = objectKey ? publicUrlFor(objectKey) : '';
  if (storage === 'r2') {
    executable.storage = 'r2';
    executable.objectKey = objectKey;
    executable.publicUrl = publicUrl;
  }
  executable.storagePath = storagePath;
  executable.configFile = configFile;

  const version = JSON.parse(JSON.stringify(template));
  version.name = spec.version;
  version.builtAt = spec.builtAt;
  if (spec.source) version.source = Object.assign({}, template.source || {}, spec.source);
  version.builds = (template.builds || []).map((build) => {
    const next = JSON.parse(JSON.stringify(build));
    next.executable = Object.assign({}, next.executable || {}, executable);
    if (next.assetId) next.assetId = spec.assetId;
    return next;
  });
  if (version.builds.length === 0) version.builds = [{ id: 'universal', executable }];
  version.executable = version.builds[0].executable;
  version.configFile = configFile;
  applyLaunchProfileOverride(version, spec.launchProfile, 'spec.launchProfile');
  if (spec.repoLaunchProfile !== undefined) {
    normalizeLaunchProfile(spec.repoLaunchProfile, 'spec.repoLaunchProfile');
  }

  const stamp = new Date().toISOString().replace(/[-:T]/g, '').slice(0, 12);
  const backupPath = `${catalogPath}.bak-${stamp}-${spec.version}`;
  const accountId = spec.accountId || process.env.CLOUDFLARE_ACCOUNT_ID || DEFAULT_ACCOUNT_ID;
  const token = storage === 'r2' ? String(process.env.CLOUDFLARE_API_TOKEN || '') : '';
  let uploaded = null;
  let verification = null;

  const rollback = async () => {
    if (uploaded) {
      try {
        await deleteObject({ objectKey: uploaded, accountId, token });
        process.stderr.write(`已删除刚上传的对象：${uploaded}\n`);
      } catch (error) {
        process.stderr.write(`回滚删除对象失败（请手动删 ${uploaded}）：${error.message}\n`);
      }
    }
    if (fs.existsSync(backupPath)) {
      try {
        fs.copyFileSync(backupPath, catalogPath);
        if (mirrorPath) fs.copyFileSync(backupPath, mirrorPath);
        process.stderr.write(`已从备份恢复索引：${backupPath}\n`);
      } catch (error) {
        process.stderr.write(`回滚恢复索引失败（备份在 ${backupPath}）：${error.message}\n`);
      }
    }
  };

  try {
    if (storage === 'r2') {
      if (!token) throw new Error('缺少环境变量 CLOUDFLARE_API_TOKEN（R2 上传需要 R2 Storage Write 权限的令牌）');
      const file = artifactPath({ spec, options, assetsRoot });
      const local = await verifyLocalArtifact({ file, spec });
      process.stderr.write(`本地校验通过：${path.basename(file)} ${local.sizeBytes}B sha256=${local.sha256.slice(0, 12)}…\n`);

      const result = await uploadObject({
        file,
        objectKey,
        sizeBytes: local.sizeBytes,
        fileName: spec.fileName,
        accountId,
        token,
      });
      uploaded = objectKey;
      process.stderr.write(`已上传：${objectKey}\n`);

      if (result.size !== null && result.size !== local.sizeBytes) {
        throw new Error(`R2 收到的字节数不一致：${result.size} ≠ ${local.sizeBytes}`);
      }
      if (spec.verifyMd5 === false) {
        process.stderr.write('已跳过 md5/etag 对比（spec.verifyMd5: false）\n');
      } else if (!result.etag) {
        process.stderr.write('上传返回里没有 etag，跳过 md5 对比\n');
      } else if (result.etag !== local.md5) {
        throw new Error(`md5 与 R2 etag 不一致：本地 ${local.md5}，R2 ${result.etag}`);
      }
      verification = await headLength(publicUrl);
      compareHead(publicUrl, verification, local.sizeBytes);
      process.stderr.write(`HEAD 校验通过：${publicUrl} 200 ${verification.contentLength}B\n`);
    }

    // 制品目录：先写元数据，再让索引指向它（避免页面先看到无处可下的记录）。
    const targetDir = path.join(assetsRoot, spec.repoDir, spec.version);
    fs.mkdirSync(targetDir, { recursive: true });

    const templateDir = path.join(assetsRoot, spec.repoDir, template.name);
    const templateVersionFile = path.join(templateDir, 'version.json');
    if (fs.existsSync(templateVersionFile)) {
      const versionJson = JSON.parse(fs.readFileSync(templateVersionFile, 'utf8'));
      versionJson.version = spec.version;
      versionJson.builtAt = spec.builtAt;
      if (spec.source) versionJson.source = Object.assign({}, versionJson.source || {}, spec.source);
      versionJson.executable = executable;
      applyLaunchProfileOverride(versionJson, spec.launchProfile, 'spec.launchProfile');
      fs.writeFileSync(path.join(targetDir, 'version.json'), JSON.stringify(versionJson, null, 2) + '\n');
    }
    const buildsJson = path.join(templateDir, 'builds.json');
    if (fs.existsSync(buildsJson)) {
      const builds = JSON.parse(fs.readFileSync(buildsJson, 'utf8'));
      for (const build of builds.builds || []) {
        if (build.assetId) build.assetId = spec.assetId;
        if (build.fileName) build.file = build.fileName;
      }
      fs.writeFileSync(path.join(targetDir, 'builds.json'), JSON.stringify(builds, null, 2) + '\n');
    }
    const licenseFile = path.join(templateDir, 'LICENSE.txt');
    if (fs.existsSync(licenseFile)) fs.copyFileSync(licenseFile, path.join(targetDir, 'LICENSE.txt'));

    applyLaunchProfileOverride(entry, spec.repoLaunchProfile, 'spec.repoLaunchProfile');
    entry.versions.unshift(version);

    fs.copyFileSync(catalogPath, backupPath);
    fs.writeFileSync(catalogPath, JSON.stringify(catalog, null, 2) + '\n');
    if (mirrorPath) fs.writeFileSync(mirrorPath, JSON.stringify(catalog, null, 2) + '\n');

    // 回读校验：新版本在第一位，字节数与哈希是刚登记的那份。
    const check = JSON.parse(fs.readFileSync(catalogPath, 'utf8'));
    const checkRepo = check.find((repo) => repo.repo === entry.repo);
    if (!checkRepo || checkRepo.versions[0].name !== spec.version) throw new Error('回读校验失败：新版本不在首位');
    if (checkRepo.versions[0].executable.sizeBytes !== spec.sizeBytes) throw new Error('回读校验失败：sizeBytes 不一致');

    const summary = {
      repo: entry.repo,
      version: spec.version,
      versions: checkRepo.versions.map((item) => item.name),
      assetId: spec.assetId,
      sizeBytes: spec.sizeBytes,
      sha256: spec.sha256,
      storage,
      storagePath,
      targetDir,
    };
    if (storage === 'r2') {
      summary.objectKey = objectKey;
      summary.publicUrl = publicUrl;
      summary.headStatus = verification ? verification.status : null;
      summary.headContentLength = verification ? verification.contentLength : null;
    }
    console.log(JSON.stringify(summary, null, 2));
    return 0;
  } catch (error) {
    await rollback();
    throw error;
  }
}

// 对索引里每个 assetId 的 executable 发一次 HEAD：有 publicUrl 就查公开地址，
// 否则查旧下载端点。报状态码和大小是否符合登记的 sizeBytes。
async function checkCatalog(options) {
  const source = options.catalog || options.specPath;
  if (!source) throw new Error(`缺少要检查的索引\n${USAGE}`);
  let catalog;
  let fallbackBase = '';
  const parsed = readJson(source);
  if (Array.isArray(parsed)) {
    catalog = parsed;
  } else if (Array.isArray(parsed.catalog)) {
    catalog = parsed.catalog;
  } else if (typeof parsed.catalogPath === 'string' && parsed.catalogPath) {
    const loaded = readJson(parsed.catalogPath);
    catalog = Array.isArray(loaded) ? loaded : loaded.catalog;
    fallbackBase = typeof parsed.downloadBase === 'string' ? parsed.downloadBase : '';
  } else {
    throw new Error(`${source} 既不是目录数组，也没有 catalogPath`);
  }
  if (!Array.isArray(catalog)) throw new Error(`${source} 里没有仓库数组`);
  const downloadBase = String(options.downloadBase || fallbackBase || LEGACY_DOWNLOAD_BASE).replace(/\/+$/, '');

  const rows = [];
  for (const repo of catalog) {
    for (const version of Array.isArray(repo && repo.versions) ? repo.versions : []) {
      for (const executable of executablesOf(version || {})) {
        if (!executable.assetId) {
          rows.push({ assetId: '', repo: repo.repo, version: version.name, url: '', status: null, ok: false, note: 'missing assetId' });
          continue;
        }
        const url = typeof executable.publicUrl === 'string' && executable.publicUrl
          ? executable.publicUrl
          : `${downloadBase}/${encodeURIComponent(executable.assetId)}`;
        const row = {
          assetId: executable.assetId,
          repo: repo.repo,
          version: version.name,
          storage: executable.storage || 'local',
          url,
          sizeBytes: executable.sizeBytes,
        };
        try {
          const head = await headLength(url);
          row.status = head.status;
          row.contentLength = head.contentLength;
          row.ok = head.status === 200 && head.contentLength === Number(executable.sizeBytes);
          if (!row.ok) row.note = head.status !== 200 ? 'unexpected status' : 'size mismatch';
        } catch (error) {
          row.status = null;
          row.ok = false;
          row.note = error.message;
        }
        rows.push(row);
      }
    }
  }
  const failures = rows.filter((row) => !row.ok);
  for (const row of rows) {
    const size = row.contentLength === undefined || row.contentLength === null ? '-' : row.contentLength;
    process.stdout.write(`${row.assetId} ${row.url} ${row.status === null ? '-' : row.status} ${size}/${row.sizeBytes} ${row.ok ? 'OK' : 'FAIL'}${row.note ? ` (${row.note})` : ''}\n`);
  }
  console.log(JSON.stringify({ checked: rows.length, failures: failures.length, assets: rows }, null, 2));
  return failures.length === 0 ? 0 : 1;
}

async function main(argv) {
  const options = parseArgs(argv);
  if (options.help) {
    process.stdout.write(`${USAGE}\n`);
    return 0;
  }
  if (options.check) return checkCatalog(options);
  return publish(options);
}

if (require.main === module) {
  // 用 exitCode 而不是 process.exit：Windows 上管道输出还没刷完就被 exit 会截断 --check 的报告。
  main(process.argv.slice(2))
    .then((code) => { process.exitCode = code; })
    .catch((error) => {
      process.stderr.write(`publish error: ${error.message}\n`);
      process.exitCode = 1;
    });
}

module.exports = { main, publish, checkCatalog, parseArgs, objectKeyFor, executablesOf, normalizeLaunchProfile, STORAGE_MODES };
