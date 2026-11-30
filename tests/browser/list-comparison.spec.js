const { test, expect } = require('@playwright/test');
const fs = require('node:fs/promises');

async function paste(page, side, value) {
  await page.getByLabel(`Коды списка ${side}`, { exact: true }).fill(value);
  await page.getByRole('button', { name: `Прочитать список ${side}`, exact: true }).click();
  await expect(page.getByText(`Первые 20 записей списка ${side}`, { exact: true })).toBeVisible();
}

test('local comparison counts duplicates, exports complete groups and survives navigation', async ({ page }) => {
  await page.goto('/operations');
  await page.getByRole('link', { name: /Сверка списков/ }).click();
  await expect(page.getByRole('heading', { name: 'Сверка списков', exact: true })).toBeVisible();
  await paste(page, 'А', 'a\na\nb\nc');
  await paste(page, 'Б', 'a\nb\nb\nd');
  await page.getByRole('button', { name: 'Сравнить списки', exact: true }).click();
  await expect(page.getByText('Списки различаются', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Разное количество: 2', exact: true }).click();
  await expect(page.locator('[data-testid="comparison-results"] tbody tr')).toHaveCount(2);
  await expect(page.locator('[data-testid="comparison-results"] tbody')).toContainText('a');
  const downloadPromise = page.waitForEvent('download');
  await page.getByRole('link', { name: 'Скачать CSV', exact: true }).click();
  const download = await downloadPromise;
  const text = await fs.readFile(await download.path(), 'utf8');
  expect(text).toContain('a'); expect(text).toContain('b');
  await page.reload();
  await expect(page.getByText('Списки различаются', { exact: true })).toBeVisible();
  await page.goto('/settings'); await page.goto('/list-comparison');
  await expect(page.getByText('Списки различаются', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Очистить сверку', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Сравнить списки', exact: true })).toBeVisible();
});

test('copied tab starts independent comparison; mobile view has no horizontal overflow', async ({ page, context }) => {
  await page.goto('/list-comparison');
  await paste(page, 'А', 'same'); await paste(page, 'Б', 'same');
  await page.getByRole('button', { name: 'Сравнить списки', exact: true }).click();
  await expect(page.getByText('Списки совпадают', { exact: true })).toBeVisible();
  const copiedPromise = context.waitForEvent('page');
  await page.evaluate(() => window.open('/list-comparison', '_blank'));
  const copied = await copiedPromise;
  await expect(copied.getByRole('button', { name: 'Сравнить списки', exact: true })).toBeVisible();
  await expect(copied.getByText('Списки совпадают', { exact: true })).toHaveCount(0);
  await page.setViewportSize({ width: 380, height: 800 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await copied.close();
});

test('CSV column selection and GS mode preserve counts and full paged TXT export', async ({ page }) => {
  await page.goto('/list-comparison');
  const left = page.getByRole('region', { name: 'Список А', exact: true });
  await left.getByRole('button', { name: 'Загрузить файл', exact: true }).click();
  const codes = Array.from({ length: 250 }, (_, i) => `code-${String(i).padStart(3, '0')}`);
  const csv = ['ignored,code', ...codes.map(code => `ignored,"${code}\u001dcrypto"`)].join('\r\n');
  await left.getByLabel('Файл списка А', { exact: true }).setInputFiles({ name: 'codes.csv', mimeType: 'text/csv', buffer: Buffer.from(csv) });
  await expect(left.getByText('Источник: codes.csv', { exact: true })).toBeVisible();
  await left.getByRole('combobox', { name: 'Разделитель списка А', exact: true }).selectOption(',');
  await left.getByRole('combobox', { name: 'Столбец списка А', exact: true }).selectOption('2');
  await left.getByRole('checkbox').check();
  await paste(page, 'Б', codes.join('\n'));
  await page.getByRole('combobox', { name: 'Режим сравнения', exact: true }).selectOption('BeforeGs');
  await page.getByRole('button', { name: 'Сравнить списки', exact: true }).click();
  await expect(page.getByText('Списки совпадают', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Есть в обоих: 250', exact: true }).click();
  await expect(page.locator('[data-testid="comparison-results"] tbody tr')).toHaveCount(100);
  await page.getByRole('button', { name: 'Показать следующие 100 записей', exact: true }).click();
  await expect(page.locator('[data-testid="comparison-results"] tbody tr')).toHaveCount(200);
  const downloading = page.waitForEvent('download');
  await page.getByRole('link', { name: 'Скачать TXT', exact: true }).click();
  const download = await downloading;
  const content = await fs.readFile(await download.path(), 'utf8');
  expect(content.trimEnd().split(/\r?\n/)).toEqual(codes);
  await page.reload();
  await expect(page.getByText('Без криптохвоста — часть до GS', { exact: true })).toBeVisible();
});
