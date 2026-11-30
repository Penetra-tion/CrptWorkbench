const { readFile } = require('node:fs/promises');
const { test, expect } = require('@playwright/test');

const canonical = '010460000000000021DEMO000000001';
const sgtin = '04600000000000DEMO000000001';

test('SGTIN lookup resolves canonical code and retains original in history', async ({ page }) => {
  await page.goto('/console?code=' + sgtin);
  await expect(page.getByRole('heading', { name: 'Информация получена', exact: true })).toBeVisible();
  await expect(page.locator('.code-result-card').first()).toContainText(canonical);
  await expect(page.locator('.code-result-card').first()).toContainText(sgtin);
  await expect(page.locator('.code-result-card').first()).toContainText('Найден после добавления 01/21');
  await page.goto('/history');
  await page.getByRole('link', { name: 'Запрос по коду маркировки', exact: true }).first().click();
  await expect(page.locator('#history-detail')).toContainText('Найден после добавления 01/21');
  await expect(page.locator('#history-detail')).toContainText(sgtin);
});

test('SGTIN TXT preserves duplicates and downloads canonical codes', async ({ page }) => {
  await page.goto('/console?operation=true-api.code-info-bulk');
  let chooser;
  await expect(async () => {
    [chooser] = await Promise.all([
      page.waitForEvent('filechooser', { timeout: 1000 }),
      page.getByRole('button', { name: 'Выбрать TXT-файл' }).click({ timeout: 1000 }),
    ]);
  }).toPass({ timeout: 15000 });
  await chooser.setFiles({ name: 'sgtin-fallback.txt', mimeType: 'text/plain', buffer: Buffer.from(`${sgtin}\n${canonical}\n${sgtin}\n`) });
  const job = page.locator('.bulk-job').filter({ hasText: 'sgtin-fallback.txt' });
  await expect(job).toContainText('Обработано 3 кодов; найдено 3');
  const link = job.getByRole('button', { name: 'Скачать КМ по выбранным фильтрам', exact: true });
  const [download] = await Promise.all([page.waitForEvent('download'), link.click()]);
  expect((await readFile(await download.path(), 'utf8')).trim().split(/\r?\n/)).toEqual([canonical, canonical, canonical]);
});

test('SGTIN aggregation tree exports canonical leaf without an alias edge', async ({ page }) => {
  await page.goto('/console?operation=true-api.aggregation-tree');
  await expect(page.locator('#aggregation-source-text')).toBeEditable();
  await page.locator('#aggregation-source-text').fill(sgtin);
  await page.getByRole('button', { name: 'Подготовить список', exact: true }).click();
  const job = page.locator('.aggregation-job').first();
  await job.getByRole('button', { name: 'Запустить', exact: true }).click();
  await expect(job.locator('[role="status"]')).toContainText('Завершено');
  await expect(job).toContainText('ошибок 0');
  await job.getByRole('button', { name: 'Открыть дерево', exact: true }).click();
  const [download] = await Promise.all([page.waitForEvent('download'), job.getByRole('button', { name: 'Скачать TXT', exact: true }).click()]);
  const contents = await readFile(await download.path(), 'utf8');
  expect(contents).toContain(canonical);
  expect(contents.split(/\r?\n/).filter(Boolean).every(line => line.split('\t')[0] === canonical)).toBeTruthy();
});
