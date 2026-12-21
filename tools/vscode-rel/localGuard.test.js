'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { checkLocalWorkspace } = require('./localGuard');

test('ローカル file:// ワークスペースは許可される', () => {
    const result = checkLocalWorkspace({
        env: { remoteName: undefined },
        workspace: { workspaceFolders: [{ uri: { scheme: 'file', fsPath: 'G:\\Work\\App' } }] }
    });
    assert.equal(result.allowed, true);
    assert.equal(result.reason, undefined);
});

test('ワークスペース未選択でも remoteName がなければローカル判定を通過する', () => {
    const result = checkLocalWorkspace({
        env: { remoteName: '' },
        workspace: { workspaceFolders: undefined }
    });
    assert.equal(result.allowed, true);
});

test('WSL・SSH・Dev Containers のリモート環境は拒否し理由を返す', () => {
    for (const remoteName of ['wsl', 'ssh-remote', 'dev-container', 'codespaces']) {
        const result = checkLocalWorkspace({
            env: { remoteName },
            workspace: { workspaceFolders: [{ uri: { scheme: 'vscode-remote' } }] }
        });
        assert.equal(result.allowed, false);
        assert.match(result.reason, /ローカル専用/);
        assert.match(result.reason, new RegExp(remoteName));
    }
});

test('remoteName が空でも非 file スキームのワークスペースは拒否する', () => {
    const result = checkLocalWorkspace({
        env: {},
        workspace: { workspaceFolders: [{ uri: { scheme: 'vscode-vfs' } }] }
    });
    assert.equal(result.allowed, false);
    assert.match(result.reason, /vscode-vfs/);
});
