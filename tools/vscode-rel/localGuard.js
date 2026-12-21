'use strict';

/**
 * VS Code の実行形態がローカル（この PC 上の file:// ワークスペース）かを判定する。
 * WSL / Remote SSH / Dev Containers 等のリモート環境では管理機能を無効化する（D11）。
 */
function checkLocalWorkspace(vscode) {
    const remoteName = vscode && vscode.env ? vscode.env.remoteName : undefined;
    if (typeof remoteName === 'string' && remoteName.length > 0) {
        return {
            allowed: false,
            reason: 'SeamlessDB の開発・管理機能はローカル専用です。'
                + `リモート環境（${remoteName}）では未対応のため、ローカルでフォルダーを開いてください。`
        };
    }
    const folders = vscode && vscode.workspace ? vscode.workspace.workspaceFolders : undefined;
    if (Array.isArray(folders)) {
        const nonLocal = folders.find(folder => !folder || !folder.uri || folder.uri.scheme !== 'file');
        if (nonLocal) {
            const scheme = nonLocal && nonLocal.uri ? nonLocal.uri.scheme : 'unknown';
            return {
                allowed: false,
                reason: 'SeamlessDB の開発・管理機能はローカル専用です。'
                    + `非ローカルのワークスペース（${scheme}）では未対応のため、ローカルでフォルダーを開いてください。`
            };
        }
    }
    return { allowed: true, reason: undefined };
}

module.exports = { checkLocalWorkspace };
