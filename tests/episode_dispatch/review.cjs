const {chromium}=require('playwright');
(async()=>{const b=await chromium.launch({chromiumSandbox:true});const p=await b.newPage({viewport:{width:Number(process.argv[2]),height:860}});p.setDefaultTimeout(30000);
try{const button=name=>p.getByRole('button',{name,exact:true})
await p.goto(process.env.ASPNETCORE_URLS+'/library');await p.locator('#password').fill(process.env.MANGA_ORGANIZER_BOOTSTRAP_PASSWORD);await button('Sign in').click()
await button('Source series').click()
if(process.argv[3]==='stage')await p.getByLabel('Only series in the transfer review queue').check()
await p.locator('summary').filter({hasText:'Generated Review'}).click()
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
