// Monaco を更新したときに `npm ci && npm run build` で作り直し、ui/vendor/ の中身をコミットする。
// 画面は VS Code と Visual Studio がフォルダーからそのまま読むため、使うファイルだけを写して置く。
// 日本語の表示が入っているのは min の版だけなので、それを使う。
import { copyFileSync, mkdirSync, rmSync } from 'node:fs';
import { dirname } from 'node:path';

const from = 'node_modules/monaco-editor/min/vs/';
const to = '../ui/vendor/vs/';
rmSync('../ui/vendor', { recursive: true, force: true });
for (const file of ['loader.js', 'nls.messages.ja.js', 'editor/editor.main.js', 'editor/editor.main.css',
    'base/browser/ui/codicons/codicon/codicon.ttf', 'basic-languages/csharp/csharp.js', 'basic-languages/sql/sql.js']) {
    mkdirSync(dirname(to + file), { recursive: true });
    copyFileSync(from + file, to + file);
}
copyFileSync('node_modules/monaco-editor/LICENSE', '../ui/vendor/LICENSE.txt');
