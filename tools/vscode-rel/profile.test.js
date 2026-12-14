'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const { register } = require('./profile');
function harness(t, enabled) {
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'seamless-profile-'));
    const server = path.join(directory, 'Server');
    const marker = path.join(server, 'Seamless.Database.targets');
    if (enabled) {
        fs.mkdirSync(server);
        fs.writeFileSync(marker, '');
    }
    t.after(() => {
        if (enabled) {
            fs.unlinkSync(marker);
            fs.rmdirSync(server);
        }
        fs.rmdirSync(directory);
    });
    const settings = { buildConfiguration: 'Debug-O0', compilerOptimization: 'Default' };
    const result = { settings, writes: [], options: [], inputs: [] };
    const subscribe = () => ({ dispose() {} });
    const status = { show() { result.shown = true; }, hide() { result.shown = false; } };
    result.status = status;
    const folder = { uri: { scheme: 'file', fsPath: directory }, name: '販売管理' };
    register({
        commands: {
            executeCommand(_, key, value) { result.enabled = value; },
            registerCommand(name, handler) { result.select = handler; return subscribe(); }
        },
        window: {
            createStatusBarItem() { return status; },
            onDidChangeActiveTextEditor: subscribe,
            async showQuickPick(items) {
                result.options.push(items.map(item => item.label));
                const value = result.inputs.shift();
                return items.find(item => item.label === value);
            }
        },
        workspace: {
            workspaceFolders: [folder],
            onDidChangeConfiguration: subscribe,
            onDidChangeWorkspaceFolders: subscribe,
            createFileSystemWatcher() { return { onDidCreate: subscribe, onDidDelete: subscribe }; },
            getConfiguration(section, uri) {
                assert.equal(section, 'seamless');
                assert.equal(uri, folder.uri);
                return {
                    get(key) { return settings[key]; },
                    async update(key, value, scope) {
                        result.writes.push([key, value, scope]);
                        settings[key] = value;
                    }
                };
            }
        },
        StatusBarAlignment: { Left: 1 }, ConfigurationTarget: { Workspace: 2 }
    }, { extension: { packageJSON: require('./package.json') }, subscriptions: [] });
    return result;
}
test('1 回の選択で Server と Client の共有設定を保存し、現在の値を表示する', async t => {
    const ui = harness(t, true);
    assert.equal(ui.shown, true);
    assert.equal(ui.enabled, true);
    assert.match(ui.status.text, /Debug-O0.*Default/);
    ui.inputs.push('Release-O2', 'Off');
    await ui.select();
    assert.deepEqual(ui.options, [
        ['Debug-O0', 'Debug-O1', 'Debug-O2', 'Debug-O3', 'Release-O0', 'Release-O1', 'Release-O2', 'Release-O3'],
        ['Default', 'On', 'Off']
    ]);
    assert.deepEqual(ui.writes, [['buildConfiguration', 'Release-O2', 2], ['compilerOptimization', 'Off', 2]]);
    assert.match(ui.status.text, /Release-O2.*Off/);
});
test('2 回目の選択を取り消しても最初の値だけ保存されない', async t => {
    const ui = harness(t, true);
    ui.inputs.push('Debug-O3');
    await ui.select();
    assert.deepEqual(ui.writes, []);
});
test('開発ソリューション以外では表示せず設定も変更しない', async t => {
    const ui = harness(t, false);
    assert.equal(ui.shown, false);
    assert.equal(ui.enabled, false);
    await ui.select();
    assert.deepEqual(ui.options, []);
    assert.deepEqual(ui.writes, []);
});
