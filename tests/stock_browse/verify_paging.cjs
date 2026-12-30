// Use the signed paging candidate or a release build with a disposable authenticated owner.
const assert = require('node:assert/strict')
module.exports = async function verifyPaging(page) {
 const url = new URL(page.url()).origin
 assert.equal(new URL(url).hostname,'127.0.0.1')
 const button = name => page.getByRole('button',{name,exact:true})

 await page.setViewportSize({width:1440,height:844})
 await page.goto(url+'/browse')
 const pick=async(label,name)=>{
    await page.getByRole('combobox',{name:new RegExp(label)}).click()
    await page.getByRole('option',{name,exact:true}).click()
 }
 await pick('Extension','MangaDex')
 assert.equal(await page.getByRole('combobox',{name:/Language/}).count(),0)
 const opt=page.getByRole('checkbox',{name:/Allow isolated|Allow the signed MangaDex/})
 await opt.waitFor()
 assert.equal(await opt.isChecked(),false)
 assert.equal(await button('Popular').count(),0)
 await page.getByLabel('Search series',{exact:true}).fill('School')
 const approval=page.waitForResponse(r=>r.url().endsWith('/factory-approval'))
 await opt.click()
 const grant=await approval
 assert.equal(grant.status(),200)
 const token=(await grant.json()).approval
 assert.ok(token)

 const rows=[],seen=new Set()
 let overlap=true
 await page.route('**/*',async route=>{
 const r=route.request()
 if(!r.url().startsWith(url)||r.resourceType()==='image'||r.url().includes('/artwork'))return route.abort()
 if(r.url().endsWith('/browse')&&r.method()==='POST'){
 const q=r.postDataJSON()
 assert.equal(q.approval,token)
 console.log('request',q.page,q.mode,q.query)
 if(seen.has(q.page)||![1,2].includes(q.page)||q.query!=='School'||q.mode!=='search'||
    q.status!=='ongoing'||q.identity.sourceId!=='2499283573021220255')return route.abort()
 if(q.page===2 && overlap){
  overlap=false
  const hits=rows[0].hits.map((h,i)=>i===19?h:{...h,remoteId:'fixture-'+i,title:'Rejected '+i})
  return route.fulfill({json:{status:'Success',hasNext:true,hits}})
 }
 seen.add(q.page)
 }
 return route.continue()
 })

 assert.equal(await page.getByRole('combobox',{name:/Search status/}).count(),0)
 const cards=page.locator('button[aria-label^="View series "]')
 async function check(n,width){
  await page.setViewportSize({width,height:844})
  await page.waitForFunction(t=>document.querySelector('button[aria-label^="View series "]')?.getAttribute('aria-label')==='View series '+t,rows[n-1].hits[0].title)
  const names=await cards.evaluateAll(nodes=>nodes.map(n=>n.getAttribute('aria-label').slice(12)))
  assert.deepEqual(names,rows[n-1].hits.map(x=>x.title))
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth),width)
  console.log('order passed',n,width,names.length)
 }
 for(const n of [1,2]){
  if(n===2){
   await button('Next page').click()
   await button('Retry source').waitFor()
   assert.equal(await cards.count(),0)
   assert.deepEqual(Array.from(seen),[1])
  }
  const req=page.waitForResponse(r=>r.url().endsWith('/browse')&&r.request().method()==='POST')
  await button(n===1?'Search':'Retry source').click()
  const response=await req
  const q=response.request().postDataJSON()
  assert.equal(q.identity.sourceId,'2499283573021220255')
  assert.equal(q.status,'ongoing')
  const row=await response.json()
  console.log(n,row.status,row.hits.length,row.hasNext)
  assert.equal(row.status,'Success');assert.equal(row.hits.length,20)
  rows.push(row)
  await check(n,1440);await check(n,390)
 }
 assert.equal(new Set(rows.flatMap(r=>r.hits.map(h=>h.remoteId))).size,40)
 await button('Previous page').click();await check(1,390)
 await page.setViewportSize({width:1440,height:844})
 await button('Next page').click();await check(2,1440)
 assert.deepEqual(Array.from(seen),[1,2])
 console.log('40 distinct results after rejected overlapping page',Array.from(seen))
}
