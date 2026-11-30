const { test, expect } = require('@playwright/test');

const routes = ['/', '/operations', '/console', '/console?operation=true-api.code-info-bulk',
  '/console?operation=true-api.aggregation-tree', '/package-aggregation', '/package-transformation',
  '/code-correction', '/suz-utilisation', '/list-comparison', '/history', '/settings', '/tracex', '/special-features'];

for (const width of [320, 380, 768, 1024, 1440]) {
  test(`pages fit a ${width}px viewport`, async ({ page }, testInfo) => {
    await page.setViewportSize({ width, height: 900 });
    for (const route of routes) {
      await page.goto(route);
      await expect(page.locator('main h1')).toBeVisible();
      if (route === '/list-comparison') await expect(page.locator('.comparison-source')).toHaveCount(2);
      await page.screenshot({ path: testInfo.outputPath(route.replace(/[^a-z0-9]/gi, '_') + '.png'), fullPage: true, animations: 'disabled' });
      const layout = await page.evaluate(() => ({
        viewport: document.documentElement.clientWidth,
        width: document.documentElement.scrollWidth,
        overflow: [...document.querySelectorAll('main *')].filter(el => {
          const rect = el.getBoundingClientRect();
          return rect.width && (rect.right > innerWidth + 1 || rect.left < -1) &&
            !el.closest('.table-wrap, .bulk-result-scroll, pre, .aggregation-tree');
        }).slice(0, 8).map(el => `${el.tagName}.${el.className}`)
      }));
      expect.soft(layout.width, `${route}: ${JSON.stringify(layout)}`).toBeLessThanOrEqual(layout.viewport + 1);
    }
  });
}

for (const width of [380, 768, 1440]) {
  test(`populated results fit a ${width}px viewport in both themes`, async ({ page }, testInfo) => {
    await page.setViewportSize({ width, height: 900 });
    await page.goto('/console?code=010460000000000021DEMO000000001');
    await expect(page.getByRole('heading', { name: 'Информация получена', exact: true })).toBeVisible();
    for (const theme of ['dark', 'light']) {
      const toggle = page.getByRole('button', { name: theme === 'dark' ? 'Включить тёмную тему' : 'Включить светлую тему' });
      await expect(async () => {
        if (await page.locator('html').getAttribute('data-theme') !== theme && await toggle.count()) await toggle.click();
        await expect(page.locator('html')).toHaveAttribute('data-theme', theme, { timeout: 1_000 });
      }).toPass();
      await page.screenshot({ path: testInfo.outputPath(`code-${theme}.png`), fullPage: true, animations: 'disabled' });
      expect.soft(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    }
    await page.goto('/package-aggregation');
    await expect(page.locator('#package-text-input')).toBeEditable();
    await page.locator('#package-text-input').fill('010460000000000021DEMO000000001 000000000000000100');
    await page.getByRole('button', { name: 'Проверить строки', exact: true }).click();
    const composition = page.locator('.package-composition');
    await expect(composition).toHaveCount(1);
    await expect.soft(composition.getByRole('button').first()).toHaveAttribute('aria-expanded', 'false', { timeout: 1_000 });
    await composition.getByRole('button').first().click();
    await expect(composition.locator('tbody tr')).toHaveCount(1);
    await expect.soft(composition.getByRole('button').first()).toHaveAttribute('aria-expanded', 'true', { timeout: 1_000 });
    await page.evaluate(() => window.scrollTo(0, 0));
    await page.screenshot({ path: testInfo.outputPath('package.png'), fullPage: true, animations: 'disabled' });
    expect.soft(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    await page.goto('/list-comparison');
    for (const side of ['А', 'Б']) {
      await page.getByLabel(`Коды списка ${side}`, { exact: true }).fill('long-'.repeat(100) + '\ncommon\n' + side);
      await page.getByRole('button', { name: `Прочитать список ${side}`, exact: true }).click();
      await expect(page.getByText(`Первые 20 записей списка ${side}`, { exact: true })).toBeVisible();
    }
    await page.getByRole('button', { name: 'Сравнить списки', exact: true }).click();
    await expect(page.getByRole('heading', { name: 'Списки различаются', exact: true })).toBeVisible();
    await page.getByRole('button', { name: 'Есть в обоих: 2', exact: true }).click();
    await expect(page.locator('[data-testid="comparison-results"] tbody tr')).toHaveCount(2);
    await page.screenshot({ path: testInfo.outputPath('comparison-result.png'), fullPage: true, animations: 'disabled' });
    expect.soft(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
  });
}

test('comparison controls fit their cards and CSV header checkbox stays inline', async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1024, height: 900 });
  await page.goto('/list-comparison');
  await expect(page.locator('.comparison-source')).toHaveCount(2);
  for (const card of await page.locator('.comparison-source').all()) {
    const sizes = await card.evaluate(el => ({ width: el.clientWidth, scroll: el.scrollWidth }));
    expect.soft(sizes.scroll, 'comparison card controls').toBeLessThanOrEqual(sizes.width + 1);
  }
  const verticalGap = await page.locator('.comparison-inputs').evaluate(el =>
    el.nextElementSibling.getBoundingClientRect().top - el.getBoundingClientRect().bottom);
  expect.soft(verticalGap, 'space before comparison options').toBeGreaterThanOrEqual(12);
  await page.setViewportSize({ width: 768, height: 900 });
  const cards = await page.locator('.comparison-source').evaluateAll(elements => elements.map(el => el.getBoundingClientRect().left));
  expect.soft(cards[0], 'tablet sources use full available width').toBe(cards[1]);
  await page.getByRole('button', { name: 'Загрузить файл', exact: true }).first().click();
  await page.locator('input[type=file]').first().setInputFiles({
    name: 'a'.repeat(180) + '.csv', mimeType: 'text/csv', buffer: Buffer.from('code;extra\na;1\nb;2')
  });
  const checkbox = page.getByRole('checkbox', { name: 'Пропустить первую строку (заголовок)' });
  await expect(checkbox).toBeVisible();
  await page.screenshot({ path: testInfo.outputPath('csv.png'), fullPage: true, animations: 'disabled' });
  expect.soft(await checkbox.evaluate(el => el.getBoundingClientRect().width)).toBeLessThanOrEqual(24);
  const source = page.locator('.comparison-source').first();
  expect.soft(await source.evaluate(el => el.scrollWidth), 'long source filename stays in card')
    .toBeLessThanOrEqual(await source.evaluate(el => el.clientWidth) + 1);
});

test('short mobile pages keep navigation compact', async ({ page }) => {
  await page.setViewportSize({ width: 380, height: 1000 });
  await page.goto('/history');
  const sidebar = page.locator('.sidebar');
  const nav = page.getByRole('navigation', { name: 'Основная навигация' });
  const gap = await sidebar.evaluate(el => el.getBoundingClientRect().bottom) -
    await nav.evaluate(el => el.getBoundingClientRect().bottom);
  expect(gap).toBeLessThan(25);
});

test('utilisation field rows and action buttons align', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/suz-utilisation');
  const labels = await page.locator('.utilisation-field > label').evaluateAll(elements =>
    elements.map(el => el.getBoundingClientRect().top));
  expect(labels.length).toBe(6);
  for (let i = 0; i < labels.length; i += 2) expect.soft(labels[i], `field row ${i / 2 + 1}`).toBeCloseTo(labels[i + 1], 0);
  const load = page.getByRole('button', { name: 'Загрузить список', exact: true });
  const trace = page.getByRole('link', { name: 'Настроить базу TraceX', exact: true });
  expect.soft(await load.evaluate(el => el.getBoundingClientRect().height), 'action button height')
    .toBeCloseTo(await trace.evaluate(el => el.getBoundingClientRect().height), 0);
});

test('coarse pointer favorite buttons stay inside their picker', async ({ browser }, testInfo) => {
  const context = await browser.newContext({ viewport: { width: 380, height: 900 }, hasTouch: true });
  const page = await context.newPage();
  for (const route of ['/package-aggregation', '/package-transformation', '/code-correction', '/suz-utilisation']) {
    await page.goto(new URL(route, testInfo.project.use.baseURL).href);
    const favorite = page.locator('.product-group-favorite');
    await expect(favorite).toBeVisible();
    const sizes = await favorite.evaluate(el => ({
      width: el.getBoundingClientRect().width, height: el.getBoundingClientRect().height
    }));
    expect.soft(sizes.width, route).toBe(sizes.height);
  }
  await context.close();
});
