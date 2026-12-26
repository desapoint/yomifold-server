// Exercise the actual large-credit editor, including hidden invalid draft rows,
// page navigation, custom roles, deletion and ordering across pages.
const { chromium } = require('playwright');
const { performance } = require('perf_hooks');
const fs = require('node:fs');
const [address, password, root, key, output] = process.argv.slice(2);
const result = {};
(async () => {
  const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
    headless: true, args: ['--no-sandbox'] });
  const page = await browser.newPage({ viewport: { width: 1920, height: 1080 } });
  await page.addInitScript(() => {
    window.staffTasks = [];
    new PerformanceObserver(list => list.getEntries().forEach(entry =>
      window.staffTasks.push({ start: entry.startTime, duration: entry.duration }))).observe({ entryTypes: ['longtask'] });
  });
  const session = await page.context().newCDPSession(page);
  await session.send('Performance.enable');
  const menu = page.locator('button[aria-label="More options"]').first();
  const names = page.locator('input[placeholder="Name"]');
  const api = address + '/api/library/roots/' + root + '/series/' + key;
  const details = async () => (await (await page.request.get(api + '/details?published=true')).json()).metadata;
  const open = async () => {
    await menu.click();
    await page.locator('[role="menuitem"]').filter({ hasText: 'Edit metadata' }).click();
    await page.getByRole('button', { name: 'Edit staff credits', exact: true }).waitFor({ state: 'visible' });
  };
  async function measured(fn) {
    const before = Object.fromEntries((await session.send('Performance.getMetrics')).metrics.map(v => [v.name, v.value]));
    const t = performance.now(), pageStart = await page.evaluate(() => performance.now());
    await fn();
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    const after = Object.fromEntries((await session.send('Performance.getMetrics')).metrics.map(v => [v.name, v.value]));
    const longTasks = await page.evaluate(start => window.staffTasks.filter(x => x.start >= start), pageStart);
    return { elapsedMs: performance.now() - t, activeNameInputs: await names.count(),
      scriptSeconds: after.ScriptDuration - before.ScriptDuration, nodesAdded: after.Nodes - before.Nodes,
      listenersAdded: after.JSEventListeners - before.JSEventListeners, usedHeapBytes: after.JSHeapUsedSize,
      longestTaskMs: Math.max(0, ...longTasks.map(x => x.duration)) };
  }
  try {
    await page.goto(address);
    await page.locator('#password').fill(password);
    await Promise.all([page.waitForResponse(r => r.url().endsWith('/api/session') && r.status() === 204),
      page.getByRole('button', { name: 'Sign in', exact: true }).click()]);
    await page.goto(address + '/series/' + root + '/' + key);
    await menu.waitFor({ state: 'visible', timeout: 60000 });
    result.openCollapsed = await measured(open);
    if (result.openCollapsed.activeNameInputs !== 0) throw Error('Large staff editor mounted before requested');
    result.expandFirst = await measured(async () => {
      await page.getByRole('button', { name: 'Edit staff credits', exact: true }).click();
      await names.nth(0).waitFor({ state: 'visible' });
    });
    if (result.expandFirst.activeNameInputs > 12) throw Error('Role controls exceeded staff page size');
    await page.getByLabel('Staff name 1', { exact: true }).fill('First edited');
    await page.getByRole('button', { name: 'Last staff page', exact: true }).click();
    await page.getByLabel('Staff name 175', { exact: true }).fill('Last edited');
    await page.getByRole('button', { name: 'Add staff credit', exact: true }).click();
    await page.getByLabel('Staff name 176', { exact: true }).waitFor({ state: 'visible' });
    await page.getByRole('button', { name: 'First staff page', exact: true }).click();
    // The blank row is not in DOM, so the parent submit validator must stop
    // the save and reveal that row rather than silently losing/serializing it.
    let putCount = 0;
    page.on('request', r => { if (r.method() === 'PUT' && r.url().includes('/metadata?')) putCount++; });
    await page.getByRole('button', { name: 'Save details', exact: true }).click();
    const last = page.getByLabel('Staff name 176', { exact: true });
    await last.waitFor({ state: 'visible' });
    if (putCount !== 0) throw Error('Invalid hidden row was sent to server');
    result.hiddenInvalidRowBlocked = true;
    await last.fill('New custom credit');
    const role = page.getByRole('combobox', { name: 'Staff job 176', exact: true });
    await role.focus();
    await role.press('t');
    if (!(await role.innerText()).includes('Translator')) throw Error('Lazy closed role keyboard typeahead failed');
    result.closedRoleTypeahead = true;
    await role.click();
    await page.getByRole('option', { name: 'Custom job…', exact: true }).click();
    await page.getByLabel('Custom staff job 176', { exact: true }).fill('Proofing specialist');
    await page.getByRole('button', { name: 'First staff page', exact: true }).click();
    await page.getByRole('button', { name: 'Remove staff credit 2', exact: true }).click();
    result.save = await measured(async () => {
      await Promise.all([page.waitForResponse(r => r.url().includes('/metadata?') && r.request().method() === 'PUT' && r.status() === 200),
        page.getByRole('button', { name: 'Save details', exact: true }).click()]);
      await names.first().waitFor({ state: 'detached' });
    });
    const stored = await details();
    if (stored.staff.length !== 175 || stored.staff[0].name !== 'First edited' ||
        stored.staff[1].name !== 'Fixture Creator 003' || stored.staff[173].name !== 'Last edited' ||
        stored.staff[174].name !== 'New custom credit' || stored.staff[174].role !== 'Proofing specialist')
      throw Error('Off-page edit/order/custom role/deletion not preserved');
    result.exactStaffPersistence = true;
    await open();
    await page.getByRole('button', { name: 'Edit staff credits', exact: true }).click();
    await page.getByRole('button', { name: 'Last staff page', exact: true }).click();
    if (await page.getByLabel('Staff name 175', { exact: true }).inputValue() !== 'New custom credit')
      throw Error('Reopened saved last page is stale');
    result.immediateReopen = true;
    fs.writeFileSync(output, JSON.stringify(result, null, 2));
  } finally {
    fs.writeFileSync(output, JSON.stringify(result, null, 2));
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
