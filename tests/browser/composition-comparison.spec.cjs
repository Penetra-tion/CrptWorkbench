const { readFile } = require('node:fs/promises');
const { test, expect } = require('@playwright/test');

test('uploads mixed codes, shows a moved unit, and exports the complete temporary report', async ({ page }) => {
  const box = '000000000000000201';
  const unit = '04600000000000TREE000000002';
  await page.goto('/operations');
  await page.getByRole('link', { name: /Сверка состава БД/ }).click();
  await expect(page.getByRole('textbox', { name: 'Коды единиц и упаковок' })).toBeEditable();
  await page.locator('input[type=file]').setInputFiles({
    name: 'composition.txt', mimeType: 'text/plain', buffer: Buffer.from(box + '\n' + unit)
  });
  await expect(page.getByRole('heading', { name: 'Сверка завершена' })).toBeVisible();
  await expect(page.getByText('Входных кодов: 2.', { exact: false })).toBeVisible();
  await page.getByLabel('Результат проверки').selectOption({ label: 'Разный родитель' });
  await page.getByRole('button', { name: new RegExp(box + '.*Разный родитель') }).click();
  const row = page.getByRole('row').filter({ hasText: unit });
  await expect(row).toHaveCount(1);
  await expect(row).toContainText('046000000000000202');
  await expect(row).toContainText('046000000000000201');

  const [download] = await Promise.all([
    page.waitForEvent('download'), page.getByRole('link', { name: 'Скачать полный CSV' }).click()
  ]);
  const csv = await readFile(await download.path(), 'utf8');
  expect(csv).toContain('Разный родитель');
  expect(csv).toContain('Совпадает');
  await page.reload();
  await expect(page.getByRole('heading', { name: 'Сверка завершена' })).toBeVisible();
  const other = await page.context().newPage();
  await other.goto('/composition-comparison');
  await expect(other.getByRole('textbox', { name: 'Коды единиц и упаковок' })).toBeEditable();
  await other.close();
});
