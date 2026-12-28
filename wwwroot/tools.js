/* Tools tab: Clipboard Center and Network Monitor. */
(() => {
  const pane = $('#pane-tools');
  const sw = (id, name) => `<div class="tl-row"><span>${name}</span><button class="switch" role="switch" id="${id}" aria-label="${name}"></button></div>`;
  pane.innerHTML = `
    <div class="tl-nav" role="tablist" aria-label="Tools"><button role="tab" data-page="clip">Clipboard</button><button role="tab" data-page="net">Network</button></div>
    <div class="tl-page" id="pgClip">
      <div class="tl-col">
        <input type="text" id="clSearch" placeholder="Search copied items" aria-label="Search copied items">
        <div class="tl-filter" id="clFilter">${['All', 'Text', 'Links', 'Images', 'Pinned'].map(f => `<button data-f="${f}" aria-pressed="${f === 'All'}">${f}</button>`).join('')}</div>
        <div class="tl-list" id="clList"></div>
      </div>
      <div class="tl-col">
        <div class="tl-card"><h3>Sync</h3>
          <div class="tl-status" id="clStatus"><i></i><span></span></div>
          ${sw('clOn', 'Clipboard sync')}${sw('clToPc', 'Phone copies go to this PC')}${sw('clToPhone', 'PC copies go to the phone')}${sw('clKeep', 'Keep history after closing')}
          <button class="btn" id="clGet">Get the phone’s clipboard now</button>
          <p class="tl-note">Text and links sync both ways. Images copied on this PC are kept here and can be saved to the phone’s gallery; images copied on the phone cannot be read. Copies that password managers mark private are skipped.</p>
        </div>
        <div class="tl-card"><h3>Send to phone</h3>
          <textarea id="clText" dir="auto" placeholder="Type or paste text or a link" aria-label="Text to send to the phone"></textarea>
          <button class="btn" id="clSendNow">Copy to phone</button>
        </div>
        <button class="ghost" id="clClear">Clear history (pinned items stay)</button>
      </div>
    </div>
    <div class="tl-page" id="pgNet">
      <div class="tl-col">
        <div class="tl-head"><h2 id="ntHead"></h2><button class="ghost" id="ntCopy">Copy report</button></div>
        <div class="tl-stats" id="ntStats"></div>
        <dl class="tl-facts" id="ntFacts"></dl>
        <div class="tl-card"><h3>Response time <span class="tl-note" id="ntRange"></span></h3>
          <svg class="tl-chart" viewBox="0 0 100 40" preserveAspectRatio="none" aria-label="Response time over the last minutes" role="img"><line x1="0" y1="39.5" x2="100" y2="39.5"/><polyline id="ntLine"/></svg>
        </div>
        <div class="tl-card"><h3>Advice</h3><div id="ntAdvice" class="tl-note"></div></div>
        <div class="tl-card"><h3>Connection history <button class="ghost" id="ntClear">Clear</button></h3><table><tbody id="ntLog"></tbody></table></div>
      </div>
      <div class="tl-col">
        <div class="tl-card" id="rmBox"><h3>Remote</h3>
          <div class="tl-keys" id="rmKeys">${[['back', 'Back'], ['home', 'Home'], ['recents', 'Recents'], ['prev', 'Previous'], ['play', 'Play/pause'], ['next', 'Next'], ['voldown', 'Vol −'], ['mute', 'Mute'], ['volup', 'Vol +']]
            .map(([k, n]) => `<button class="btn" data-key="${k}">${n}</button>`).join('')}</div>
          <button class="btn" id="rmShot">Save screenshot to this PC</button>
          <div class="tl-link"><input type="text" id="rmUrl" placeholder="https://" aria-label="Link to open on the phone"><button class="btn" id="rmOpen">Open</button></div>
          <p class="tl-note" id="rmNote"></p>
        </div>
        <div class="tl-card"><h3>Speed test</h3>
          <table><thead><tr><th>Connection</th><th>To phone</th><th>To PC</th></tr></thead><tbody id="ntSpeeds"></tbody></table>
          <button class="btn" id="ntSpeed">Test this connection</button>
          <p class="tl-note">Copies a 24 MB test file each way, then deletes it. Run it once on USB and once on Wi-Fi to compare them.</p>
        </div>
        <div class="tl-card"><h3>Packet loss</h3>
          <table><tbody id="ntDiag"></tbody></table>
          <button class="btn" id="ntRun">Run diagnostics</button>
          <p class="tl-note">Some routers and networks block ping, which shows as 100% loss.</p>
        </div>
      </div>
    </div>`;
  const q = s => pane.querySelector(s);
  const mk = (tag, cls, text) => el(tag, cls, text);
  const wireless = () => !!cur()?.wireless;
  const kind = () => wireless() ? 'Wi-Fi' : 'USB';

  let page = store.get('toolPage', 'clip') === 'clip' ? 'clip' : 'net';
  function showPage(p) {
    page = p; store.set('toolPage', p);
    pane.querySelectorAll('.tl-nav button').forEach(b => b.setAttribute('aria-selected', b.dataset.page === p));
    q('#pgClip').hidden = p !== 'clip'; q('#pgNet').hidden = p !== 'net';
    if (p === 'net') { paintRemote(); paintNet(); sample(true); } else paintClips();
  }
  pane.querySelectorAll('.tl-nav button').forEach(b => b.onclick = () => showPage(b.dataset.page));

  /* ---------- remote ---------- */
  function paintRemote() {
    q('#rmBox').querySelectorAll('button').forEach(b => b.disabled = !ready());
    q('#rmNote').textContent = ready() ? '' : 'Connect your phone to use these controls.';
    q('#rmNote').hidden = ready();
  }
  const tool = (cmd, extra) => ready() ? send({ cmd, serial: selected, ...extra }) : toast('Connect your phone first');
  q('#rmKeys').onclick = e => { const key = e.target.dataset.key; if (key) tool('tool.key', { key }); };
  q('#rmShot').onclick = () => tool('tool.shot');
  q('#rmOpen').onclick = () => { const url = q('#rmUrl').value.trim(); isLink(url) ? tool('tool.link', { url }) : toast('Enter a link that starts with http:// or https://'); };

  /* ---------- clipboard ---------- */
  let filter = 'All';
  const fits = { All: () => true, Text: c => c.kind === 'text' && !isLink(c.text), Links: c => c.kind === 'text' && isLink(c.text), Images: c => c.kind === 'image', Pinned: c => c.pin };
  q('#clFilter').onclick = e => { if (!e.target.dataset.f) return; filter = e.target.dataset.f; [...q('#clFilter').children].forEach(b => b.setAttribute('aria-pressed', b.dataset.f === filter)); paintClips(); };
  const C = Object.assign({ on: false, toPc: true, toPhone: true, keep: true }, store.get('clipSettings', {}));
  let clips = C.keep ? store.get('clips', []) : [];
  let clipOn = false, problem = '', asked = null;
  const saveClips = () => store.set('clips', C.keep ? clips : clips.filter(c => c.pin));
  const isLink = t => /^https?:\/\/\S+$/i.test(t.trim());

  function sync(force) {
    const serial = C.on && ready() ? selected : null;
    if (serial && (force || asked !== serial)) { asked = serial; send({ cmd: 'clipStart', serial, toPc: C.toPc, toPhone: C.toPhone }); }
    else if (!serial && (asked || force)) { asked = null; clipOn = false; send({ cmd: 'clipStop' }); }
    paintClipSide();
  }
  function add(m) {
    const same = c => c.kind === m.kind && (m.kind === 'image' ? c.file === m.file : c.text === m.text);
    const old = clips.find(same);
    clips = clips.filter(c => !same(c));
    clips.unshift({ kind: m.kind, text: m.text, file: m.file, thumb: m.thumb, from: m.from, time: m.time, pin: !!old?.pin });
    let spare = 0;
    clips = clips.filter(c => {
      const keep = c.pin || ++spare <= (c.kind === 'image' ? 60 : 200);
      if (!keep && c.file) send({ cmd: 'clipForget', file: c.file });
      return keep;
    });
    // thumbnails are the bulk of the storage, so only the newest keep theirs
    clips.filter(c => c.kind === 'image' && !c.pin).slice(20).forEach(c => delete c.thumb);
    saveClips(); if (tab === 'tools' && page === 'clip') paintClips();
  }
  function remove(c) { clips = clips.filter(x => x !== c); if (c.file) send({ cmd: 'clipForget', file: c.file }); saveClips(); paintClips(); }
  function paintClips() {
    const term = q('#clSearch').value.trim().toLocaleLowerCase();
    const list = [...clips].sort((a, b) => b.pin - a.pin || b.time - a.time).filter(fits[filter]).filter(c => !term || (c.text || '').toLocaleLowerCase().includes(term)).slice(0, 100);
    const box = q('#clList');
    box.replaceChildren(...list.map(c => {
      const n = mk('article', 'tl-clip'); n.dataset.pin = c.pin;
      if (c.thumb) { const i = mk('img'); i.src = c.thumb; i.alt = c.text; n.append(i); }
      else { const p = mk('p', '', c.text.slice(0, 600)); p.dir = 'auto'; n.append(p); }
      const foot = mk('footer');
      foot.append(mk('small', '', `${c.from === 'phone' ? 'Phone' : 'This PC'} · ${new Date(c.time).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })}`));
      const act = (label, fn) => { const b = mk('button', 'ghost', label); b.onclick = fn; foot.append(b); };
      act('Copy', () => send({ cmd: 'clipCopy', text: c.file ? '' : c.text, file: c.file || '' }));
      if (c.kind === 'image') act('Save to phone', () => ready() ? send({ cmd: 'clipPush', serial: selected, file: c.file }) : toast('Connect your phone first'));
      else act('To phone', () => send({ cmd: 'clipSend', text: c.text }));
      if (c.kind === 'text' && isLink(c.text)) act('Open', () => send({ cmd: 'clipOpen', url: c.text.trim() }));
      act(c.pin ? 'Unpin' : 'Pin', () => { c.pin = !c.pin; saveClips(); paintClips(); });
      act('Delete', () => remove(c));
      n.append(foot); return n;
    }));
    if (!list.length) box.append(mk('div', 'tl-empty', term || (filter !== 'All' && clips.length) ? 'Nothing matches.' : C.on ? 'Copy something on the phone or this PC and it appears here.' : 'Turn on Clipboard sync to start collecting copies.'));
  }
  function paintClipSide() {
    const s = q('#clStatus'); s.dataset.on = clipOn;
    s.lastElementChild.textContent = !C.on ? 'Off' : !ready() ? 'Waiting for the phone' : clipOn ? 'Connected' : problem || 'Connecting…';
    [['clOn', 'on'], ['clToPc', 'toPc'], ['clToPhone', 'toPhone'], ['clKeep', 'keep']].forEach(([id, k]) => q('#' + id).setAttribute('aria-checked', C[k]));
    q('#clGet').disabled = q('#clSendNow').disabled = !clipOn;
  }
  [['clOn', 'on'], ['clToPc', 'toPc'], ['clToPhone', 'toPhone'], ['clKeep', 'keep']].forEach(([id, k]) => q('#' + id).onclick = () => {
    C[k] = !C[k]; store.set('clipSettings', C); problem = '';
    if (k === 'keep') saveClips(); else sync(true);
    paintClipSide(); paintClips();
  });
  q('#clSearch').oninput = paintClips;
  q('#clGet').onclick = () => send({ cmd: 'clipGet' });
  q('#clSendNow').onclick = () => { const t = q('#clText').value; if (!t) return toast('Type something first'); send({ cmd: 'clipSend', text: t }); add({ kind: 'text', text: t, from: 'pc', time: Date.now() }); };
  q('#clClear').onclick = () => { clips.filter(c => !c.pin && c.file).forEach(c => send({ cmd: 'clipForget', file: c.file })); clips = clips.filter(c => c.pin); saveClips(); paintClips(); };

  /* ---------- network ---------- */
  let pings = [], last = null, rate = null, link = null, linkFor = null, count = 0, busy = false;
  let log = store.get('netlog', []), speeds = store.get('netspeeds', {}), diag = null, running = {};
  const known = new Map();
  const note = text => { log.unshift({ time: Date.now(), text }); log = log.slice(0, 60); store.set('netlog', log); };

  function sample(wifiNow) {
    if (tab !== 'tools' || page !== 'net' || document.hidden || !ready() || busy) return;
    busy = true; setTimeout(() => busy = false, 8000);       // never stack samples on a slow link
    send({ cmd: 'netSample', serial: selected, wifi: wifiNow || count++ % 4 === 0 });
  }
  setInterval(() => sample(false), 3000);

  const size = b => b == null ? '–' : b > 1048576 ? (b / 1048576).toFixed(1) + ' MB/s' : (b / 1024).toFixed(0) + ' KB/s';
  function paintNet() {
    if (tab !== 'tools' || page !== 'net') return;
    const ok = pings.filter(p => p >= 0), now = pings.at(-1);
    const avg = ok.length ? Math.round(ok.reduce((a, b) => a + b, 0) / ok.length) : null;
    const quality = !ready() ? 'No phone' : now == null ? 'Measuring' : now < 0 ? 'No reply' : now < 60 ? 'Excellent' : now < 150 ? 'Good' : now < 350 ? 'Fair' : 'Poor';
    const jitter = ok.length > 1 ? Math.round(ok.slice(1).reduce((s, p, i) => s + Math.abs(p - ok[i]), 0) / (ok.length - 1)) : null;
    const loss = pings.length ? Math.round((pings.length - ok.length) / pings.length * 100) : null;
    q('#ntHead').textContent = !ready() ? 'No phone connected' : `${quality} connection over ${kind()}`;
    const stats = [['Response', now >= 0 ? now + ' ms' : '–'], ['Average', avg != null ? avg + ' ms' : '–'], ['Jitter', jitter != null ? jitter + ' ms' : '–'], ['Missed', loss != null ? loss + '%' : '–']];
    const facts = [['Phone Wi-Fi ↓', size(rate?.down)], ['Phone Wi-Fi ↑', size(rate?.up)], ['Mobile data ↓', size(rate?.mdown)], ['Mobile data ↑', size(rate?.mup)],
      ['Network', link?.ssid || '–'], ['Wi-Fi signal', link ? link.rssi + ' dBm' : '–'], ['Link speed', link?.speed ? link.speed + ' Mbps' : '–'], ['Band', link?.mhz ? (link.mhz > 5900 ? '6 GHz' : link.mhz > 4900 ? '5 GHz' : '2.4 GHz') : '–']];
    const pair = cls => ([a, b]) => { const d = mk('div', cls); d.append(mk('span', '', a), mk('b', '', b)); return d; };
    q('#ntStats').replaceChildren(...stats.map(pair('tl-stat')));
    q('#ntFacts').replaceChildren(...facts.map(pair('')));
    report = [q('#ntHead').textContent, ...[...stats, ...facts].map(x => x.join(': '))].join('\n');
    const top = Math.max(100, ...ok);
    q('#ntLine').setAttribute('points', pings.map((p, i) => `${(i + 120 - pings.length) / 119 * 100},${p < 0 ? 1 : 39 - p / top * 37}`).join(' '));
    q('#ntRange').textContent = `top of chart ${top} ms · last ${pings.length} checks`;
    const tips = [];
    if (!ready()) tips.push('Connect your phone to see advice.');
    else {
      const lost = pings.slice(-24).filter(p => p < 0).length;
      if (lost >= 2) tips.push('Replies are being missed. Move closer to the router, or use a USB cable.');
      if (avg > 150) tips.push('Responses are slow. A USB cable gives the lowest delay.');
      if (wireless() && link?.rssi < -70) tips.push('The phone’s Wi-Fi signal is weak. Move it closer to the router.');
      if (wireless() && link?.mhz && link.mhz < 4900) tips.push('The phone is on the 2.4 GHz band. 5 GHz is faster if your router offers it.');
      if (diag?.some(d => d.loss > 2 && d.loss < 100)) tips.push('Packets are being lost. Restart the router or try another network.');
      if (!tips.length) tips.push('No problems seen on this connection.');
    }
    q('#ntAdvice').replaceChildren(...tips.map(t => mk('div', '', t)));
    q('#ntLog').replaceChildren(...(log.length ? log : [{ text: 'No connections or interruptions recorded yet.' }]).slice(0, 30).map(e => {
      const tr = mk('tr'); tr.append(mk('td', '', e.time ? new Date(e.time).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit' }) : ''), mk('td', '', e.text)); return tr;
    }));
    const row = cells => { const tr = mk('tr'); cells.forEach(c => tr.append(mk('td', '', c))); return tr; };
    q('#ntSpeeds').replaceChildren(...['USB', 'Wi-Fi'].map(k => row([k, speeds[k] ? speeds[k].toPhone + ' MB/s' : '–', speeds[k] ? speeds[k].toPc + ' MB/s' : '–'])));
    q('#ntDiag').replaceChildren(...(diag || []).map(d => row([d.name, d.loss == null ? 'no result' : d.loss + '% lost', d.ms != null ? d.ms + ' ms' : ''])));
    q('#ntSpeed').disabled = !ready() || !!running.speed; q('#ntSpeed').textContent = running.speed ? 'Testing…' : 'Test this connection';
    q('#ntRun').disabled = !ready() || !!running.diag; q('#ntRun').textContent = running.diag ? 'Checking…' : 'Run diagnostics';
  }
  let report = '';
  q('#ntCopy').onclick = () => send({ cmd: 'clipCopy', text: report, file: '' });
  q('#ntClear').onclick = () => { log = []; store.set('netlog', log); paintNet(); };
  q('#ntSpeed').onclick = () => { running.speed = kind(); paintNet(); send({ cmd: 'netSpeed', serial: selected }); };
  q('#ntRun').onclick = () => { running.diag = true; diag = null; paintNet(); send({ cmd: 'netDiag', serial: selected }); };

  let missed = false;
  function devicesChanged() {
    const now = new Map(devices.filter(d => d.state === 'device').map(d => [d.serial, `${devName(d)} on ${d.wireless ? 'Wi-Fi' : 'USB'}`]));
    now.forEach((n, s) => { if (!known.has(s)) note('Connected: ' + n); });
    known.forEach((n, s) => { if (!now.has(s)) note('Disconnected: ' + n); });
    known.clear(); now.forEach((n, s) => known.set(s, n));
    if (linkFor !== selected) { linkFor = selected; pings = []; last = rate = link = diag = null; missed = false; }
    sync(false); paintNet(); paintRemote();
  }

  addEventListener('zlink-tab', e => { if (e.detail === 'tools') { showPage(page); paintClipSide(); } });
  $('#devices')?.addEventListener('click', () => setTimeout(devicesChanged));
  host?.addEventListener('message', ({ data: m }) => {
    switch (m.type) {
      case 'devices': setTimeout(devicesChanged); break;      // after the page has updated its device list
      case 'clipState': clipOn = m.on && C.on; problem = m.problem || ''; paintClipSide(); break;
      case 'clip': add(m); break;
      case 'ping':
        if (m.serial !== selected) break;
        pings.push(m.ms); if (pings.length > 120) pings.shift();
        if (m.ms < 0 && !missed) note('Phone stopped responding');
        if (m.ms >= 0 && missed) note('Phone is responding again');
        missed = m.ms < 0; paintNet(); break;
      case 'netSample':
        busy = false;
        if (m.serial !== selected || !m.ok) break;
        if (last) { const s = (m.time - last.time) / 1000, d = k => Math.max(0, m[k] - last[k]) / s; if (s > 0) rate = { down: d('rx'), up: d('tx'), mdown: d('mrx'), mup: d('mtx') }; }
        last = m; if (m.wifiAsked) link = m.wifi; paintNet(); break;
      case 'netDiag': running.diag = false; if (m.serial === selected) diag = m.tests; paintNet(); break;
      case 'netSpeed':
        if (m.error) toast(m.error); else { speeds[running.speed || kind()] = { toPhone: m.toPhone, toPc: m.toPc }; store.set('netspeeds', speeds); }
        running.speed = null; paintNet(); break;
    }
  });
  showPage(page);
})();
