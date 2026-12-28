(() => {
const pane = $('#pane-nearby');
pane.innerHTML = `
<aside>
  <button class="btn" id="nbPower"></button>
  <div id="nbPair" hidden>
    <img id="nbQr" alt="Pairing QR code">
    <p>Scan with the phone camera, or open <b id="nbUrl"></b> and enter code <b id="nbCode"></b>.</p>
    <button class="btn" id="nbAdb">Open on connected phone</button>
  </div>
  <h3>Paired devices</h3><div id="nbDevices" data-empty="No devices paired yet."></div>
  <h3>PCs on this network</h3><div id="nbPeers" data-empty="Other PCs appear here when their sharing is on."></div>
</aside>
<section>
  <header><div><h2 id="nbHead"></h2><small id="nbSum"></small></div><button class="btn" id="nbSend">Send files</button></header>
  <progress id="nbTotal" hidden></progress>
  <header><h3>Transfers</h3><span id="nbBulk" hidden><button class="btn" data-ok="0">Decline all</button> <button class="btn" data-ok="1">Accept all</button></span></header>
  <div id="nbItems" data-empty="Drop files here, or onto a device to send to it."></div>
  <header><h3>History</h3><span><button class="btn" id="nbFolder">Open folder</button> <button class="btn" id="nbClear">Clear</button></span></header>
  <div class="nb-find"><select id="nbDir" aria-label="Show"><option value="">All</option><option value="in">Received</option><option value="out">Sent</option></select><input type="search" id="nbFind" placeholder="Search by file or device" aria-label="Search history"></div>
  <div id="nbHistory" data-empty="Finished transfers are listed here."></div>
</section>`;
let on = false, target = '', last;
const ext = n => n.includes('.') ? n.split('.').pop().slice(0, 4) : 'file';
const cmd = (c, extra) => send({ cmd: c, ...extra });
const bytes = n => n < 1e6 ? Math.ceil(n / 1e3) + ' KB' : n < 1e9 ? (n / 1e6).toFixed(1) + ' MB' : (n / 1e9).toFixed(2) + ' GB';
const left = s => s < 60 ? Math.ceil(s) + ' s left' : Math.ceil(s / 60) + ' min left';
const button = (text, fn) => { const b = el('button', 'btn', text); b.onclick = fn; return b; };

// keyed rows are updated in place, so buttons stay clickable while progress changes
function list(box, data, paint) {
  const old = new Map([...box.children].map(n => [n.dataset.id, n]));
  data.forEach((d, i) => {
    const id = d.id + (d.state || '');
    let row = old.get(id);
    if (!row) {
      row = el('div', 'nb-row'); row.dataset.id = id;
      row.append(el('b'), el('small'), el('progress'), el('span'));
    }
    old.delete(id);
    paint(d, row, ...row.children);
    if (box.children[i] !== row) box.insertBefore(row, box.children[i] || null);
  });
  old.forEach(n => n.remove());
}
const words = { waiting: 'Waiting for approval', ready: 'Queued', done: 'Done', declined: 'Declined', failed: 'Failed', cancelled: 'Cancelled' };

function render(s) {
  last = s; on = s.on;
  const moving = s.items.filter(t => t.state === 'active'), sum = k => moving.reduce((a, t) => a + t[k], 0);
  const asking = s.items.filter(t => t.dir === 'in' && t.state === 'waiting');
  $('#nbHead').textContent = !on ? 'Sharing is off' : moving.length ? `Moving ${moving.length} ${moving.length > 1 ? 'files' : 'file'}` : s.devices.length ? 'Ready to share' : 'Waiting for a device';
  $('#nbSum').textContent = !on ? 'Turn sharing on, scan the code, then send files.' : moving.length ? `${bytes(sum('speed'))}/s in total` : `${s.devices.filter(d => d.online).length} online`;
  $('#nbTotal').hidden = !moving.length; $('#nbTotal').max = sum('size') || 1; $('#nbTotal').value = sum('done');
  $('#nbBulk').hidden = asking.length < 2;
  $('#nbPower').textContent = on ? 'Turn sharing off' : 'Turn sharing on';
  $('#nbPair').hidden = !on;
  if (on) { if ($('#nbQr').src !== s.qr) $('#nbQr').src = s.qr; $('#nbUrl').textContent = s.url; $('#nbCode').textContent = s.code; }
  if (!s.devices.some(d => d.id === target)) target = s.devices[0]?.id || '';
  list($('#nbDevices'), s.devices, (d, row, name, info, bar, act) => {
    row.dataset.to = d.id; row.setAttribute('aria-current', d.id === target);
    name.textContent = d.name; info.textContent = d.online ? 'Online' : 'Not reachable'; bar.hidden = true;
    row.onclick = () => { target = d.id; render(s); };
    if (!act.firstChild) act.append(button('', e => { e.stopPropagation(); cmd('nbAuto', { id: d.id }); }), button('Remove', e => { e.stopPropagation(); cmd('nbForget', { id: d.id }); }));
    act.firstChild.textContent = d.auto ? 'Auto-accept on' : 'Auto-accept off';
  });
  list($('#nbPeers'), s.peers, (p, row, name, info, bar, act) => {
    name.textContent = p.name; info.textContent = p.url; bar.hidden = true;
    if (!act.firstChild) act.append(button('Connect', () => cmd('clipOpen', { url: p.url })));
  });
  list($('#nbItems'), s.items, (t, row, name, info, bar, act) => {
    name.textContent = t.name; row.dataset.ext = ext(t.name);
    const active = t.state === 'active';
    info.textContent = `${t.dir === 'in' ? 'From' : 'To'} ${t.who}, ` + (active
      ? `${bytes(t.done)} of ${bytes(t.size)}, ${bytes(t.speed)}/s${t.speed ? ', ' + left((t.size - t.done) / t.speed) : ''}`
      : `${bytes(t.size)}, ${words[t.state]}`);
    bar.hidden = !active; bar.max = t.size || 1; bar.value = t.done;
    if (act.firstChild) return;
    if (t.dir === 'in' && t.state === 'waiting') act.append(button('Accept', () => cmd('nbAnswer', { id: t.id, ok: '1' })), button('Decline', () => cmd('nbAnswer', { id: t.id, ok: '0' })));
    else act.append(button('Cancel', () => cmd('nbCancel', { id: t.id })));
  });
  const term = $('#nbFind').value.toLowerCase(), dir = $('#nbDir').value;
  list($('#nbHistory'), s.history.filter(t => (!dir || t.dir === dir) && (t.name + ' ' + t.who).toLowerCase().includes(term)), (t, row, name, info, bar, act) => {
    name.textContent = t.name; bar.hidden = true; row.dataset.ext = ext(t.name);
    if (t.dir === 'in' && t.state === 'done' && !act.firstChild) act.append(button('Show in folder', () => cmd('nbReveal', { name: t.name })));
    info.textContent = `${t.dir === 'in' ? 'From' : 'To'} ${t.who}, ${bytes(t.size)}, ${words[t.state]}, ${new Date(t.at).toLocaleString()}`;
  });
}

$('#nbFind').oninput = $('#nbDir').onchange = () => last && render(last);
$('#nbBulk').onclick = e => { const ok = e.target.dataset.ok; if (ok) last.items.filter(t => t.dir === 'in' && t.state === 'waiting').forEach(t => cmd('nbAnswer', { id: t.id, ok })); };
$('#nbPower').onclick = () => cmd(on ? 'nbStop' : 'nbStart');
$('#nbSend').onclick = () => cmd('nbPick', { to: target });
$('#nbClear').onclick = () => cmd('nbClear');
$('#nbFolder').onclick = () => cmd('nbFolder');
$('#nbAdb').onclick = () => cmd('nbAdb', { serial: selected });

const dragging = e => tab === 'nearby' && e.dataTransfer?.types.includes('Files');
addEventListener('dragover', e => { if (dragging(e)) { e.preventDefault(); pane.dataset.drag = 'true'; } });
addEventListener('dragleave', e => { if (!e.relatedTarget) delete pane.dataset.drag; });
addEventListener('drop', e => {
  if (!dragging(e)) return;
  e.preventDefault(); delete pane.dataset.drag;
  const to = e.target.closest?.('[data-to]')?.dataset.to || target;
  host?.postMessageWithAdditionalObjects(JSON.stringify({ cmd: 'nbDrop', to }), e.dataTransfer.files);
});

let waiting = 0;
host?.addEventListener('message', ({ data }) => {
  if (data.type !== 'nb') return;
  const n = data.items.filter(t => t.dir === 'in' && t.state === 'waiting').length;
  if (n > waiting && tab !== 'nearby') toast('Incoming files are waiting in Nearby Share');
  waiting = n;
  render(data);
});
cmd('nbList');
})();
