const { readFile } = require('node:fs/promises');
const { test, expect } = require('@playwright/test');

const demoCode = '010460000000000021DEMO000000001';
const demoVsd = '0000-0000-0000-0000-0000-0000-0000-0001';
const rejectedValue = 'invalid-row';

test.beforeEach(async ({ page }) => {
  page.on('pageerror', error => console.error('Browser error:', error.message));
  page.on('console', message => { if (message.type() === 'error') console.error('Browser console:', message.text()); });
});

test('bulk TXT processes a valid code and downloads the rejected row', async ({ page }) => {
  await page.goto('/console?operation=true-api.code-info-bulk');
  await expect(page.getByText('Локальная симуляция.', { exact: true })).toBeVisible();

  // The attachment button becomes functional once the Blazor component has loaded its JS module.
  const attach = page.getByRole('button', { name: 'Выбрать TXT-файл' });
  let chooser;
  await expect(async () => {
    [chooser] = await Promise.all([
      page.waitForEvent('filechooser', { timeout: 1_000 }),
      attach.click({ timeout: 1_000 }),
    ]);
  }).toPass({ timeout: 15_000 });
  await chooser.setFiles({
    name: 'mock-bulk.txt',
    mimeType: 'text/plain',
    buffer: Buffer.from(`${demoCode}\n${rejectedValue}\n`),
  });

  const job = page.locator('.bulk-job').filter({ hasText: 'mock-bulk.txt' });
  await expect(job).toContainText('Состояние: готово. Обработано 1 кодов; найдено 1');
  await job.getByRole('button', { name: 'Пропущенные строки', exact: true }).click();
  const rejectedRow = job.getByText(/^Строка 2:/);
  await expect(rejectedRow).toContainText(rejectedValue);

  const [download] = await Promise.all([
    page.waitForEvent('download'),
    job.getByRole('link', { name: 'Скачать пропущенные строки' }).click(),
  ]);
  const lines = (await readFile(await download.path(), 'utf8')).trim().split(/\r?\n/);
  expect(lines).toEqual([await rejectedRow.innerText()]);
  expect(lines[0]).not.toContain(demoCode);
});

test('saved code opens its VSD in Mercury and returns to the same history entry', async ({ page }) => {
  await page.goto('/console?code=' + demoCode);
  await expect(page.getByText('Локальная симуляция.', { exact: true })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Информация получена', exact: true })).toBeVisible();

  await page.goto('/history');
  const entry = page.getByRole('link', { name: 'Запрос по коду маркировки', exact: true }).first();
  const historyUrl = new URL(await entry.getAttribute('href'), page.url());
  // Keep the selected ID stable if the interactive list refreshes after prerender.
  await page.locator(`a.history-operation-link[href="${historyUrl.pathname + historyUrl.search + historyUrl.hash}"]`).click();
  await expect(page).toHaveURL(historyUrl.href);

  const detail = page.locator('#history-detail');
  const vsd = detail.getByRole('button', { name: demoVsd, exact: true });
  await expect(async () => {
    if (new URL(page.url()).pathname === '/history') {
      await vsd.click({ timeout: 1_000 });
    }
    await expect(page).toHaveURL(url => url.pathname === '/console' && url.searchParams.get('vsd') === demoVsd,
      { timeout: 2_000 });
  }).toPass({ timeout: 15_000 });
  await expect(page.getByRole('heading', { name: 'Сведения о ВСД' })).toBeVisible();
  await expect(page.getByRole('textbox', { name: 'УИД ВСД' })).toHaveValue(demoVsd);
  await expect(page.getByText('Масло сливочное (тестовый пример)', { exact: true })).toBeVisible();

  await page.getByRole('button', { name: 'Назад к запросу кодов' }).click();
  await expect(page).toHaveURL(url => url.pathname === historyUrl.pathname && url.search === historyUrl.search);
  await expect(vsd).toBeVisible();
});


test('package preview renders only the opened composition', async ({ page }) => {
  await page.goto('/package-aggregation');
  const rows = Array.from({ length: 10_000 }, (_, i) =>
    '010460000000000021' + String(i).padStart(10, '0') + ' ' + String(Math.floor(i / 100) + 1).padStart(18, '0'));
  const editor = page.locator('#package-text-input');
  await expect(editor).toBeEditable();
  await editor.evaluate((element, value) => {
    element.value = value;
    element.dispatchEvent(new Event('input', { bubbles: true }));
  }, rows.join('\n'));
  const check = page.getByRole('button', { name: 'Проверить строки', exact: true });
  const packages = page.locator('.package-composition');
  await expect(async () => {
    if (await packages.count() === 0) await check.click();
    await expect(packages).toHaveCount(100, { timeout: 1_500 });
  }).toPass();
  await expect(packages.locator('tbody tr')).toHaveCount(0);
  await packages.first().getByRole('button').first().click();
  await expect(packages.locator('tbody tr')).toHaveCount(100);
  await expect(packages.first().locator('tbody tr').first()).toContainText('0104600000000000210000000000');
});

test('console sends the current editor value and opens HTTP details on demand', async ({ page }) => {
  await page.goto('/console?code=' + demoCode);
  await expect(page.getByRole('heading', { name: 'Информация получена', exact: true })).toBeVisible();
  const editor = page.locator('#code-text-input');
  await editor.fill('invalid');
  await page.locator('.execute-button').click();
  await expect(page.locator('.editor [role="alert"]').first()).toBeVisible();
  await editor.fill(demoCode);
  await page.locator('.execute-button').click();
  await expect(page.locator('.editor [role="alert"]')).toHaveCount(0);
  await page.getByRole('button', { name: 'Технический' }).click();
  const exchanges = page.locator('.exchange-section');
  const details = exchanges.first().getByRole('button');
  await expect(details).toBeVisible();
  await expect(exchanges.locator('pre')).toHaveCount(0);
  await details.click();
  await expect(exchanges.first().locator('pre').first()).toBeVisible();
});


test('transformation keeps a large edit in the browser until validation', async ({ page }) => {
  const frames = [];
  page.on('websocket', socket => socket.on('framesent', ({ payload }) => frames.push(Buffer.byteLength(payload))));
  await page.goto('/package-transformation');
  await expect(page.locator('#package-text-input')).toBeEditable();
  const check = page.getByRole('button', { name: 'Проверить строки', exact: true });
  const editor = page.locator('#package-text-input');
  await expect(async () => {
    await check.click();
    await expect(page.getByText('Добавьте хотя бы одну строку.')).toBeVisible({ timeout: 1_500 });
  }).toPass();
  const lines = Array.from({ length: 10_000 }, (_, i) =>
    '010460000000000021' + String(i).padStart(10, '0') + ' 000000000000000001');
  await editor.evaluate((element, value) => {
    element.value = value;
    element.dispatchEvent(new Event('input', { bubbles: true }));
  }, lines.join('\n'));
  await editor.press('End');
  await editor.press('Backspace');
  await editor.press('2');
  expect(Math.max(0, ...frames)).toBeLessThan(16_384);
  await check.click();
  await expect(page.getByText('За один раз допускается не более 1000 строк.')).toBeVisible();
});
