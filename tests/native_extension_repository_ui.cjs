// Real browser lifecycle regression against tests/native_extension_repository_smoke.py --serve.
// Requires an isolated local fixture; no real library content or third-party repositories.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const [fixtureDirectory, outputDirectory, mode = 'lifecycle'] = process.argv.slice(2);
if (!fixtureDirectory || !outputDirectory || !['lifecycle', 'no-verifier', 'disabled'].includes(mode))
  throw Error('Usage: node tests/native_extension_repository_ui.cjs FIXTURE_DIR OUTPUT_DIR [lifecycle|no-verifier|disabled]');
const fixtureDir = path.resolve(fixtureDirectory);
const output = path.resolve(outputDirectory);
fs.mkdirSync(output, { recursive: true });
const fixture = JSON.parse(fs.readFileSync(path.join(fixtureDir, 'ready.json'), 'utf8'));
const endpoint = `${fixture.baseUrl}/api/extensions`;
const results = { mode, steps: [], consoleErrors: [], outsideBrowserRequests: [] };
const browserOptions = { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH, headless: true, chromiumSandbox: true };
function record(step, details = {}) {
  results.steps.push({ step, ...details });
  fs.writeFileSync(path.join(output, 'results.json'), JSON.stringify(results, null, 2));
}
async function setVariant(value) {
  fs.writeFileSync(path.join(fixtureDir, 'variant'), value);
  const deadline = Date.now() + 15000;
  while (Date.now() < deadline) {
    try { if (fs.readFileSync(path.join(fixtureDir, 'variant-ready'), 'utf8').trim() === value) return; } catch {}
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw Error('Fixture did not acknowledge variant ' + value);
}

(async () => {
  const browser = await chromium.launch(browserOptions);
  const page = await browser.newPage({ viewport: { width: 1365, height: 900 } });
  page.setDefaultTimeout(20000);
  page.on('pageerror', error => results.consoleErrors.push(error.message));
  page.on('request', request => {
    if (/^https?:\/\//.test(request.url()) && !request.url().startsWith(fixture.baseUrl + '/'))
      results.outsideBrowserRequests.push({ method: request.method(), url: request.url() });
  });
  const dialog = () => page.getByRole('dialog');
  const button = name => page.getByRole('button', { name, exact: true });
  const requestMatch = (method, suffix) => response => response.request().method() === method &&
    new URL(response.url()).pathname === '/api/extensions' + suffix;
  async function clickWrite(target, method, suffix, accepted = [200, 201, 204]) {
    const [response] = await Promise.all([page.waitForResponse(requestMatch(method, suffix)), target.click()]);
    assert(accepted.includes(response.status()), `${method} ${suffix} returned ${response.status()}`);
    return response;
  }
  async function waitCatalog(queryPredicate = () => true) {
    return page.waitForResponse(response => response.request().method() === 'GET' &&
      new URL(response.url()).pathname === '/api/extensions' && queryPredicate(new URL(response.url()).searchParams));
  }
  async function snapshot() {
    const response = await page.request.get(endpoint);
    assert.equal(response.status(), 200);
    return response.json();
  }
  async function select(label, option, predicate) {
    const wait = waitCatalog(predicate);
    await page.getByRole('combobox', { name: label, exact: true }).click();
    await page.getByRole('option', { name: option }).click();
    assert.equal((await wait).status(), 200);
  }
  async function confirmPackage(isUpdate, accepted) {
    await dialog().getByRole('checkbox').check();
    return clickWrite(dialog().getByRole('button', { name: isUpdate ? 'Verify and update' : 'Verify and install', exact: true }),
      'POST', '/install', accepted);
  }
  async function screenshot(name) { await page.screenshot({ path: path.join(output, name + '.png'), fullPage: true }); }
  function pass() {
    assert.deepEqual(results.consoleErrors, []);
    assert.deepEqual(results.outsideBrowserRequests, []);
    results.passed = true;
  }
  try {
    await page.goto(fixture.baseUrl + '/tools/extensions');
    await page.locator('#password').fill(fixture.password);
    await Promise.all([page.waitForResponse(response => new URL(response.url()).pathname === '/api/session' && response.status() === 204),
      button('Sign in').click()]);
    await page.getByRole('heading', { name: 'Native extension manager' }).waitFor();
    await page.getByText('No repositories yet', { exact: true }).waitFor();
    if (fixture.enableInUi && mode !== 'disabled') {
      assert.equal((await snapshot()).enabled, false);
      await clickWrite(button('Enable manager'), 'POST', '/settings');
      await button('Disable manager').waitFor();
      record('Enabled private verifier build via owner UI without environment settings');
    }
    const original = await snapshot();
    assert.equal(original.enabled, mode !== 'disabled');
    assert.equal(original.verificationAvailable, mode === 'lifecycle');
    assert.equal(original.runtimeAvailable, false);
    assert.equal(original.repositories.length, 0);
    record('Sign-in and direct route; experimental runtime unavailable');
    if (mode === 'disabled') {
      assert.equal(await button('Add repository').isEnabled(), false);
      assert.equal(original.lockedOff, false);
      await clickWrite(button('Enable manager'), 'POST', '/settings');
      await button('Disable manager').waitFor();
      assert.equal((await snapshot()).enabled, true);
      assert.equal(await button('Add repository').isEnabled(), true);
      await clickWrite(button('Disable manager'), 'POST', '/settings');
      await button('Enable manager').waitFor();
      assert.equal((await snapshot()).enabled, false);
      record('Owner can enable and disable without environment configuration');
      await screenshot('disabled-manager');
      record('Disabled experimental manager cannot add repository');
      pass(); return;
    }

    await button('Add repository').click();
    await dialog().getByLabel('Repository URL', { exact: true }).fill(fixture.repositoryUrl);
    const inspect = await clickWrite(dialog().getByRole('button', { name: 'Inspect repository', exact: true }), 'POST', '/repositories/inspect');
    assert.equal((await inspect.json()).signer, fixture.signer);
    await dialog().getByText(fixture.signer, { exact: true }).waitFor();
    const trust = dialog().getByRole('button', { name: 'Trust and add repository', exact: true });
    assert.equal(await trust.isEnabled(), false);
    await dialog().getByRole('checkbox').check();
    await screenshot('01-inspected-repository');
    await clickWrite(trust, 'POST', '/repositories');
    await dialog().waitFor({ state: 'detached' });
    const install = page.getByRole('button', { name: /Install .*Synthetic multilingual/i });
    await install.waitFor();
    const added = await snapshot();
    assert.equal(added.repositories.length, 1);
    assert.equal(added.catalog.length, 1);
    const repoId = added.repositories[0].id;
    record('Explicit fingerprint inspection and repository trust');
    if (mode === 'no-verifier') {
      assert.equal(await install.isEnabled(), false);
      await page.getByText(/Package installation and updates are disabled/).waitFor();
      assert.equal((await snapshot()).installed.length, 0);
      await screenshot('verifier-unavailable');
      record('Unavailable verifier permits catalog but blocks installation');
      pass(); return;
    }

    const search = page.getByRole('searchbox', { name: 'Search extensions' });
    let wait = waitCatalog(query => query.get('query') === 'not-present-123');
    await search.fill('not-present-123');
    assert.equal((await wait).status(), 200);
    await page.getByText('No extensions match these filters.', { exact: false }).waitFor();
    wait = waitCatalog(query => query.get('query') === 'Synthetic');
    await search.fill('Synthetic');
    assert.equal((await wait).status(), 200);
    await install.waitFor();
    await select('Language', /French/, query => query.get('language') === 'fr');
    await install.waitFor();
    await select('Installation status', 'Not installed', query => query.get('installed') === 'false');
    await install.waitFor();
    assert.deepEqual((await snapshot()).catalog[0].sources.map(source => source.id).sort(), [...fixture.sourceIds].sort());
    await screenshot('02-catalog-filters');
    record('Search, language and installation filters');

    await install.click();
    assert.equal(await dialog().getByRole('button', { name: 'Verify and install', exact: true }).isEnabled(), false);
    await dialog().getByText(fixture.signer, { exact: true }).waitFor();
    await confirmPackage(false);
    await page.getByRole('heading', { name: 'Installed extensions' }).waitFor();
    await page.getByText('Verified and stored', { exact: true }).waitFor();
    const installed = await snapshot();
    assert.equal(installed.installed.length, 1);
    assert.equal(installed.installed[0].versionCode, 1);
    assert.equal(installed.installed[0].state, 'verified-stored-runtime-unavailable');
    await page.locator('summary').filter({ hasText: /2 declared sources/ }).click();
    for (const id of fixture.sourceIds) await page.getByText('ID: ' + id, { exact: true }).waitFor();
    await screenshot('03-installed-package');
    record('Verified storage, stable source IDs and no execution', { versionCode: 1 });

    await setVariant('wrong');
    await button('Repositories').click();
    await clickWrite(page.getByRole('button', { name: /Refresh Synthetic Legacy/i }), 'POST', `/repositories/${repoId}/refresh`);
    await button('Catalog').click();
    await button('Clear filters').click();
    const update = page.getByRole('button', { name: /Update .*Synthetic multilingual/i });
    await update.waitFor();
    await update.click();
    await confirmPackage(true, [400, 403, 409, 422, 502, 503]);
    await dialog().getByRole('alert').waitFor();
    assert.equal((await snapshot()).installed[0].versionCode, 1);
    await screenshot('04-rejected-update');
    await dialog().getByRole('button', { name: 'Cancel', exact: true }).click();
    record('Rejected incorrect signer update preserves prior package');

    await setVariant('v2');
    await button('Repositories').click();
    await clickWrite(page.getByRole('button', { name: /Refresh Synthetic Legacy/i }), 'POST', `/repositories/${repoId}/refresh`);
    await button('Catalog').click();
    await update.waitFor();
    await update.click();
    await confirmPackage(true);
    await page.getByRole('heading', { name: 'Installed extensions' }).waitFor();
    await page.getByText(/Version 1\.4\.2/).waitFor();
    assert.equal((await snapshot()).installed[0].versionCode, 2);
    record('Same-signer version update', { versionCode: 2 });

    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(fixture.baseUrl + '/library');
    await page.getByText('More', { exact: true }).click();
    await page.getByRole('button', { name: 'Tools', exact: true }).click();
    await page.getByRole('link', { name: 'Extensions', exact: true }).click();
    await page.getByRole('heading', { name: 'Native extension manager' }).waitFor();
    await button('Installed').click();
    await page.getByText(/Version 1\.4\.2/).waitFor();
    const dimensions = await page.evaluate(() => ({ viewport: innerWidth, document: document.documentElement.scrollWidth }));
    assert(dimensions.document <= dimensions.viewport + 1, 'Mobile page has horizontal overflow');
    await screenshot('05-mobile-installed');
    record('Phone navigation and no horizontal overflow', dimensions);
    await page.setViewportSize({ width: 1365, height: 900 });

    await button('Repositories').click();
    await page.getByRole('button', { name: /Remove Synthetic Legacy/i }).click();
    await clickWrite(dialog().getByRole('button', { name: 'Remove repository', exact: true }), 'DELETE', `/repositories/${repoId}`);
    await page.getByText('No trusted repositories have been added.', { exact: true }).waitFor();
    const afterRemove = await snapshot();
    assert.equal(afterRemove.repositories.length, 0); assert.equal(afterRemove.installed.length, 1);
    assert.equal(afterRemove.installed[0].versionCode, 2);
    await button('Installed').click();
    await page.getByText(/Original repository removed/).waitFor();
    await screenshot('06-removed-repository-installed-preserved');
    record('Repository removal preserves installed package');

    await page.getByRole('button', { name: /Uninstall .*Synthetic multilingual/i }).click();
    await clickWrite(dialog().getByRole('button', { name: 'Uninstall extension', exact: true }), 'DELETE', `/installed/${fixture.packageName}`);
    await page.getByText('No installed packages.', { exact: true }).waitFor();
    assert.equal((await snapshot()).installed.length, 0);
    record('Explicit uninstall');
    await reviewBrowser(page, button);
    record('Runtime disabled checks and presentation-only browser fixture');
    pass();
  } catch (error) {
    results.failure = String(error);
    await screenshot('failure').catch(() => {});
    throw error;
  } finally {
    fs.writeFileSync(path.join(output, 'results.json'), JSON.stringify(results, null, 2));
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });

// Presentation fixture only. SourceWorkerSmoke exercises the signed worker and database separately.
async function reviewBrowser(page, button) {
  const routes = ['/browse', '/review', '/link', '/series'];
  const rejected = await page.evaluate(async paths => {
    const { token } = await (await fetch('/api/csrf')).json();
    const statuses = [];
    for (const path of paths) {
      for (const header of [{}, { 'X-CSRF-Token': token }]) {
        const response = await fetch('/api/extensions' + path, { method: 'POST',
          headers: { 'Content-Type': 'application/json', ...header }, body: '{}' });
        statuses.push(response.status);
      }
    }
    return statuses;
  }, routes);
  assert.deepEqual(rejected, [400, 409, 400, 409, 400, 409, 400, 400]);
  const sources = ['23', '-23'].map(sourceId => ({
    identity: { package: 'org.synthetic.test', sourceId, signer: 'a'.repeat(64), packageSha256: 'b'.repeat(64) },
    name: 'Synthetic', language: 'en', statusOptions: ['ongoing', 'completed'], modes: { popular: true, latest: true, search: true }
  }));
  const requested = [];
  let failBatch = true;
  for (const [sourceId, language] of [['101', 'all'], ['102', 'en'], ['103', 'fr']])
    sources.push({ ...sources[0], name: 'MangaDex', language, aggregate: language === 'all',
      identity: { ...sources[0].identity, package: 'org.synthetic.languages', sourceId } });
  let linked, added, lastFilter;
  await page.route('**/cover-preview?**', route => route.fulfill({ status: 200, contentType: 'image/png',
    body: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=', 'base64') }));
  await page.route('**/api/extensions**', async route => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path === '/api/extensions/sources')
      return route.fulfill({ json: { enabled: true, sources, installed: 1, builtIn: false } });
    if (path === '/api/extensions') {
      const response = await route.fetch();
      return route.fulfill({ response, json: { ...await response.json(), runtimeAvailable: true,
        browseSources: sources, status: 'Synthetic UI fixture' } });
    }
    if (!routes.some(x => path === '/api/extensions' + x)) return route.continue();
    assert(request.headers()['x-csrf-token']);
    const data = request.postDataJSON();
    if (path.endsWith('/browse')) {
      requested.push(data.identity.sourceId);
      lastFilter = data.status;
      if (data.identity.sourceId.startsWith('10'))
        return route.fulfill({ json: { status: 'Success', hasNext: false, hits: [] } });
      if (data.query === 'Pages') {
        if (data.page === 2 && failBatch) {
          failBatch = false;
          return route.fulfill({ json: { status: 'Failed', hits: [], hasNext: false } });
        }
        const start = (data.page - 1) * 3;
        const hits = Array.from({ length: 3 }, (_, i) => {
          const id = Math.max(0, start + i - 1);
          return { title: 'Series ' + id, selection: 'selection' + id, remoteId: 'item' + id };
        });
        return route.fulfill({ json: { status: 'Success', hasNext: data.page < 18, hits } });
      }
      const offline = data.identity.sourceId === '-23';
      return route.fulfill({ json: { status: offline ? 'Failed' : 'Success', hasNext: false,
        hits: offline ? [] : [{ title: 'Alpha', remoteId: '/series/a', selection: 'retained',
          metadata: { year: 2020, description: 'Generated summary', status: 'completed',
            cover: 'https://uploads.mangadex.org/covers/11111111-1111-1111-1111-111111111111/test.png' } }] } });
    }
    if (path.endsWith('/review')) return route.fulfill({ json: [{ workId: 'work', title: 'Alpha', preferred: data.automatic === true }] });
    if (path.endsWith('/series')) {
      added = data;
      return route.fulfill({ json: { workId: 'generated', title: 'Alpha' } });
    }
    linked = data;
    return route.fulfill({ json: 'Added' });
  });
  await page.setViewportSize({ width: 390, height: 844 });
  assert.equal(await page.getByRole('region', { name: 'Browse approved sources' }).count(), 0);
  await page.getByRole('link', { name: 'Browse', exact: true }).click();
  await page.waitForURL('**/browse');
  await page.reload();
  const region = page.getByRole('region', { name: 'Browse approved sources' });
  const pick = async (name, option) => {
    await region.getByRole('combobox', { name: new RegExp(name) }).click();
    await page.getByRole('option', { name: option, exact: true }).click();
  };
  await pick('Extension', 'MangaDex');
  for (const [language, id] of [['All languages', '101'], ['English', '102'], ['French', '103']]) {
    if (id !== '101') await pick('Language', language);
    await button('Popular').click();
    await region.getByText('No results', { exact: true }).waitFor();
    assert.equal(requested.at(-1), id);
  }
  assert.deepEqual(requested, ['101', '102', '103']);
  await pick('Extension', 'Synthetic');
  await pick('Source', 'Synthetic (en) · Source 1');
  await button('Popular').click();
  await region.getByText('Alpha', { exact: true }).waitFor();
  await button('Latest').click();
  await region.getByText('Alpha', { exact: true }).waitFor();
  await pick('Search status', 'completed');
  await region.getByRole('searchbox').fill('Alpha');
  await button('Search').click();
  await region.getByText('Alpha', { exact: true }).waitFor();
  assert.equal(lastFilter, 'completed');
  await region.getByRole('searchbox').fill('Pages');
  await button('Search').click();
  await button('Retry source').click();
  await button('View series Series 49').waitFor();
  const covers = region.getByRole('button', { name: /^View series Series / });
  assert.equal(await covers.count(), 50);
  assert.equal(await covers.first().evaluate(node => getComputedStyle(node).backgroundColor), 'rgba(0, 0, 0, 0)');
  await button('Next page').click();
  await button('View series Series 52').waitFor();
  assert.deepEqual(await covers.evaluateAll(nodes => nodes.map(n => n.ariaLabel)), [50, 51, 52].map(i => 'View series Series ' + i));
  await button('Previous page').click();
  await button('View series Series 0').waitFor();
  await pick('Extension', 'All extensions');
  assert.equal(await region.getByRole('combobox', { name: 'Search status' }).count(), 0);
  await region.getByRole('searchbox').fill('Alpha');
  await region.getByRole('button', { name: 'Search', exact: true }).click();
  await region.getByText('Source unavailable').waitFor();
  assert.equal(lastFilter, undefined);
  await button('Series').click();
  await button('View series Alpha').click();
  await region.getByText('Generated summary').waitFor();
  await page.waitForFunction(() => [...document.querySelectorAll('article img')].some(image => image.naturalWidth > 0));
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
  await button('Link to library').click();
  await button('Review suggested match').click();
  assert(await button('Confirm link').isEnabled());
  await button('Cancel').click();
  await button('Back to results').click();
  await button('Covers').click();
  await button('View series Alpha').click();
  await button('Link to library').click();
  await button('Find metadata').click();
  await button('Find matches').click();
  await button('Review attachment').click();
  await button('Select series').click();
  await button('Confirm link').click();
  await region.getByText('Linked to Alpha').waitFor();
  assert.deepEqual(linked, { selection: 'retained', workId: 'work' });
  await button('View series Alpha').click();
  await region.getByText('Linked to library', { exact: true }).last().waitFor();
  assert.equal(await button('Link to library').count(), 0);
  await button('Back to results').click();
  await pick('Extension', 'Synthetic');
  await pick('Source', 'Synthetic (en) · Source 1');
  await button('Popular').click();
  await button('View series Alpha').click();
  await button('Link to library').click();
  assert(await page.getByLabel('Download and save the source cover for a new series').isChecked());
  await button('Review new series').click();
  const attribution = page.locator('details').filter({ has: page.getByText('Review metadata sources', { exact: true }) });
  assert.match(await attribution.innerText(), /Review metadata sources/);
  assert.match(await attribution.textContent(), /Synthetic/);
  await page.getByLabel('Series title', { exact: true }).fill('Edited Alpha');
  await button('Confirm new series').click();
  await region.getByText('Added Alpha to Library').waitFor();
  assert.equal(added.edited.title, 'Edited Alpha');
  assert.equal(added.edited.summary, 'Generated summary');
  assert.equal(added.confirmNew, true);
  assert.equal(added.saveSourceCover, true);
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
}
