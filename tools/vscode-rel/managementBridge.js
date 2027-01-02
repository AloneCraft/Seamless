'use strict';
const { spawn } = require('node:child_process');
const path = require('node:path');

/**
 * .NET の `ide-management-bridge` (stdio JSON-Lines) へ接続する薄いクライアント。
 * DB 管理ロジックは .NET 側に集約し、JS 側では要求・応答の受け渡しだけを行う（D7）。
 */
class ManagementBridgeClient {
    constructor(serverDll, solutionRoot, options = {}) {
        this.serverDll = serverDll;
        this.solutionRoot = solutionRoot;
        this.spawnFn = options.spawn || spawn;
        // VS Code が終わっても、受け付けた要求を最後まで続ける。続けないと、作りかけのファイルが残る。
        this.detached = options.detached ?? false;
        this.process = null;
        this.buffer = '';
        this.sequence = 0;
        this.pending = new Map();
        this.disposed = false;
    }
    ensureStarted() {
        if (this.disposed) {
            throw new Error('ManagementBridgeClient は破棄済みです。');
        }
        if (this.process) {
            return;
        }
        const args = [this.serverDll, 'ide-management-bridge'];
        if (this.solutionRoot) {
            args.push('--solution', this.solutionRoot);
        }
        const child = this.spawnFn('dotnet', args, {
            cwd: path.dirname(this.serverDll),
            stdio: ['pipe', 'pipe', 'pipe'],
            windowsHide: true,
            detached: this.detached
        });
        this.process = child;
        child.stdout.setEncoding('utf8');
        this.buffer = '';
        // 起動できないときの理由は、標準エラーに出る。最後の部分だけを取っておく。
        let reason = '';
        child.stderr?.setEncoding('utf8');
        child.stderr?.on('data', text => { reason = (reason + text).slice(-2000); });
        child.stdout.on('data', chunk => this.onData(chunk));
        // 終わった後は、次の要求で起動し直す。
        const stopped = error => {
            if (this.process === child) {
                this.process = null;
                this.failAll(error);
            }
        };
        child.on('error', error => stopped(error.code === 'ENOENT' ? new Error('dotnet を起動できません。.NET 10 SDK が入っているか確かめてください。') : error));
        // 標準エラーを読み終えてから知らせる。
        child.on('close', code => {
            stopped(new Error(`DB の管理プログラムが終了しました (code=${code ?? 'unknown'})。${reason.trim()}`));
        });
    }
    onData(chunk) {
        this.buffer += chunk;
        while (true) {
            const newline = this.buffer.indexOf('\n');
            if (newline < 0) {
                break;
            }
            const line = this.buffer.slice(0, newline).trim();
            this.buffer = this.buffer.slice(newline + 1);
            if (!line) {
                continue;
            }
            let message;
            try {
                message = JSON.parse(line);
            } catch (error) {
                this.failAll(new Error(`ide-management-bridge の応答を解析できません: ${error.message}`));
                return;
            }
            const entry = this.pending.get(message.id);
            if (!entry) {
                continue;
            }
            if (message.progress !== undefined) {
                entry.progress?.(message.progress);
                continue;
            }
            this.pending.delete(message.id);
            if (message.ok) {
                entry.resolve(message.result);
            } else {
                const err = new Error(message.message || message.errorCode || '管理要求に失敗しました。');
                err.code = message.errorCode || 'Error';
                entry.reject(err);
            }
        }
    }
    failAll(error) {
        for (const entry of this.pending.values()) {
            entry.reject(error);
        }
        this.pending.clear();
    }
    /**
     * target は 'production'(運用用)または 'development'(開発用)。省略時は開発用。
     * options.progress は進み具合の文を受け取る関数。options.token は VS Code の CancellationToken で、
     * 取り消すと .NET 側へ中止を伝え、後片付けが終わってから code が 'Cancelled' のエラーになる。
     */
    request(method, params, target, options = {}) {
        this.ensureStarted();
        const id = String(++this.sequence);
        const payload = { id, method, params, target };
        let watch;
        return new Promise((resolve, reject) => {
            this.pending.set(id, { resolve, reject, progress: options.progress });
            this.process.stdin.write(JSON.stringify(payload) + '\n', 'utf8', error => {
                if (error && this.pending.has(id)) {
                    this.pending.delete(id);
                    reject(error);
                }
            });
            const cancel = () => this.pending.has(id) && this.request('cancel', { id }).catch(() => { });
            if (options.token?.isCancellationRequested) {
                cancel();
            } else {
                watch = options.token?.onCancellationRequested(cancel);
            }
        }).finally(() => watch?.dispose());
    }
    dispose() {
        this.disposed = true;
        const child = this.process;
        this.process = null;
        this.failAll(new Error('ManagementBridgeClient を終了しました。'));
        if (child) {
            try {
                child.stdin.end();
            } catch {
            }
            try {
                child.kill();
            } catch {
            }
        }
    }
}

module.exports = { ManagementBridgeClient };
