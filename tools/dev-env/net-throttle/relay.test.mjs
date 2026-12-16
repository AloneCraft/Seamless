// 実行: node --test tools/dev-env/net-throttle
import { test } from 'node:test';
import assert from 'node:assert/strict';
import net from 'node:net';
import crypto from 'node:crypto';
import { 遅延経路, 帯域を読む, 条件一覧, 中継を開始 } from './relay.mjs';

test('帯域の書き方を読み、条件一覧は遅れ4段階と帯域2段階の8通り', () => {
    assert.equal(帯域を読む('1mbps'), 1_000_000);
    assert.equal(帯域を読む('512kbps'), 512_000);
    assert.equal(帯域を読む('unlimited'), 0);
    assert.throws(() => 帯域を読む('fast'));
    assert.equal(条件一覧.length, 8);
    assert.deepEqual([...new Set(条件一覧.map(項目 => 項目.rtt))], [0, 50, 150, 300]);
});

test('片道の遅れの後、帯域で決まる送出時間を順番に積む', () => {
    const 経路 = new 遅延経路(null, 50, 1_000_000);
    assert.equal(経路.送出予定(125_000, 0), 1_050);
    assert.equal(経路.送出予定(125_000, 10), 2_050);
    const 制限なし = new 遅延経路(null, 50, 0);
    assert.equal(制限なし.送出予定(1_000_000, 0), 50);
    assert.equal(制限なし.送出予定(1, 0), 50);
});

async function こだまサーバー() {
    const サーバー = net.createServer(接続 => 接続.pipe(接続));
    await new Promise(resolve => サーバー.listen(0, '127.0.0.1', resolve));
    return サーバー;
}

async function 往復(port, 本文) {
    return new Promise((resolve, reject) => {
        const 開始 = performance.now();
        const 受信 = [];
        let 長さ = 0;
        const 接続 = net.connect(port, '127.0.0.1', () => 接続.write(本文));
        接続.on('data', 塊 => {
            受信.push(塊);
            長さ += 塊.length;
            if (長さ >= 本文.length) { 接続.end(); resolve({ ms: performance.now() - 開始, 本文: Buffer.concat(受信) }); }
        });
        接続.on('error', reject);
    });
}

test('中継を通すと往復が指定の遅れだけ遅くなり、バイト列はそのまま届く', async () => {
    const こだま = await こだまサーバー();
    const 中継 = await 中継を開始({ listen: 0, targetHost: '127.0.0.1', targetPort: こだま.address().port, rtt: 100, bps: 0 });
    try {
        const 本文 = crypto.randomBytes(64 * 1024);
        const 結果 = await 往復(中継.address().port, 本文);
        assert.ok(結果.ms >= 95, `往復 ${結果.ms}ms`);
        assert.ok(結果.ms < 400, `往復 ${結果.ms}ms`);
        assert.ok(結果.本文.equals(本文));
        assert.equal(中継.数.上り量, 本文.length);
        assert.equal(中継.数.下り量, 本文.length);
    } finally { 中継.close(); こだま.close(); }
});

test('送信終了を先に通知しても、遅延中の本文と応答を順に届ける', {timeout:5000}, async () => {
    const こだま = await こだまサーバー();
    const 中継 = await 中継を開始({ listen: 0, targetHost: '127.0.0.1', targetPort: こだま.address().port, rtt: 50, bps: 1_000_000 });
    const 接続 = net.connect(中継.address().port, '127.0.0.1');
    try {
        const 本文 = crypto.randomBytes(96 * 1024);
        接続.end(本文);
        const 受信 = [];
        for await (const 塊 of 接続) 受信.push(塊);
        assert.equal(中継.数.上り量, 本文.length);
        assert.equal(中継.数.下り量, 本文.length);
        assert.ok(Buffer.concat(受信).equals(本文));
    } finally {
        接続.destroy();
        await 中継.閉じる();
        こだま.close();
    }
});

test('閉じるときは、保ったままの接続も切って終わる', {timeout:2000}, async () => {
    const こだま = await こだまサーバー();
    const 中継 = await 中継を開始({ listen: 0, targetHost: '127.0.0.1', targetPort: こだま.address().port, rtt: 0, bps: 0 });
    const 接続 = net.connect(中継.address().port, '127.0.0.1');
    await new Promise(resolve => 接続.once('connect', resolve));
    const 切れた = new Promise(resolve => 接続.once('close', resolve));
    await 中継.閉じる();
    await 切れた;
    こだま.close();
});

test('帯域の上限を超えて流さない', async () => {
    const こだま = await こだまサーバー();
    const 中継 = await 中継を開始({ listen: 0, targetHost: '127.0.0.1', targetPort: こだま.address().port, rtt: 0, bps: 1_000_000 });
    try {
        const 本文 = crypto.randomBytes(62_500);
        const 結果 = await 往復(中継.address().port, 本文);
        // 上り 0.5 秒 + 下り 0.5 秒。下りは上りと重なって流れ始めるので、0.5 秒以上を下限とする。
        assert.ok(結果.ms >= 480, `往復 ${結果.ms}ms`);
        assert.ok(結果.本文.equals(本文));
    } finally { 中継.close(); こだま.close(); }
});
