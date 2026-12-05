(() => {
  const dialog = document.querySelector('#voucher');
  const el = id => document.getElementById('voucher-'+id);
  const form = el('form'), code = el('code'), existingKey = el('key');
  const note = el('status'), ticket = el('ticket');
  const encoder = new TextEncoder();
  const storageKey = 'safecode-pending-voucher';
  const hex = bytes => Array.from(new Uint8Array(bytes), b => b.toString(16).padStart(2,'0')).join('');
  const random = () => hex(crypto.getRandomValues(new Uint8Array(32)));
  const hash = text => crypto.subtle.digest('SHA-256',encoder.encode(text));
  const money = cents => (cents/100).toFixed(2)+' 美元';
  let topup = false, token = '', proof = '', box = '', epoch = 0, timer;
  function remember(value) {
    token = value;
    try {
      if (value) sessionStorage.setItem(storageKey,value);
      else sessionStorage.removeItem(storageKey);
    } catch { /* The current tab still holds its operation when storage is disabled. */ }
  }
  async function call(action, body) {
    const response = await fetch('/site/voucher/'+action,{method:'POST',credentials:'omit',cache:'no-store',
      headers:{'Content-Type':'application/json'},body:JSON.stringify(body)});
    const data = await response.json();
    if (!response.ok) {
      const error = new Error(data.error || '兑换服务暂时不可用，请稍后重试。');
      error.status = response.status;
      throw error;
    }
    return data;
  }
  function mode(recharge) {
    topup = recharge;
    el('existing').hidden = !recharge;
    existingKey.required = recharge;
    existingKey.value = '';
    el('title').textContent = recharge ? '给已有 API Key 充值' : '使用兑换码';
    form.querySelector('[type="submit"]').textContent = recharge ? '确认充值' : '领取 API Key';
    el('mode').textContent = recharge ? '返回领取新 API Key' : '给已有 API Key 充值';
    note.textContent = '';
  }
  const current = id => id===epoch && dialog.open;
  function retry(id, message, delay) {
    note.textContent = message;
    clearTimeout(timer);
    timer = setTimeout(()=>update(id,'status'),delay);
  }
  async function update(id, action, extra={}) {
    if (!current(id)) return;
    const requestToken = token;
    try {
      const data = await call(action,{token:requestToken,...extra});
      if (!current(id)) return;
      if (data.state==='pending') {
        retry(id,'本站网关正在记账，请稍候…',2000);
        return;
      }
      if (data.state==='ready' || (data.state==='used' && box)) {
        if (data.box) box = data.box;
        const bytes = Uint8Array.from(atob(box.replace(/-/g,'+').replace(/_/g,'/')),c=>c.charCodeAt(0));
        const key = await crypto.subtle.importKey('raw',await hash('voucher-key:'+requestToken),'AES-GCM',false,['decrypt']);
        const plain = await crypto.subtle.decrypt({name:'AES-GCM',iv:bytes.slice(0,12)},key,bytes.slice(12));
        if (!current(id)) return;
        // Only this live page may acknowledge and reveal the prepared ticket.
        await call('take',{token:requestToken,proof});
        if (!current(id)) return;
        ticket.value = new TextDecoder().decode(plain);
        el('result').hidden = false;
        note.textContent = '已领取 '+money(data.cents)+'额度。';
      } else if (data.state==='used') {
        note.textContent = data.topup ? '充值成功，已加 '+money(data.cents)+'。充值后余额为 '+money(data.balance_cents)+'。' : '这把 API Key 已领取，请使用当时保存的 Key。';
      } else {
        note.textContent = '这把 API Key 无法充值，请核对后重试。兑换码仍可使用。';
        form.hidden = false;
      }
      remember(''); box = '';
    } catch (error) {
      if (!current(id)) return;
      if (error.status>=400 && error.status<500) {
        remember(''); box = ''; form.hidden = false;
        note.textContent = error.message;
      } else {
        retry(id,'暂时未能确认兑换结果，正在重新连接，请保留此窗口。',3500);
      }
    }
  }
  function clearView() {
    clearTimeout(timer); ++epoch;
    code.value = existingKey.value = ticket.value = '';
    el('result').hidden = true;
    note.textContent = '';
  }
  el('open').addEventListener('click',()=>{
    clearView(); mode(false);
    try { token = sessionStorage.getItem(storageKey) || token; } catch {}
    if (!proof) proof = random();
    form.hidden = !!token;
    dialog.showModal();
    if (token) update(epoch,'status'); else code.focus();
  });
  dialog.addEventListener('close',clearView);
  window.addEventListener('pagehide',()=>{clearView(); if(dialog.open) dialog.close();});
  el('mode').addEventListener('click',()=>mode(!topup));
  form.addEventListener('submit',async event=>{
    event.preventDefault();
    if (token || form.hidden) return;
    const id=epoch;
    form.hidden = true;
    try {
      const target = topup ? hex(await hash(existingKey.value.trim())) : null;
      if (!current(id)) return;
      remember(random()); proof = random(); box = '';
      const value = code.value.trim();
      existingKey.value = '';
      note.textContent = '正在验证兑换码…';
      await update(id,'start',{code:value,target});
    } catch {
      if (current(id)) { form.hidden = false; note.textContent = '此浏览器无法安全兑换，请用新版浏览器通过 HTTPS 打开官网。'; }
    }
  });
  el('copy').addEventListener('click',async ()=>{
    try {
      await navigator.clipboard.writeText(ticket.value);
      note.textContent = 'API Key 已复制，请妥善保存。';
    } catch {
      ticket.focus(); ticket.select();
      note.textContent = '已选中 API Key，请使用系统复制操作保存。';
    }
  });
})();
