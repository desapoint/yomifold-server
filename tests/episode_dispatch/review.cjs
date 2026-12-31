const {chromium}=require('playwright');
(async()=>{const b=await chromium.launch({chromiumSandbox:true, executablePath:process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});const p=await b.newPage({viewport:{width:Number(process.argv[2]),height:860}});p.setDefaultTimeout(30000);
try{const button=name=>p.getByRole('button',{name,exact:true})
await p.goto(process.env.ASPNETCORE_URLS+'/library');await p.locator('#password').fill(process.env.MANGA_ORGANIZER_BOOTSTRAP_PASSWORD);await button('Sign in').click()
if (process.env.OFFLINE_READER_INPUTS) {
  await button('Source series').waitFor()
  await p.goto(process.env.ASPNETCORE_URLS+'/browse')
  const choose = async (label, name) => {
    await p.getByRole('combobox',{name: new RegExp(label)}).click()
    await p.getByRole('option',{name,exact:true}).click()
  }
  await choose('Extension', 'Pepper&Carrot')
  await choose('Language', 'French')
  await p.getByText('Unavailable for this selection: Latest, Search').waitFor()
  await p.getByRole('checkbox',{name:/Allow Popular/}).check()
  await button('Popular').click()
  await button('View series Pepper&Carrot (FR)').waitFor({timeout:60000})
  if (await button('View series Pepper&Carrot').count()) throw Error('Language filter ignored')
  await choose('Extension', 'MangaDex')
  await p.getByText('Unavailable for this selection: Popular, Latest').waitFor()
  if (await button('Popular').count() || await p.getByRole('checkbox',{name:/Allow the signed MangaDex/}).isChecked())
    throw Error('Stale capabilities or permission')
  console.log('Signed catalog switch passed', process.argv[2])
  if (process.argv[3] === 'queue') {
    await p.getByLabel('Search series',{exact:true}).fill('Sample')
    const consent=p.waitForResponse(r=>r.url().endsWith('/factory-approval'))
    await p.getByRole('checkbox',{name:/Allow the signed MangaDex/}).click()
    if (!(await consent).ok()) throw Error('Search consent rejected')
    await button('Search').click()
    await button('View series Sample 00').click({timeout:60000})
  } else {
    await p.goto(process.env.ASPNETCORE_URLS+'/library')
    await p.getByText('Generated Review', {exact:true}).first().click()
    const source = p.getByLabel('Chapter source')
    await source.waitFor()
    const option = source.locator('option').filter({hasText:'mangadex'})
    await source.selectOption(await option.getAttribute('value'))
  }
  await button('Load chapters').click()
  await button('Read Chapter 1 · Sample').click()
  const allow = button('Allow and read')
  if (await allow.isEnabled()) throw Error('Unreviewed access')
  await p.getByLabel(/Check the safe chapter feed/).check()
  await p.getByLabel(/Get the ordered page list/).check()
  if (await allow.isEnabled()) throw Error('Missing image permission')
  await p.getByLabel(/Load images into server memory/).check()
  const pageReady = p.waitForResponse(r => r.url().includes('/api/extensions/direct/') &&
    r.request().method()==='GET' && r.status()===200, {timeout:90000})
  const grant = p.waitForResponse(r=>r.url().endsWith('/direct/approval'), {timeout:90000})
  await allow.click()
  const accepted = await grant
  if (accepted.status()!==200) throw Error('Reader approval '+accepted.status())
  const first = await pageReady
  await button('Next page').click()
  await p.locator('[aria-valuetext="Page 2 of 2"]').waitFor({state:'attached'})
  await button('Back to chapters').click()
  const replay = await p.request.post(accepted.url(), {headers:accepted.request().headers(),data:accepted.request().postData()})
  if (replay.status()!==409) throw Error('Reader approval replay')
  await button('Revoke reading access').click()
  await button('Load chapters').waitFor()
  const revoked = await p.request.get(first.url())
  if (![403,409,410].includes(revoked.status())) throw Error('Cached page remained accessible')
  console.log('signed reader review passed',process.argv[2])
  await p.goto(process.env.ASPNETCORE_URLS+'/library')
}
await button('Source series').click()
if(process.argv[3]==='stage')await p.getByLabel('Only series in the transfer review queue').check()
await p.locator('summary').filter({hasText:'Generated Review'}).filter({hasText:'peppercarrot'}).click()
await button('Chapters').click()
{
 await button('Review chapter matches').click()
 const ready = p.waitForResponse(r => r.url().includes('/api/extensions/direct/') && r.status()===200, {timeout:90000})
 await button('Read this release').click()
 await ready
 await p.getByRole('dialog',{name:'Source reader'}).waitFor()
 await button('Next page').click()
 await button('Back to chapters').click()
 await button('Resume this release').click()
 await p.locator('[aria-valuetext="Page 2 of 3"]').waitFor({state:'attached'})
 await button('Back to chapters').click()
}
if(process.argv[3]==='queue'){
 await button('Review transfer').click()
 await button('Save for transfer review').click()
 await button('Remove from review queue').waitFor()

}
await button('Review transfer').click()
const publish = process.argv[3] === 'queue'
const result = p.waitForResponse(r=>r.url().endsWith('/episodes/intake'))
await button(publish ? 'Save CBZ to Import and scan folder' : 'Stage Import draft').click()
const response = await result
if(response.status()!==204)throw Error('Intake '+response.status())
const replay=await p.request.post(response.url(),{headers:response.request().headers(),data:response.request().postData()})
if(replay.status()!==409)throw Error('Replay '+replay.status())
if (!publish) {
 await p.getByRole('link',{name:'Review staged draft in Import'}).click()
 await p.waitForURL('**/intake')
 await p.getByText(/^episode-[0-9a-f-]{36}$/).first().waitFor()
 await p.getByText('1 file', {exact:true}).first().waitFor()
}
console.log('offline UI passed',process.argv[2],process.argv[3])
}catch(e){console.log((await p.locator('body').innerText()).slice(-480));throw e}finally{await b.close()}})()
