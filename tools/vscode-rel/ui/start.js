// ソリューションが開かれていないときの案内。押した操作を拡張へ伝える。
const ide = acquireVsCodeApi();
document.addEventListener('click', event => {
    const button = event.target.closest('button[data-command]');
    if (button) {
        ide.postMessage({ type: 'start', command: button.dataset.command, root: button.dataset.root });
    }
});
