import {readFile} from "node:fs/promises";
import {after} from "node:test";
import {createRequire} from "node:module";

// 起動は試験ファイルごとに一度。newPage は呼び出しごとに独立したブラウザーコンテキストを作る。
export function managerTestPages(){
    const entry=process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY;
    const executablePath=process.env.SEAMLESS_TEST_CHROME_EXECUTABLE;
    if(!entry||!executablePath)throw new Error("Explicit owned Playwright and browser paths are required.");
    let opening;
    after(async()=>{await (await opening)?.close();});
    // 絞り込みで対象が0件のファイルではブラウザーも起動しない。
    return async options=>{
        opening??=createRequire(entry)(entry).chromium.launch({executablePath,headless:true,args:[
            "--no-first-run","--no-default-browser-check","--disable-extensions","--disable-background-networking"
        ]});
        const browser=await opening;
        return browser.newPage(options);
    };
}

export const assets=new URL("../Seamless/Database/Server/wwwroot/_content/Seamless.Management.Components/",import.meta.url);
export async function loadEditorPage(page){
    const origin="https://manager.test/";
    await page.route(origin+"**",route=>{
        const name=route.request().url().slice(origin.length);
        if(!name)return route.fulfill({contentType:"text/html",body:"<!doctype html>"});
        if(!/^[a-z-]+\.js$/.test(name))return route.abort();
        return readFile(new URL(name,assets)).then(body=>route.fulfill({contentType:"text/javascript",body}));
    });
    await page.goto(origin);
}
