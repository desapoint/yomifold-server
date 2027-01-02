const { chromium } = require('playwright');
const assert = require('node:assert/strict');
(async () => {
  const browser = await chromium.launch({ chromiumSandbox: true, executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH });
  try {
    const origin = process.env.ASPNETCORE_URLS;
    assert.equal(new URL(origin).hostname, '127.0.0.1');
    const page = await browser.newPage();
    page.setDefaultTimeout(60000);
    const button = name => page.getByRole('button', { name, exact: true });
    const pick = async (label, name) => {
      await page.getByRole('combobox', { name: new RegExp(label) }).click();
      await page.getByRole('option', { name, exact: true }).click();
    };
    const consent = page.getByRole('checkbox', { name: /Allow isolated/ });
    const query = page.getByLabel('Search series', { exact: true });
    const calls = [];
    page.on('response', r => {
      if (r.url().endsWith('/api/extensions/browse') && r.request().method() === 'POST')
        calls.push(r.request().postDataJSON());
    });
    await page.goto(origin + '/library');
    await page.locator('#password').fill(process.env.MANGA_ORGANIZER_BOOTSTRAP_PASSWORD);
    await button('Sign in').click();
    await page.locator('#password').waitFor({ state: 'hidden' });
    for (const width of [1440, 390]) {
      await page.setViewportSize({ width, height: 860 });
      await page.goto(origin + '/browse');
      await pick('Extension', 'Valley');
      await page.getByText(/GET https:\/\/catalogue\.example\.org\/popular/).first().waitFor();
      await consent.check();
      assert.equal(await button('Latest').count(), 0);
      await button('Popular').click();
      await button('View series Valley Popular 2').waitFor();
      await pick('Finished', 'Yes');
      await query.fill('map');
      await button('Search').click();
      await button('View series Valley map finished 2').waitFor();
      await pick('Extension', 'Harbor');
      await pick('Language', 'French');
      await page.getByText(/Latest GET https:\/\/harbor\.example\.org\/catalog\/latest/).first().waitFor();
      await page.getByText(/Search sends the search text/).first().waitFor();
      assert.equal(await consent.isChecked(), false);
      await consent.check();
      await button('Latest').click();
      await button('View series fr Latest 2-1').waitFor();
      await pick('Season', 'Summer');
      await pick('Details / Format / Illustrated', 'Exclude');
      await pick('Order', 'Year (ascending)');
      await page.getByLabel('Find filters').fill('tag 96');
      await pick('Theme / Tag 96', 'Include');
      await page.getByLabel('Find filters').clear();
      await page.getByText('99 matching, 4 of 24 selected').waitFor();
      await query.fill('map');
      await button('Search').click();
      await button('View series fr map Summer 2 2-1').waitFor();
      assert.deepEqual(await page.getByRole('button', { name: /^View series fr map/ }).allTextContents()
        .then(titles => titles.map(t => t.match(/fr map Summer 2 [12]-[01]/)?.[0])),
        ['fr map Summer 2 1-0', 'fr map Summer 2 1-1', 'fr map Summer 2 2-0', 'fr map Summer 2 2-1']);
      assert.deepEqual(calls.splice(0).map(x => [x.identity.sourceId, x.mode, x.page]),
        [['70001','popular'], ['70001','search'], ['70003','latest'], ['70003','search']]
          .flatMap(([id, mode]) => [[id, mode, 1], [id, mode, 2]]));
      await page.goto(origin + '/browse');
      await pick('Extension', 'Pepper&Carrot');
      await page.getByText(/Fixed GET requests/).first().waitFor();
      await consent.check();
      const stockReply = page.waitForResponse(r => r.url().endsWith('/api/extensions/browse') &&
        r.request().method() === 'POST' && r.request().postDataJSON().identity.sourceId === '279282683217001983');
      await button('Popular').click();
      const result = await (await stockReply).json();
      const ids = result.hits.map(hit => hit.remoteId);
      console.log('Stock fr-CA Popular', width, result.status, ids);
      assert.equal(result.status, 'Success');
      assert.equal(result.hasNext, false);
      assert.equal(ids.length, 15);
      assert.deepEqual(ids.slice(0, 4), ['fr', 'en', 'miniFantasyTheater#fr', 'miniFantasyTheater#en']);
      await button('View series Pepper&Carrot').waitFor();
      await button('View series Pepper&Carrot (FR)').waitFor();
      assert.deepEqual(calls.splice(0).map(x => [x.identity.sourceId,x.mode,x.page]), [['279282683217001983','popular',1]]);
      console.log('Signed stock Popular passed at', width);
      console.log('Signed direct and factory Browse passed at', width);
    }
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });
