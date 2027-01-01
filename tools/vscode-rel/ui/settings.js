// 次に開いたときも同じにする画面の切り替え。IDE 側に保存する。
import { IDE } from './host.js';

export async function 覚えた値(名, 初期) {
    const 全部 = await IDE('recall');
    return 全部?.[名] ?? 初期;
}
export const 覚える = (名, 値) => IDE('remember', { name: 名, value: 値 });
