import test from 'node:test';
import assert from 'node:assert/strict';
import worker, { refresh } from './public-updates.mjs';

const gh='https://github.com/kingstacker/Libzora/releases';
const dl='https://dl.libzora.org';
const api='https://api.github.com/repos/kingstacker/Libzora/releases';
const sums=new TextEncoder().encode('synthetic checksums');
const hash='sha256:'+Buffer.from(await crypto.subtle.digest('SHA-256',sums)).toString('hex');
function release(v) {
  const tag_name='v'+v;
  const names=['win-x64-setup.exe','win-x64-portable.zip','osx-arm64.dmg','osx-x64.dmg','linux-arm64.tar.gz','linux-x64.tar.gz']
    .map(x=>`Libzora-${v}-${x}`).concat([`libzora_${v}_arm64.deb`,`libzora_${v}_amd64.deb`,'SHA256SUMS.txt','update-manifest.json']);
  return {tag_name, prerelease:v.includes('-dev.'), draft:false, published_at:'2026-12-01T00:00:00Z',
    html_url:gh+'/tag/'+tag_name,body:'fixture notes',assets:names.map(name=>({name,size:sums.length,state:'uploaded',digest:hash,
      browser_download_url:`${gh}/download/${tag_name}/${name}`}))};
}
function storage() {
  const data=new Map([['stable',JSON.stringify(release('1.0.0'))],['dev',JSON.stringify(release('1.1.0-dev.1'))]]);
  return {get:async(k,as)=>as==='json'?JSON.parse(data.get(k)):data.get(k),put:async(k,v)=>data.set(k,v)};
}
function simulate(t,stable,dev,badRange=false) {
  t.mock.method(globalThis,'fetch',async(url,options)=>{
    assert.equal(options.redirect,'manual');
    if(url===api+'/latest')return Response.json(stable);
    if(url===api+'?per_page=100')return Response.json(dev);
    assert.ok(url.startsWith(dl+'/'));
    if(url.endsWith('/SHA256SUMS.txt'))return new Response(sums);
    assert.equal(options.headers.Range,'bytes=0-0');
    return new Response(new Uint8Array([0]),{status:206,headers:{'Content-Range':`bytes 0-0/${sums.length+Number(badRange)}`}});
  });
}

test('stable aliases and independent dev channel; legacy redirects never use an input host',async()=>{
  const kv=storage();const get=path=>worker.fetch(new Request('https://libzora.org'+path),{MANIFESTS:kv});
  for(const name of ['/_release.json','/release.json','/update-manifest.json']){
    const r=await get(name+'?cache=1');assert.equal(r.status,200);assert.equal(r.headers.get('Cache-Control'),'no-store');
    assert.equal((await r.json()).tag_name,'v1.0.0');
  }
  assert.equal((await (await get('/update-manifest-dev.json')).json()).tag_name,'v1.1.0-dev.1');
  const old=await get('/dl/v1.0.0/Libzora-1.0.0-osx-arm64.dmg');assert.equal(old.status,307);
  assert.equal(old.headers.get('location'),gh+'/download/v1.0.0/Libzora-1.0.0-osx-arm64.dmg');
  assert.equal((await get('/dl/v1.0.0/other')).status,410);
  assert.equal((await get('/manual/old')).status,410);
  assert.equal((await get('/update-manifest.json.bad')).status,404);
  const bad=release('1.0.0');bad.assets[0].browser_download_url='https://example.invalid/download';
  await kv.put('stable',JSON.stringify(bad));assert.equal((await get('/release.json')).status,503);
});

test('scheduled updates validate both mirrors, keep dev notes empty and choose newest dev build',async t=>{
  const kv=storage();simulate(t,release('1.0.1'),[release('1.1.0-dev.3'),release('1.1.0-dev.2')]);
  await worker.scheduled({}, {MANIFESTS:kv});
  const stable=await kv.get('stable','json'),dev=await kv.get('dev','json');
  assert.equal(stable.tag_name,'v1.0.1');assert.equal(dev.tag_name,'v1.1.0-dev.3');assert.equal(dev.body,'');
  assert.equal(stable.assets.filter(a=>a.mirror_urls?.length===1).length,9);
  assert.ok(stable.assets.find(a=>a.name==='update-manifest.json').browser_download_url.startsWith(gh));
  assert.equal((await kv.get('refresh-status','json')).stable,'ok');
});

test('invalid range retains GitHub delivery; broken dev does not block stable',async t=>{
  const kv=storage();const old=await kv.get('dev');simulate(t,release('1.0.1'),[],true);
  await assert.rejects(worker.scheduled({}, {MANIFESTS:kv}));
  assert.equal(await kv.get('dev'),old);const stable=await kv.get('stable','json');
  assert.equal(stable.tag_name,'v1.0.1');assert.ok(stable.assets.every(x=>x.browser_download_url.startsWith(gh)));
});

test('refuses older metadata and incomplete release assets',async t=>{
  const kv=storage(),old=await kv.get('stable');const incomplete=release('1.1.0-dev.2');incomplete.assets.pop();
  simulate(t,release('0.9.9'),[incomplete]);
  await assert.rejects(refresh(kv,'stable'));await assert.rejects(refresh(kv,'dev'));
  assert.equal(await kv.get('stable'),old);
});
