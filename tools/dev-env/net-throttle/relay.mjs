// 試験用の中継。ブラウザーとサーバーの間で、往復の遅れと帯域の上限を加える。
// TLS は解かず、届いたバイト列を順番どおりに遅らせて流すだけにする。
// 使い方: node relay.mjs --listen 5443 --target 127.0.0.1:5444 --rtt 150 --bandwidth 1mbps
import net from 'node:net';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const presets = JSON.parse(readFileSync(new URL('./presets.json', import.meta.url), 'utf8'));
export const { listenPort: 中継ポート, targetPort: サーバーポート } = presets;
export const 条件一覧 = presets.roundTripMs.flatMap(rtt => presets.bandwidths.map(
    bandwidth => ({ 名前: `遅れ${rtt}ms・${bandwidth.name}`, rtt, bps: bandwidth.bitsPerSecond })));

export function 帯域を読む(値) {
    if (値 == null || 値 === '' || 値 === 'unlimited' || 値 === '0') return 0;
    const 一致 = /^(\d+(?:\.\d+)?)(k|m)?bps$/i.exec(値);
    if (!一致) throw new Error(`帯域は 1mbps・512kbps・unlimited の形で指定してください: ${値}`);
    const 倍率 = { k: 1_000, m: 1_000_000 }[一致[2]?.toLowerCase()] ?? 1;
    return Math.round(Number(一致[1]) * 倍率);
}

// 一方向の流れ。到着から片道の遅れの後、帯域で決まる送出時間を順番に積んで書き出す。
export class 遅延経路 {
    constructor(書き先, 片道ms, bps, 読み元) {
        this.書き先 = 書き先;
        this.片道ms = 片道ms;
        this.bps = bps;
        this.読み元 = 読み元;
        this.待機量 = 0;
        this.上限 = bps > 0 ? (書き先?.writableHighWaterMark ?? 0) + bps * 片道ms / 8000 : Infinity;
        this.前回終了 = 0;
        this.先頭 = this.末尾 = null;
        this.時計ID = null;
        this.送出 = this.送出.bind(this);
    }
    送出予定(バイト数, 到着) {
        const 開始 = Math.max(到着 + this.片道ms, this.前回終了);
        const 送出ms = this.bps > 0 ? (バイト数 * 8 * 1000) / this.bps : 0;
        this.前回終了 = 開始 + 送出ms;
        return this.前回終了;
    }
    流す(塊) {
        this.待機量 += 塊?.length ?? 0;
        if (this.待機量 >= this.上限) this.読み元.pause();
        const 項目 = { 塊, 予定: this.送出予定(塊?.length ?? 0, performance.now()), 次: null };
        if (this.末尾) {
            this.末尾.次 = 項目;
            this.末尾 = 項目;
            return;
        }
        this.先頭 = this.末尾 = 項目;
        this.送出();
    }
    送出() {
        this.時計ID = null;
        while (this.先頭) {
            if (this.書き先.destroyed) return;
            if (this.書き先.writableNeedDrain) {
                this.読み元.pause();
                this.書き先.once('drain', this.送出);
                return;
            }
            const { 塊, 予定, 次 } = this.先頭;
            const 残り = 予定 - performance.now();
            if (残り > 0) {
                this.時計ID = setTimeout(this.送出, Math.ceil(残り));
                return;
            }
            this.先頭 = 次;
            if (!次) this.末尾 = null;
            if (塊 === null) this.書き先.end();
            else {
                this.待機量 -= 塊.length;
                this.書き先.write(塊);
                if (this.待機量 < this.上限 && this.読み元?.isPaused()) this.読み元.resume();
            }
        }
    }
    破棄() {
        clearTimeout(this.時計ID);
        this.書き先.off('drain', this.送出);
        this.先頭 = this.末尾 = null;
    }
}

export function 中継を開始({ listen, host = '127.0.0.1', targetHost, targetPort, rtt = 0, bps = 0, ログ = () => {} }) {
    const 片道 = rtt / 2;
    const 接続一覧 = new Set();
    const 受付 = net.createServer({ allowHalfOpen: true }, 利用者 => {
        利用者.setNoDelay(true);
        const サーバー = net.connect({ host: targetHost, port: targetPort, allowHalfOpen: true });
        for (const 端 of [利用者, サーバー]) { 接続一覧.add(端); 端.on('close', () => 接続一覧.delete(端)); }
        サーバー.setNoDelay(true);
        const 上り = new 遅延経路(サーバー, 片道, bps, 利用者);
        const 下り = new 遅延経路(利用者, 片道, bps, サーバー);
        利用者.on('data', 塊 => { 受付.数.上り回数++; 受付.数.上り量 += 塊.length; 上り.流す(塊); });
        サーバー.on('data', 塊 => { 受付.数.下り回数++; 受付.数.下り量 += 塊.length; 下り.流す(塊); });
        // 片側の送信終了も同じ経路で遅延させ、反対方向の応答は最後まで受け取る。
        利用者.on('end', () => 上り.流す(null));
        サーバー.on('end', () => 下り.流す(null));
        for (const [甲, 乙, 受信経路] of [[利用者, サーバー, 下り], [サーバー, 利用者, 上り]]) {
            甲.on('error', 誤り => { ログ(`接続を閉じました: ${誤り.message}`); 乙.destroy(); });
            甲.on('close', () => {
                受信経路.破棄();
                if (!甲.readableEnded || !甲.writableFinished) 乙.destroy();
            });
        }
    });
    // 通った量を数える(暗号化したままのバイト数。通信方式によらず比べられる)。
    受付.数 = { 上り回数: 0, 上り量: 0, 下り回数: 0, 下り量: 0 };
    受付.数を戻す = () => { 受付.数 = { 上り回数: 0, 上り量: 0, 下り回数: 0, 下り量: 0 }; };
    // 閉じるときは、ブラウザーが保ったままの接続(WebSocket など)も切る。server.close() だけでは終わらない。
    受付.閉じる = () => new Promise(resolve => {
        受付.close(() => resolve());
        for (const 端 of 接続一覧) 端.destroy();
    });
    return new Promise((resolve, reject) => {
        受付.once('error', reject);
        受付.listen(listen, host, () => resolve(受付));
    });
}

export function 条件を読む(名前) {
    const 条件 = 条件一覧.find(項目 => 項目.名前 === 名前);
    if (!条件) throw new Error(`条件の名前が一覧にありません: ${名前}`);
    return 条件;
}

export function 引数を読む(引数) {
    const 値 = Object.create(null);
    for (let i = 0; i < 引数.length; i += 2) {
        if (!引数[i].startsWith('--') || 引数[i + 1] == null) throw new Error(`引数を確認してください: ${引数[i]}`);
        値[引数[i].slice(2)] = 引数[i + 1];
    }
    return 値;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
    const 値 = 引数を読む(process.argv.slice(2));
    let rtt = Number(値.rtt ?? 0), bps = 帯域を読む(値.bandwidth);
    if (値.condition) {
        ({ rtt, bps } = 条件を読む(値.condition));
    }
    const [targetHost, targetPort] = (値.target ?? '').split(/:(?=\d+$)/);
    if (!値.listen || !targetHost || !targetPort || !Number.isFinite(rtt) || rtt < 0) {
        throw new Error('--listen <ポート> --target <ホスト:ポート> と、--rtt <ミリ秒> --bandwidth <帯域> または --condition <名前> を指定してください。');
    }
    await 中継を開始({ listen: Number(値.listen), targetHost, targetPort: Number(targetPort), rtt, bps, ログ: console.error });
    console.log(`中継を開始しました: 127.0.0.1:${値.listen} → ${targetHost}:${targetPort}  往復の遅れ ${rtt}ms  帯域 ${bps ? bps / 1_000_000 + 'Mbps' : '制限なし'}`);
}
