// Pass a signed-in disposable owner page from a GeneratedSearch qualification build.
const assert = require('node:assert/strict')
module.exports = async function verifyGeneratedApproval(page) {
 const url = new URL(page.url()).origin
 assert.equal(new URL(url).hostname, '127.0.0.1')
 const button = name => page.getByRole('button', {name, exact:true})
 for(const [width,index,query] of [[1440,0,'Yomifold'],[390,1,'Yomifold caf\u00e9 & tea + 1']]){
  await page.setViewportSize({width,height:844})
  await page.goto(url+'/browse')
  const pick=async(label,name)=>{
    await page.getByRole('combobox',{name:new RegExp(label)}).click()
    await page.getByRole('option',{name,exact:true}).click()
  }
  await pick('Extension','MangaDex')
  await pick('Language',index===0?'English':'French')
  const box=page.getByRole('checkbox',{name:/Allow isolated search with generated responses only/})
  await page.getByLabel('Search series',{exact:true}).fill(query)
  const approved=page.waitForResponse(r=>r.url().endsWith('/factory-approval'))
  await box.click()
  assert.equal((await approved).status(),200)
  const run=async name=>{
    const reply=page.waitForResponse(r=>r.url().endsWith('/browse')&&r.request().method()==='POST')
    await button(name).click()
    const res=await reply
    const data=await res.json()
    assert.equal(res.status(),200)
    assert.equal(data.hits.length,name==='Search'?20:1)
    assert.equal(res.request().postDataJSON().page,name==='Search'?1:2)
    assert.equal(data.status,'Success')
    assert(data.hits.every(h=>!h.reviewable))
    return data.hits
  }
  const first=await run('Search')
  await page.getByText('Sample 00',{exact:true}).first().waitFor()
  // Intercept before grant consumption. Reject the whole overlapping batch, even its unique prefix.
  const overlap=async route=>{
    assert.equal(route.request().postDataJSON().page,2)
    await route.fulfill({json:{status:'Success',hasNext:false,hits:[
      {...first[0],remoteId:'fixture-only',title:'Do not show'},first[0]
    ]}})
  }
  await page.route('**/api/extensions/browse',overlap)
  await button('Next page').click()
  await button('Retry source').waitFor()
  assert.equal(await page.locator('button[aria-label^="View series "]').count(),0)
  await page.unroute('**/api/extensions/browse',overlap)
  await run('Retry source')
  await page.getByText('Second page',{exact:true}).first().waitFor()
  const revoke=page.waitForResponse(r=>r.url().endsWith('/factory-approval'))
  await box.click()
  assert.equal((await revoke).status(),200)
  await page.getByText('Second page',{exact:true}).first().waitFor({state:'hidden'})
  console.log('Generated search and revocation passed',width)
 }
}
