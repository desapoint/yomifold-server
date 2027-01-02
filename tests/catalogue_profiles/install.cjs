const { chromium } = require('playwright');
const assert = require('node:assert/strict');
(async () => {
  const browser = await chromium.launch({chromiumSandbox:true, executablePath:process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});
  try {
    const origin = process.env.ASPNETCORE_URLS;
    assert.equal(new URL(origin).hostname, '127.0.0.1');
    const page = await browser.newPage({ viewport: {width:390, height:860} });
    page.setDefaultTimeout(20000);
    const button = name => page.getByRole('button', {name, exact:true});
    const dialog = page.getByRole('dialog');
    const submit = async (name, endpoint) => {
      const reply = page.waitForResponse(r => r.url().endsWith('/api/extensions/'+endpoint) && r.request().method()==='POST');
      await button(name).click();
      const response = await reply;
      if (!response.ok()) throw Error(name+' failed '+response.status()+' '+await response.text());
    };
    const inventory = async () => (await page.request.get(origin+'/api/extensions/sources')).json();
    await page.goto(origin+'/tools/extensions');
    await page.locator('#password').fill(process.env.MANGA_ORGANIZER_BOOTSTRAP_PASSWORD);
    await button('Sign in').click();
    await submit('Enable manager','settings');
    await button('Disable manager').waitFor();
    let count = 0;
    for (const [entry, title, added] of [['Direct','Valley',1],['Collection','Harbor',2],['Stock','Pepper&Carrot',1]]) {
      await button('Add repository').click();
      await dialog.getByLabel('Repository URL',{exact:true}).fill('https://catalogue.example.org/'+entry+'.json');
      await submit('Inspect repository','repositories/inspect');
      await dialog.getByRole('checkbox').check();
      await submit('Trust and add repository','repositories');
      await button('Install '+title).click();
      await dialog.getByRole('checkbox').check();
      await submit('Verify and install','install');
      await button('Review discovery').waitFor();
      assert.equal((await inventory()).sources.length,count);
      await button('Review discovery').click();
      if (entry !== 'Stock') {
        const destination = entry === 'Direct' ? 'catalogue.example.org/search' : 'harbor.example.org/catalog/search';
        await dialog.getByText('org.yomifold.'+entry.toLowerCase()+'.'+entry,{exact:true}).waitFor();
        await dialog.getByText('Search GET https://'+destination,{exact:false}).waitFor();
        await dialog.getByText(/Inventory SHA-256/).waitFor();
      }
      await button('Cancel').click();
      assert.equal((await inventory()).sources.length,count);
      await button('Review discovery').click();
      await submit('Allow offline discovery','catalogue-consent');
      await dialog.waitFor({state:'detached'});
      count += added;
      assert.equal((await inventory()).sources.length,count);
      if (entry === 'Direct') {
        const old = (await inventory()).sources[0].catalogueGrant;
        await submit('Revoke discovery','catalogue-consent');
        assert.equal((await inventory()).sources.length, 0);
        await button('Review discovery').click();
        await submit('Allow offline discovery','catalogue-consent');
        await dialog.waitFor({state:'detached'});
        assert.notEqual((await inventory()).sources[0].catalogueGrant, old);
      }
      console.log('Installed and explicitly approved',title);
    }
  } finally { await browser.close(); }
})().catch(e=>{console.error(e);process.exitCode=1;});
