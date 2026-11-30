const { randomUUID } = require('node:crypto');
const { test: base, expect } = require('@playwright/test');

// These cases deliberately close application windows. Give each its own browser
// so Edge shutting down an empty process cannot invalidate another case's fixture.
const test = base.extend({
  context: async ({ playwright, baseURL }, use) => {
    const browser = await playwright.chromium.launch({ channel: process.env.PLAYWRIGHT_CHROMIUM_CHANNEL || undefined });
    const context = await browser.newContext({ baseURL });
    try { await use(context); } finally { await context.close(); await browser.close(); }
  },
});

const demoCode = '010460000000000021DEMO000000001';
const bulkUrl = '/console?operation=true-api.code-info-bulk';

async function upload(page, fileId, file) {
  let chooser;
  await expect(async () => {
    [chooser] = await Promise.all([
      page.waitForEvent('filechooser', { timeout: 1_000 }),
      page.locator(`#${fileId}-attach`).click({ timeout: 1_000 }),
    ]);
  }).toPass({ timeout: 15_000 });
  await chooser.setFiles(file);
}

test('tab jobs survive reload and navigation, completed jobs reopen only through history in a new tab', async ({ page: keepAlive, context }) => {
  test.setTimeout(90_000);
  // Keep the runner-owned blank page alive while closing application tabs.
  // Headless Edge can otherwise exit before the next test creates its context.
  await keepAlive.goto('about:blank');
  const page = await context.newPage();
  const fileName = `session-${randomUUID()}.txt`;
  await page.goto(bulkUrl);
  await expect(page.getByText('Задания этой вкладки и незавершённые задания.', { exact: true })).toBeVisible();
  await upload(page, 'code-file-input', { name: fileName, mimeType: 'text/plain', buffer: Buffer.from(demoCode + '\ninvalid-row\n') });
  const job = page.locator('.bulk-job').filter({ hasText: fileName });
  await expect(job).toContainText('Состояние: готово. Обработано 1 кодов; найдено 1');
  await page.reload();
  await expect(job).toBeVisible();
  await page.goto('/operations');
  await page.goto(bulkUrl);
  await expect(job).toBeVisible();

  // Browsers copy sessionStorage into an opener-created tab, unlike context.newPage().
  const popupPromise = page.waitForEvent('popup');
  await page.evaluate(url => window.open(url, '_blank'), bulkUrl);
  const popup = await popupPromise;
  await expect(popup.getByText('Задания этой вкладки и незавершённые задания.', { exact: true })).toBeVisible();
  await expect(popup.locator('.bulk-job').filter({ hasText: fileName })).toHaveCount(0);
  await popup.close();

  const other = await context.newPage();
  await other.goto(bulkUrl);
  await expect(other.getByText('Задания этой вкладки и незавершённые задания.', { exact: true })).toBeVisible();
  await expect(other.locator('.bulk-job').filter({ hasText: fileName })).toHaveCount(0);
  await page.close();
  await other.goto('/history?tab=jobs');
  await other.getByRole('link', { name: fileName, exact: true }).click();
  const saved = other.locator('.bulk-job').filter({ hasText: fileName });
  await expect(saved).toContainText('Состояние: готово. Обработано 1 кодов; найдено 1');
  await saved.getByRole('button', { name: 'Пропущенные строки', exact: true }).click();
  await expect(saved.getByText(/^Строка 2:/)).toContainText('invalid-row');
  const download = other.waitForEvent('download');
  await saved.getByRole('link', { name: 'Скачать пропущенные строки' }).click();
  expect((await download).suggestedFilename()).toBeTruthy();
  await other.goto(bulkUrl);
  await expect(other.getByText('Задания этой вкладки и незавершённые задания.', { exact: true })).toBeVisible();
  await expect(other.locator('.bulk-job').filter({ hasText: fileName })).toHaveCount(0);
});

test('a new tab adopts unfinished tree jobs and retains them after completion until tab closes', async ({ page: keepAlive, context }) => {
  test.setTimeout(120_000);
  await keepAlive.goto('about:blank');
  const page = await context.newPage();
  const fileName = `unfinished-${randomUUID()}.txt`;
  await page.goto('/console?operation=true-api.aggregation-tree');
  await expect(page.getByText('Задания этой вкладки и незавершённые задания.', { exact: true })).toBeVisible();
  await upload(page, 'aggregation-source-file', { name: fileName, mimeType: 'text/plain', buffer: Buffer.from(demoCode + '\n') });
  await expect(page.locator('.aggregation-job').filter({ hasText: fileName })).toContainText('Готово к запуску');
  const next = await context.newPage();
  await page.close();
  await next.goto('/console?operation=true-api.aggregation-tree');
  const restored = next.locator('.aggregation-job').filter({ hasText: fileName });
  await expect(restored).toContainText('Готово к запуску');
  await restored.getByRole('button', { name: 'Запустить', exact: true }).click();
  await expect(restored).toContainText('Завершено', { timeout: 60_000 });
  await next.reload();
  await expect(restored).toContainText('Завершено');
  const fresh = await context.newPage();
  await next.close();
  await fresh.goto('/console?operation=true-api.aggregation-tree');
  await expect(fresh.getByText('Задания этой вкладки и незавершённые задания.', { exact: true })).toBeVisible();
  await expect(fresh.locator('.aggregation-job').filter({ hasText: fileName })).toHaveCount(0);
  await fresh.goto('/history?tab=jobs');
  await fresh.getByRole('link', { name: fileName, exact: true }).click();
  await expect(fresh.locator('.aggregation-job').filter({ hasText: fileName })).toContainText('Завершено');
  await fresh.getByRole('link', { name: 'Вернуться к текущим заданиям', exact: true }).click();
  await expect(fresh.getByText('Задания этой вкладки и незавершённые задания.', { exact: true })).toBeVisible();
  await expect(fresh.locator('.aggregation-job').filter({ hasText: fileName })).toHaveCount(0);
});
