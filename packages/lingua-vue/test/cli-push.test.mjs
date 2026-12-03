import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { orderPushFiles, push, resolveConfig } from '../lib/cli.mjs';

/** 起一个最小的 import-json 服务端，记录收到的请求头；status 控制应答（模拟密钥门禁）。 */
async function startServer(respond) {
  const seen = [];
  const server = http.createServer((req, res) => {
    seen.push({ method: req.method, url: req.url, headers: req.headers });
    req.resume();
    req.on('end', () => respond(req, res));
  });
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();
  return { seen, endpoint: `http://127.0.0.1:${port}`, close: () => new Promise((resolve) => server.close(resolve)) };
}

const ok = (_req, res) => {
  res.writeHead(200, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify({ totalParsed: 1, addedEntries: 1, updatedTranslations: 1 }));
};

async function localesDir() {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'lingua-push-'));
  await fs.writeFile(path.join(dir, 'en-US.json'), JSON.stringify({ hello: 'Hello' }));
  return dir;
}

test('resolveConfig：写密钥只来自 --key 或 LINGUA_WRITE_KEY，不读配置文件', async () => {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'lingua-cfg-'));
  await fs.writeFile(path.join(dir, 'lingua.config.json'), JSON.stringify({ project: 'p', key: 'from-file' }));

  assert.equal((await resolveConfig({}, {}, dir)).writeKey, null);
  assert.equal((await resolveConfig({}, { LINGUA_WRITE_KEY: 'from-env' }, dir)).writeKey, 'from-env');
  assert.equal((await resolveConfig({ key: 'from-arg' }, { LINGUA_WRITE_KEY: 'from-env' }, dir)).writeKey, 'from-arg');
});

test('push：配置了写密钥就带 X-Lingua-Key 请求头', async () => {
  const server = await startServer(ok);
  try {
    const dir = await localesDir();
    const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir, key: 'secret-1' }, {}, dir);
    await push(cfg, {}, () => {});

    assert.equal(server.seen.length, 1);
    assert.equal(server.seen[0].method, 'POST');
    assert.equal(server.seen[0].headers['x-lingua-key'], 'secret-1');
  } finally {
    await server.close();
  }
});

test('push：没配置写密钥就不发 X-Lingua-Key（服务端未启用门禁时保持原样）', async () => {
  const server = await startServer(ok);
  try {
    const dir = await localesDir();
    const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir }, {}, dir);
    await push(cfg, {}, () => {});

    assert.equal(server.seen.length, 1);
    assert.equal('x-lingua-key' in server.seen[0].headers, false);
  } finally {
    await server.close();
  }
});

test('push：401 / 403 的报错告诉用户怎么提供或修正写密钥', async () => {
  for (const [status, pattern] of [
    [401, /LINGUA_WRITE_KEY/],
    [403, /不匹配/]
  ]) {
    const server = await startServer((_req, res) => {
      res.writeHead(status);
      res.end();
    });
    try {
      const dir = await localesDir();
      const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir }, {}, dir);
      await assert.rejects(push(cfg, {}, () => {}), (err) => {
        assert.match(err.message, new RegExp(`HTTP ${status}`));
        assert.match(err.message, pattern);
        return true;
      });
    } finally {
      await server.close();
    }
  }
});

/** 在临时目录里按名字写一组 {culture}.json。 */
async function localesDirWith(names) {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'lingua-push-'));
  for (const name of names) {
    await fs.writeFile(path.join(dir, name), JSON.stringify({ hello: name }));
  }
  return dir;
}

/** 按请求顺序取出每次导入的 culture 与 defaultCulture 查询参数。 */
const importedCalls = (server) =>
  server.seen.map((s) => {
    const q = new URL(s.url, 'http://x').searchParams;
    return { culture: q.get('culture'), defaultCulture: q.get('defaultCulture') };
  });

/** 应答固定 JSON 的服务端（模拟 import-json 的结果字段）。 */
const respondWith = (body, status = 200) => (_req, res) => {
  res.writeHead(status, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify(body));
};

test('orderPushFiles：默认语种的文件排最前，其余保持字母序；写法不同（大小写 / 下划线）也认得出', () => {
  const files = ['en-US.json', 'ja-JP.json', 'zh-CN.json', 'de-DE.json'];

  assert.deepEqual(orderPushFiles(files, 'zh-CN'), ['zh-CN.json', 'de-DE.json', 'en-US.json', 'ja-JP.json']);
  assert.deepEqual(orderPushFiles(files, 'ZH_cn'), ['zh-CN.json', 'de-DE.json', 'en-US.json', 'ja-JP.json']);
  // 默认语种的文件不在目录里：其余仍是字母序
  assert.deepEqual(orderPushFiles(files, 'fr-FR'), ['de-DE.json', 'en-US.json', 'ja-JP.json', 'zh-CN.json']);
  // 没配置默认语种：不猜，纯字母序
  assert.deepEqual(orderPushFiles(files, null), ['de-DE.json', 'en-US.json', 'ja-JP.json', 'zh-CN.json']);
  // 不改动传入的数组
  assert.deepEqual(files, ['en-US.json', 'ja-JP.json', 'zh-CN.json', 'de-DE.json']);
});

test('resolveConfig：--default-culture 优先于配置文件的 defaultCulture，都没有则为 null', async () => {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'lingua-cfg-'));
  assert.equal((await resolveConfig({}, {}, dir)).defaultCulture, null);

  await fs.writeFile(path.join(dir, 'lingua.config.json'), JSON.stringify({ project: 'p', defaultCulture: 'ja-JP' }));
  assert.equal((await resolveConfig({}, {}, dir)).defaultCulture, 'ja-JP');
  assert.equal((await resolveConfig({ 'default-culture': 'en-US' }, {}, dir)).defaultCulture, 'en-US');
});

test('push：配置了默认语种 → 它的文件排最前，defaultCulture 只随第一个请求提交', async () => {
  const server = await startServer(ok);
  try {
    const dir = await localesDirWith(['en-US.json', 'ja-JP.json', 'zh-CN.json']);
    const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir, 'default-culture': 'zh-CN' }, {}, dir);
    await push(cfg, {}, () => {});

    assert.deepEqual(importedCalls(server), [
      { culture: 'zh-CN', defaultCulture: 'zh-CN' },
      { culture: 'en-US', defaultCulture: null },
      { culture: 'ja-JP', defaultCulture: null }
    ]);
  } finally {
    await server.close();
  }
});

test('push：没配置默认语种 → 请求里不带 defaultCulture，保持字母序（沿用服务端现有默认语种）', async () => {
  const server = await startServer(ok);
  try {
    const dir = await localesDirWith(['zh-CN.json', 'en-US.json']);
    const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir }, {}, dir);
    await push(cfg, {}, () => {});

    assert.deepEqual(importedCalls(server), [
      { culture: 'en-US', defaultCulture: null },
      { culture: 'zh-CN', defaultCulture: null }
    ]);
  } finally {
    await server.close();
  }
});

test('push：publish 仍然只加在导入顺序的最后一个文件上（默认语种排最前之后也是）', async () => {
  const server = await startServer(ok);
  try {
    const dir = await localesDirWith(['en-US.json', 'zh-CN.json']);
    const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir, 'default-culture': 'zh-CN' }, {}, dir);
    await push(cfg, { publish: 'true' }, () => {});

    const publishFlags = server.seen.map((s) => new URL(s.url, 'http://x').searchParams.get('publish'));
    assert.deepEqual(importedCalls(server).map((c) => c.culture), ['zh-CN', 'en-US']);
    assert.deepEqual(publishFlags, [null, 'true']);
  } finally {
    await server.close();
  }
});

test('push：默认语种冲突（409）→ 报错带服务端原因与处理办法，并停在第一个文件', async () => {
  const server = await startServer(
    respondWith({ error: '项目 "shop" 已有词条，默认语种是 zh-CN，不能在导入时改为 en-US', defaultCulture: 'zh-CN' }, 409)
  );
  try {
    const dir = await localesDirWith(['en-US.json', 'zh-CN.json']);
    const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir, 'default-culture': 'en-US' }, {}, dir);

    await assert.rejects(push(cfg, {}, () => {}), (err) => {
      assert.match(err.message, /HTTP 409/);
      assert.match(err.message, /默认语种是 zh-CN/);
      assert.match(err.message, /--default-culture/);
      assert.match(err.message, /没有写入任何数据/);
      return true;
    });
    assert.equal(server.seen.length, 1, '冲突后不应继续导入后面的文件');
  } finally {
    await server.close();
  }
});

test('push：把补齐源文案 / 默认语种变更 / 校验问题显示在日志里，并只在最后提示一次源文案缺失', async () => {
  let n = 0;
  const server = await startServer((_req, res) => {
    n++;
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(
      JSON.stringify(
        n === 1
          ? { totalParsed: 2, addedEntries: 2, updatedTranslations: 2, defaultCulture: 'en-US', defaultCultureChanged: true, sourceUnknownEntries: 1 }
          : { totalParsed: 2, addedEntries: 0, updatedTranslations: 2, defaultCulture: 'en-US', sourceFilled: 2, flaggedIssues: 1, sourceUnknownEntries: 3 }
      )
    );
  });
  try {
    const dir = await localesDirWith(['de-DE.json', 'ja-JP.json']);
    const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir, 'default-culture': 'en-US' }, {}, dir);
    const logs = [];
    await push(cfg, {}, (m) => logs.push(m));

    assert.ok(logs.some((l) => l.includes('项目默认语种已设为 en-US')), '应提示默认语种已设定');
    assert.ok(logs.some((l) => l.includes('为 2 条词条补齐了源文案')), '应提示补齐了源文案');
    assert.ok(logs.some((l) => l.includes('1 条存在规则/术语校验问题')), '应提示补做校验发现的问题');
    // 配置了默认语种、目录里却没有它的文件：开头提示一次
    assert.ok(logs.some((l) => l.includes('没有默认语种 en-US 的文件')));
    // 源文案缺失只在末尾提示一次，数量取各文件里最大的
    const unknownHints = logs.filter((l) => l.includes('暂时没有默认语种（en-US）的源文案'));
    assert.equal(unknownHints.length, 1);
    assert.match(unknownHints[0], /有 3 条词条/);
    assert.equal(logs.at(-1), unknownHints[0], '提示应出现在所有文件导完之后');
  } finally {
    await server.close();
  }
});

test('push：服务端没返回新字段（旧版本服务）时不报错也不多输出提示', async () => {
  const server = await startServer(ok);
  try {
    const dir = await localesDirWith(['en-US.json']);
    const cfg = await resolveConfig({ endpoint: server.endpoint, project: 'shop', dir }, {}, dir);
    const logs = [];
    await push(cfg, {}, (m) => logs.push(m));

    assert.equal(logs.length, 1);
    assert.match(logs[0], /en-US\.json：解析 1 条/);
  } finally {
    await server.close();
  }
});
