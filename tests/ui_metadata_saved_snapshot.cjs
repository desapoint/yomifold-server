// Actual UI regression. Requires Playwright and a running synthetic fixture
// containing one published series with 175 credits. The response delay is
// limited to the real GET details; mutation responses are never rewritten.
const { chromium } = require('playwright');
const { performance } = require('perf_hooks');
const fs = require('node:fs');
const [address, password, root, key, output] = process.argv.slice(2);
const result = { cases: [] };
(async () => {
  const browser = await chromium.launch({
    executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
    headless: true, args: ['--no-sandbox'],
  });
  const page = await browser.newPage({ viewport: { width: 1920, height: 1080 } });
  const base = address + '/api/library/roots/' + root + '/series/' + key;
  const menu = page.locator('button[aria-label="More options"]').first();
  async function open() {
    await menu.click();
    await page.locator('[role="menuitem"]').filter({ hasText: 'Edit metadata' }).click();
    // Both the legacy and paged UI are tested via real controls.
    const edit = page.getByRole('button', { name: 'Edit staff credits', exact: true });
    if (await edit.isVisible()) await edit.click();
    const lastPage = page.getByRole('button', { name: 'Last staff page', exact: true });
    if (await lastPage.isVisible() && await lastPage.isEnabled()) await lastPage.click();
    const last = page.getByLabel('Staff name 175', { exact: true });
    await last.waitFor({ state: 'visible' });
    return last;
  }
  try {
    await page.goto(address);
    await page.locator('#password').fill(password);
    await Promise.all([
      page.waitForResponse(response => response.url().endsWith('/api/session') && response.status() === 204),
      page.getByRole('button', { name: 'Sign in', exact: true }).click(),
    ]);
    await page.goto(address + '/series/' + root + '/' + key);
    for (const delay of [0, 3000]) {
      const old = await open();
      const prior = await old.inputValue();
      const expected = 'Saved staff ' + delay + ' ' + Date.now();
      await old.fill(expected);
      const routeMatch = /\/details(?:\?|$)/;
      let delayed = 0;
      const handler = async route => {
        if (route.request().method() !== 'GET') return route.continue();
        delayed++;
        const response = await route.fetch();
        if (delay) await new Promise(resolve => setTimeout(resolve, delay));
        await route.fulfill({ response });
      };
      await page.route(routeMatch, handler);
      const start = performance.now();
      await Promise.all([
        page.waitForResponse(response => response.url().includes('/metadata') &&
          response.request().method() === 'PUT' && response.status() === 200),
        page.getByRole('button', { name: 'Save details', exact: true }).click(),
      ]);
      await old.waitFor({ state: 'detached' });
      const reopened = await open();
      const immediate = await reopened.inputValue();
      await page.waitForTimeout(delay + 1000);
      const later = await reopened.inputValue();
      const server = await (await page.request.get(base + '/details?published=true')).json();
      const persisted = server.metadata.staff[174].name;
      await page.unroute(routeMatch, handler);
      result.cases.push({ delayMs: delay, delayed, prior, expected, immediate, later, persisted,
        totalCredits: server.metadata.staff.length, elapsedMs: performance.now() - start });
      fs.writeFileSync(output, JSON.stringify(result, null, 2));
      if (!delayed || immediate !== expected || later !== expected || persisted !== expected ||
          server.metadata.staff.length !== 175) throw Error('Saved snapshot stale or incomplete');
      await page.reload();
    }
  } finally {
    fs.writeFileSync(output, JSON.stringify(result, null, 2));
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
