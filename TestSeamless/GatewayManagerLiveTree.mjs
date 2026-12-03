import { createRequire } from 'node:module';
import { createInterface } from 'node:readline/promises';

const entry = process.env.SEAMLESS_TEST_PLAYWRIGHT_ENTRY;
const { chromium } = createRequire(entry)(entry);
const input = createInterface({ input: process.stdin });
const lines = input[Symbol.asyncIterator]();
const browser = await chromium.launch({
  executablePath: process.env.SEAMLESS_TEST_CHROME_EXECUTABLE,
  headless: true,
  args: ['--no-first-run', '--no-default-browser-check', '--disable-extensions'],
});
const page = await browser.newPage({locale:'ja-JP'});
try {
  const launch = await lines.next();
  await page.goto(launch.value);
  await page.locator('[data-interactive-ready="true"]').waitFor({ timeout: 30000 });
  const orders = page.locator('[data-db-tree]').getByText('Orders', { exact: true });
  if (await orders.count()) throw new Error('Orders already exists before COMMIT');
  process.stdout.write('ready\n');
  await orders.first().waitFor({ state: 'attached', timeout: 120000 });
  process.stdout.write('orders\n');
  const instruction = await lines.next();
  if (instruction.value !== 'apply') throw new Error('Missing apply request');
  await page.getByRole('button', { name: 'C# 下書きを確認' }).click();
  await page.getByRole('button', { name: 'C# 下書きを適用' }).click();
  await page.getByRole('status').filter({ hasText: '適用済み' }).waitFor({timeout:120000});
  process.stdout.write('applied\n');
  const committed = await lines.next();
  if (committed.value !== 'committed') throw new Error('Missing SQL commit');
  const table = orders.first();
  for (const branch of await table.locator('xpath=ancestor::*[@data-tree-children]').all()) {
    const expand = branch.locator('xpath=preceding-sibling::*[1]').locator('button.枝の開閉');
    if (await branch.getAttribute('hidden') !== null) {
      await expand.click();
      await branch.waitFor({state:'visible'});
    }
  }
  await table.click();
  const details = page.locator('.公開対象文書:visible .対象情報');
  await details.getByText('C# での書き込み方式', {exact:true}).waitFor({state:'visible'});
  await details.getByText('行操作（Table）', {exact:true}).waitFor({state:'visible'});
  const grid = page.locator('main table.データ表:visible');
  const heading = grid.getByText('Total', {exact:true}).locator('xpath=ancestor::th');
  await heading.waitFor({state:'visible'});
  const index = await heading.evaluate(cell => cell.cellIndex);
  const value = await grid.locator('tbody tr').first().locator('td').nth(index).locator('input').inputValue();
  if (value !== '7') throw new Error('Total: expected 7, received ' + JSON.stringify(value));
  await grid.getByText('Note', {exact:true}).waitFor({state:'visible'});
} catch (error) {
  console.error(await page.locator('main input.セル入力').evaluateAll(inputs => inputs.map(input=>[input.ariaLabel,input.value])));
  console.error(await page.locator('main').allInnerTexts());
  throw error;
} finally {
  input.close();
  await browser.close();
}
