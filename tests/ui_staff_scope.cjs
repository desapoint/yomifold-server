// Request-scope regression using the real published WebUI.
const { chromium } = require('playwright');
const fs = require('node:fs');
const [address, password, root, key, output] = process.argv.slice(2);
const result = {};
(async () => {
  const browser = await chromium.launch({ executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
    headless:true, args:['--no-sandbox'] });
  const page = await browser.newPage({viewport:{width:1920,height:1080}});
  const api = address + '/api/library/roots/' + root + '/series/' + key;
  let armed = false, requests = [];
  page.on('request', request => {
    if (armed && request.url().startsWith(address + '/api/')) requests.push({ method:request.method(), url:request.url().replace(address,'') });
  });
  async function open() {
    await page.locator('button[aria-label="More options"]').first().click();
    await page.locator('[role="menuitem"]').filter({hasText:'Edit metadata'}).click();
    await page.getByRole('button',{name:'Edit staff credits',exact:true}).waitFor({state:'visible'});
  }
  async function save() {
    requests=[];armed=true;
    const detail = page.waitForResponse(r=>r.url().startsWith(api+'/details') && r.status()===200);
    await Promise.all([page.waitForResponse(r=>r.url().startsWith(api+'/metadata') && r.request().method()==='PUT' && r.status()===200),
      page.getByRole('button',{name:'Save details',exact:true}).click()]);
    await page.getByRole('button',{name:'Save details',exact:true}).waitFor({state:'detached'});
    await detail;
    // Keep this observation isolated from the next navigation.
    await page.waitForTimeout(1500);
    armed=false;
    return requests;
  }
  try {
    await page.goto(address);
    await page.locator('#password').fill(password);
    await Promise.all([page.waitForResponse(r=>r.url().endsWith('/api/session')&&r.status()===204),
      page.getByRole('button',{name:'Sign in',exact:true}).click()]);
    await page.goto(address+'/series/'+root+'/'+key);
    const initial = (await (await page.request.get(api+'/details?published=true')).json()).metadata;
    await open();
    await page.getByRole('button',{name:'Edit staff credits',exact:true}).click();
    await page.getByRole('button',{name:'Last staff page',exact:true}).click();
    await page.getByLabel('Staff name 175',{exact:true}).fill('Scoped staff edit');
    const observedSave = page.waitForResponse(r=>r.url().startsWith(api+'/metadata') && r.request().method()==='PUT' && r.status()===200);
    result.staffOnlyRequests = await save();
    const staffResponse = await observedSave; const saved = await staffResponse.json(); const payload = staffResponse.request().postDataJSON();
    result.changedMetadataKeys = [...new Set([...Object.keys(initial),...Object.keys(saved)])].filter(k=>JSON.stringify(initial[k])!==JSON.stringify(saved[k]));
    result.payloadWithoutStaff = Object.fromEntries(Object.entries(payload).filter(([k])=>k!=='staff'));
    if (result.staffOnlyRequests.some(r=>r.method==='GET'&&(/\/edition-volumes\?|\/chapters\?|\/series\?seriesKey=/.test(r.url))))
      throw Error('Staff-only edit refreshed structural series inventory');
    const current = (await (await page.request.get(api+'/details?published=true')).json()).metadata;
    if (current.staff.length !== 175 || current.staff[174].name!=='Scoped staff edit') throw Error('Scoped result not persisted');
    await open();
    await page.locator('input[name="totalChapters"]').fill('2');
    result.structuralRequests = await save();
    if (!result.structuralRequests.some(r=>r.method==='GET'&&r.url.includes('/chapters?')) ||
        !result.structuralRequests.some(r=>r.method==='GET'&&r.url.includes('/edition-volumes?')))
      throw Error('Structural change did not refresh chapters and editions');
    const changed = (await (await page.request.get(api+'/details?published=true')).json()).metadata;
    if (changed.totalChapters!==2 || changed.staff[174].name!=='Scoped staff edit') throw Error('Structural result not persisted');
    result.passed=true;
  } finally {
    fs.writeFileSync(output,JSON.stringify(result,null,2));
    await browser.close();
  }
})().catch(e=>{console.error(e);process.exitCode=1});
