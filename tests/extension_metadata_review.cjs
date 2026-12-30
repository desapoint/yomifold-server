// Authenticated, disposable Library with the generated Synthetic Series canonical work.
const assert = require('node:assert/strict');
async function verify(page, url) {
  // Exercise the real owner endpoint before intercepting valid selections for the UI.
  const rejected = await page.evaluate(async () => {
    const { token } = await (await fetch('/api/csrf')).json();
    const statuses = [];
    for (const header of [{}, { 'X-CSRF-Token': token }]) {
      const response = await fetch('/api/extensions/metadata', { method: 'POST',
        headers: { 'Content-Type': 'application/json', ...header }, body: '{}' });
      statuses.push(response.status);
    }
    const headers = { 'Content-Type': 'application/json', 'X-CSRF-Token': token };
    statuses.push((await fetch('/api/extensions/settings', { method: 'POST', headers, body: '{"enabled":true}' })).status);
    statuses.push((await fetch('/api/extensions/metadata', { method: 'POST', headers, body: '{}' })).status);
    return statuses;
  });
  assert.deepEqual(rejected, [400, 403, 204, 409]);
  const calls = [];
  let reviewing = false, updates = 0;
  const sources = ['all', 'en', 'fr'].map((language, index) => ({
    name: 'Synthetic', language, aggregate: !index, metadataProvider: true, modes: { search: true },
    identity: { package: 'org.synthetic.test', signer: 'a'.repeat(64), packageSha256: 'b'.repeat(64), sourceId: String(index + 100) }
  }));
  await page.route('**/api/extensions/sources', route => route.fulfill({ json: { enabled: true, sources } }));
  await page.route('**/api/extensions/browse', route => {
    const body = route.request().postDataJSON();
    calls.push(body);
    return route.fulfill({ json: { status: 'Success', hasNext: false,
      hits: [{ selection: 'retained', title: 'Synthetic title', reviewable: true, linked: reviewing }] } });
  });
  await page.route('**/api/extensions/metadata', route => {
    const request = route.request().postDataJSON();
    assert(request.workId && request.selection === 'retained');
    if (request.fields) {
      assert.deepEqual(request.fields, ['status']);
      assert.equal(request.revision, 'stamp');
      updates++;
    }
    return route.fulfill({ json: { revision: 'stamp', fields: [{ key: 'status', label: 'Status',
      current: { text: 'hiatus', origin: {source: 'manual'} },
      candidates: { extension: { text: 'ongoing', origin: {source: 'extension'} } }, needsReview: true }] } });
  });
  let links = 0;
  await page.route('**/api/extensions/link', route => {
    const body = route.request().postDataJSON();
    assert.equal(body.selection, 'retained');
    assert(body.workId);
    links++;
    return route.fulfill({ json: 'Added' });
  });
  const button = name => page.getByRole('button', { name, exact: true });
  const pick = async (name, option) => {
    await page.getByRole('combobox', {name, exact: true}).click();
    await page.getByRole('option', {name: option, exact: true}).click();
  };
  for (const width of [390, 1440]) {
    await page.setViewportSize({ width, height: 844 });
    await page.goto(url + '/library');
    await page.locator('a[href^="/series/"]').filter({hasText: 'Synthetic Series'}).first().click();
    await button('Find metadata').click();
    const before = calls.length;
    assert.equal(before, width === 390 ? 0 : 4);
    await pick('Metadata provider', 'Synthetic (extension)');
    assert.equal(calls.length, before);
    for (const [language, index] of [['All languages', 0], ['English', 1], ['French', 2]]) {
      await pick('Language', language);
      await button('Search extension').click();
      await button('Review link').waitFor();
      assert.deepEqual(calls.at(-1).identity, sources[index].identity);
      assert.equal(calls.at(-1).mode, 'search');
    }
    assert.equal(calls.length, before + 3);
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
    await button('Review link').click();
    await page.getByText('Link Synthetic title to Synthetic Series?', {exact:true}).waitFor();
    assert.equal(links, width === 390 ? 0 : 1);
    await button('Confirm link').click();
    await page.getByRole('dialog').waitFor({state:'hidden'});
    reviewing = true;
    await button('Find metadata').click();
    await pick('Metadata provider', 'Synthetic (extension)');
    await button('Search extension').click();
    await button('Review linked metadata').click();
    await button('Apply selected fields').waitFor();
    assert(await button('Apply selected fields').isDisabled());
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1));
    await page.getByRole('checkbox', { name: /Status.*Synthetic/ }).press('Space');
    await button('Apply selected fields').click();
    await page.getByRole('dialog').waitFor({ state: 'hidden' });
    reviewing = false;
    console.log('Reviewed extension link and field update passed', width);
  }
  assert.equal(links, 2);
  assert.equal(updates, 2);
}

async function run() {
  const { chromium } = require('playwright');
  const url = process.env.ASPNETCORE_URLS;
  assert(/^http:\/\/127\.0\.0\.1:\d+$/.test(url));
  const browser = await chromium.launch({ headless: true, chromiumSandbox: true,
    executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH });
  try {
    const page = await browser.newPage();
    await page.route('**/*', route => new URL(route.request().url()).origin === url ? route.continue() : route.abort());
    const guest = await page.request.post(url + '/api/extensions/metadata', { data: {}, maxRedirects: 0 });
    assert.equal(guest.status(), 401);
    await page.goto(url + '/tools/extensions');
    await page.locator('#password').fill(process.env.MANGA_ORGANIZER_BOOTSTRAP_PASSWORD);
    await page.getByRole('button', { name: 'Sign in', exact: true }).click();
    await page.getByRole('button', { name: 'Add repository', exact: true }).waitFor();
    await verify(page, url);
  } finally { await browser.close(); }
}
run().catch(error => { console.error(error); process.exitCode = 1; });
