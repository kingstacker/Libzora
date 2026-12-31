// Cloudflare Worker. No account, billing or private R2 bindings. Only the cron trigger writes.
const REPO = 'kingstacker/Libzora';
const GH = `https://github.com/${REPO}/releases`;
const API = `https://api.github.com/repos/${REPO}/releases`;
const DL = 'https://dl.libzora.org';
const TAG = /^v(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})(?:-dev\.([1-9]\d{0,8}))?$/;
const LEGACY = /^\/dl\/(v\d+\.\d+\.\d+(?:-dev\.\d+)?)\/((?:Libzora-|libzora_)[A-Za-z0-9_.-]+|SHA256SUMS\.txt|update-manifest\.json)$/;
const SUMS = 'SHA256SUMS.txt';
const META = 'update-manifest.json';
const CHANNELS = new Map([['/_release.json','stable'], ['/release.json','stable'],
  ['/update-manifest.json','stable'], ['/update-manifest-dev.json','dev']]);
const headers = {'Cache-Control':'no-store', 'X-Content-Type-Options':'nosniff',
  'Strict-Transport-Security':'max-age=31536000','Referrer-Policy':'strict-origin-when-cross-origin'};

function check(ok) { if (!ok) throw new Error('Invalid public release'); }
function version(tag) {
  const match = TAG.exec(tag);
  check(match && match[0] === tag);
  return match.slice(1).map(x => Number(x || '0'));
}
function compare(a,b) {
  const x=version(a), y=version(b);
  for(let i=0;i<x.length;i++) if(x[i]!==y[i]) return x[i]-y[i];
  return 0;
}
function packages(tag) {
  const v=tag.slice(1);
  return ['win-x64-setup.exe','win-x64-portable.zip','osx-arm64.dmg','osx-x64.dmg',
    'linux-arm64.tar.gz','linux-x64.tar.gz'].map(s=>`Libzora-${v}-${s}`)
    .concat(['arm64','amd64'].map(a=>`libzora_${v}_${a}.deb`));
}
function valid(data,channel) {
  const tag=data.tag_name;
  check(typeof tag==='string' && !!version(tag)[3]===(channel==='dev') && data.draft===false &&
    data.prerelease===(channel==='dev') && Number.isFinite(Date.parse(data.published_at)) && data.html_url===`${GH}/tag/${tag}`);
  const names=new Set([...packages(tag), SUMS, META]);
  for(const a of data.assets) {
    check(names.delete(a.name) && Number.isSafeInteger(a.size) && a.size>0);
    const github=`${GH}/download/${tag}/${a.name}`;
    check((a.browser_download_url===github && !a.mirror_urls) ||
      (a.name!==META && a.browser_download_url===`${DL}/${tag}/${a.name}` && Array.isArray(a.mirror_urls)
       && a.mirror_urls.length===1 && a.mirror_urls[0]===github));
  }
  check(!names.size);
  return data;
}
async function load(url, extra={}) {
  const ctl=new AbortController();
  const timer=setTimeout(()=>ctl.abort(),18000);
  let r;
  try {
    r=await fetch(url,{redirect:'manual',signal:ctl.signal,
      headers:{'User-Agent':'desktop-release-check',...(url.startsWith(API)?{Accept:'application/vnd.github+json'}:{'Accept-Encoding':'identity'}),...extra},cf:{cacheTtl:0}});
  } finally { clearTimeout(timer); }
  if(!r.ok)throw new Error(`Upstream HTTP ${r.status}`);
  return r;
}
async function mirror(tag, assets) {
  const sums=assets.find(a=>a.name===SUMS);
  const r=await load(`${DL}/${tag}/${SUMS}`);
  check(r.status===200 && sums.size<=65536);
  const bytes=await r.arrayBuffer();
  check(bytes.byteLength===sums.size);
  const hex=Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',bytes)),n=>n.toString(16).padStart(2,'0')).join('');
  check(`sha256:${hex}`===sums.digest);
  for(const a of assets.filter(x=>x.name!==META && x.name!==SUMS)) {
    const part=await load(`${DL}/${tag}/${a.name}`,{Range:'bytes=0-0'});
    if(part.status!==206 || part.headers.get('Content-Range')!==`bytes 0-0/${a.size}`) {
      await part.body?.cancel();throw new Error('Mirror not ready');
    }
    check((await part.arrayBuffer()).byteLength===1);
  }
}
export async function refresh(kv,channel) {
  const dev=channel==='dev';
  const raw=await (await load(dev?`${API}?per_page=100`:`${API}/latest`)).json();
  const release=dev?raw.filter(r=>r.prerelease && !r.draft && TAG.test(r.tag_name) && version(r.tag_name)[3])
    .sort((a,b)=>compare(b.tag_name,a.tag_name))[0]:raw;
  check(release && Array.isArray(release.assets));
  const tag=release.tag_name;
  check(!!version(tag)[3]===dev && release.draft===false && release.prerelease===dev && Number.isFinite(Date.parse(release.published_at)));
  const names=new Set([...packages(tag), SUMS, META]);
  const assets=release.assets.filter(a=>names.has(a.name));
  for (const a of assets) check(names.delete(a.name) && a.state==='uploaded' && Number.isSafeInteger(a.size) && a.size>0 && /^sha256:[a-f0-9]{64}$/.test(a.digest));
  check(!names.size);
  const old=valid(await kv.get(channel,'json'),channel);
  check(compare(tag,old.tag_name)>=0);
  if(tag===old.tag_name && old.assets.every(a=>a.name===META || a.mirror_urls?.length===1)) return;
  let mirrored=true;
  try { await mirror(tag,assets); } catch { mirrored=false; }
  if(tag===old.tag_name && !mirrored) return;
  let body=dev?'':release.body||'', body_en='';
  const zh='<!-- libzora-release-notes:zh-CN -->', en='<!-- libzora-release-notes:en-US -->';
  if(body.includes(zh) && body.slice(body.indexOf(zh)+zh.length).includes(en)) {
    const text=body.slice(body.indexOf(zh)+zh.length);
    body=text.slice(0,text.indexOf(en)).trim().replace(/^## 中文/,'').trim();
    body_en=text.slice(text.indexOf(en)+en.length).trim().replace(/^## English/,'').trim();
  }
  const data=valid({tag_name:tag,name:`Libzora ${tag}`,published_at:release.published_at,prerelease:dev,draft:false,
    html_url:`${GH}/tag/${tag}`,body,body_en,assets:assets.map(({name,size})=>{
      const github=`${GH}/download/${tag}/${name}`;
      return mirrored && name!==META?{name,size,browser_download_url:`${DL}/${tag}/${name}`,mirror_urls:[github]}:
        {name,size,browser_download_url:github};
    })},channel);
  await kv.put(channel,JSON.stringify(data,null,2)+'\n');
}
export default {
  async scheduled(_event,env) {
    const results=await Promise.allSettled(['stable','dev'].map(c=>refresh(env.MANIFESTS,c)));
    const stages=results.map(x=>{
      if(x.status==='fulfilled')return 'ok';
      const msg=String(x.reason?.message);
      if(/redirect/i.test(msg))return 'redirect-mode';
      if(/signal|abort/i.test(msg))return 'abort-signal';
      if(/fetch|network/i.test(msg))return 'network';
      if(/undefined|null|not a function/i.test(msg))return 'format';
      return /^(?:Upstream HTTP [0-9]{3}|Invalid public release)$/.test(msg)?msg:
        x.reason instanceof SyntaxError?'invalid-json':x.reason instanceof TypeError?'transport-or-format':'failed';
    });
    await env.MANIFESTS.put('refresh-status',JSON.stringify({at:new Date().toISOString(),stable:stages[0],dev:stages[1]}));
    if(results.some(x=>x.status==='rejected')) throw new Error('Public update refresh incomplete; retained last verified records');
  },
  async fetch(request,env) {
    const url=new URL(request.url);
    const reply=(status,body=null,more={})=>new Response(request.method==='HEAD'?null:body,{status,headers:{...headers,...more}});
    if(url.hostname==='www.libzora.org')return reply(301,null,{Location:`https://libzora.org${url.pathname}${url.search}`});
    if(!['GET','HEAD'].includes(request.method))return reply(405,null,{Allow:'GET, HEAD'});
    if(/^\/manual(?:\/|$)/.test(url.pathname))return reply(410);
    if(url.pathname.startsWith('/dl/')) {
      const m=LEGACY.exec(url.pathname);
      return m?reply(307,null,{Location:`${GH}/download/${m[1]}/${m[2]}`}):reply(410);
    }
    const channel=CHANNELS.get(url.pathname);
    if(!channel)return reply(404);
    try {
      const text=await env.MANIFESTS.get(channel);
      valid(JSON.parse(text),channel);
      return reply(200,text,{'Content-Type':'application/json; charset=utf-8'});
    } catch { return reply(503,null,{'Retry-After':'60'}); }
  }
};
