'use strict';
const el = id => document.getElementById(id);
let setup = null;
const pages = {generated:0, used:0};
const money = cents => '$'+(cents/100).toFixed(2);
const date = stamp => new Date(stamp*1000).toLocaleString();
const notice = message => { el('notice').textContent=message; };
let batch, previousValues;
function loggedIn(value) {
  el('console').hidden=el('logout').hidden=!value;
  el('access').hidden=value;
  if (!value) {
    el('codes').value=''; el('delivery').hidden=true;
    el('generated').replaceChildren(); el('used').replaceChildren();
  }
}
async function api(action, data={}) {
  const response=await fetch('/site/admin/'+action,{method:'POST',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:JSON.stringify(data)});
  const result=await response.json();
  if (!response.ok) {
    if (response.status===401) loggedIn(false);
    throw new Error(result.error);
  }
  return result;
}
function errorText(error){notice(error instanceof TypeError?'连接后台失败，请检查网络后重试。':error.message);}
async function records(kind,page=0) {
  const {rows,more,premium_notice}=await api('history',{kind,page});
  el('premium-terms').textContent=premium_notice+'生成时在线验证，按站点统计使用。';
  pages[kind]=page;
  const body=el(kind); body.replaceChildren();
  for (const row of rows) {
    const values=kind==='generated'?[date(row.created),money(row.cents),row.used+' / '+row.quantity,date(row.expires)]:
      [date(row.claimed),'…'+row.suffix,row.event==='issue'?'领取新 Key':'充值',money(row.cents),row.key_suffix];
    const tr=body.insertRow(); for(const value of values) tr.insertCell().textContent=value;
  }
  if (!rows.length){const cell=body.insertRow().insertCell();cell.colSpan=kind==='generated'?4:5;cell.textContent='暂无记录';}
  const nav=document.querySelector('nav[data-kind="'+kind+'"]');
  nav.hidden=!page&&!more;
  nav.children[0].disabled=page===0;nav.children[1].disabled=!more;
}
async function load(){await Promise.all([records('generated'),records('used')]);loggedIn(true);}
function accessMode(token) {
  setup=token;
  el('login-title').textContent=setup?'设置管理员账号和密码':'管理员登录';
  el('login-button').textContent=setup?'保存并进入后台':'登录';
  const password=el('login').elements.password;
  password.autocomplete=setup?'new-password':'current-password';
  password.minLength=setup?12:1;
  password.placeholder=setup?'至少 12 个字符':'';
}
function readSetupLink() {
  const token=new URLSearchParams(location.hash.slice(1)).get('setup');
  if (location.hash) history.replaceState(null,'',location.pathname);
  if (token) { loggedIn(false); notice(''); accessMode(token); }
}
window.addEventListener('hashchange',readSetupLink);
readSetupLink();
if (!setup) load().catch(error=>{if(!setup&&error.message!=='请登录后台管理。')errorText(error);});
el('login').onsubmit=async event=>{
  event.preventDefault();const form=event.target;el('login-button').disabled=true;
  try {await api(setup?'setup':'login',{...Object.fromEntries(new FormData(form)),setup});form.reset();accessMode(null);notice('');await load();}
  catch(error){errorText(error);}finally{el('login-button').disabled=false;}
};
el('login-button').disabled=false;
el('logout').onclick=async()=>{
  try {
    await api('logout');loggedIn(false);accessMode(null);
    el('login').reset();el('generate').elements.amount.value='';batch=null;
    notice('');el('login').elements.name.focus();
  } catch(error){errorText(error);}
};
const expires=el('generate').elements.expires, initial=new Date(Date.now()+30*86400000);
expires.value=new Date(initial-initial.getTimezoneOffset()*60000).toISOString().slice(0,16);
el('generate').onsubmit=async event=>{
  event.preventDefault();const form=event.target,button=form.querySelector('button');button.disabled=true;
  const fields=form.elements;
  const payload={cents:Math.round(Number(fields.amount.value)*100),quantity:Number(fields.quantity.value),expires:Math.floor(new Date(fields.expires.value).getTime()/1000)};
  try {
    if(previousValues!==JSON.stringify(payload)||!batch){const bytes=crypto.getRandomValues(new Uint8Array(32));batch=Array.from(bytes,b=>b.toString(16).padStart(2,'0')).join('');previousValues=JSON.stringify(payload);}
    const result=await api('generate',{...payload,batch});batch=null;el('codes').value=result.codes.join('\n');el('delivery').hidden=false;
    notice('已生成 '+result.codes.length+' 张兑换码。');await records('generated');
  }catch(error){errorText(error);}finally{button.disabled=false;}
};
el('copy').onclick=async()=>{try{await navigator.clipboard.writeText(el('codes').value);notice('兑换码已复制。');}catch{el('codes').select();notice('已选中兑换码，请使用系统复制操作。');}};
for(const nav of document.querySelectorAll('nav[data-kind]'))nav.onclick=async event=>{
  const step=event.target.dataset.step;if(!step)return;const kind=nav.dataset.kind;
  try{await records(kind,pages[kind]+Number(step));}catch(error){errorText(error);}
};
