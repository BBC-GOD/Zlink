(() => {
  const all = s => document.querySelectorAll(s);
  // Icons (Lucide style, inline so the app works offline)
  const I = {
    mirror: '<rect x="6" y="2" width="12" height="20" rx="2"/><path d="M12 18h.01"/>',
    files: '<path d="M8 3 4 7l4 4M4 7h16M16 21l4-4-4-4M20 17H4"/>',
    dash: '<rect x="3" y="3" width="7" height="9" rx="1"/><rect x="14" y="3" width="7" height="5" rx="1"/><rect x="14" y="12" width="7" height="9" rx="1"/><rect x="3" y="16" width="7" height="5" rx="1"/>',
    audio: '<path d="M11 5 6 9H2v6h4l5 4zM15.5 8.5a5 5 0 0 1 0 7M19 5a10 10 0 0 1 0 14"/>',
    Mouse: '<rect x="5" y="2" width="14" height="20" rx="7"/><path d="M12 6v4"/>',
    Keyboard: '<rect x="2" y="4" width="20" height="16" rx="2"/><path d="M6 8h.01M10 8h.01M14 8h.01M18 8h.01M8 12h.01M12 12h.01M16 12h.01M7 16h10"/>',
    Resolution: '<path d="M15 3h6v6M9 21H3v-6M21 3l-7 7M3 21l7-7"/>',
    'Frame rate': '<path d="m12 14 4-4M3.34 19a10 10 0 1 1 17.32 0"/>',
    Quality: '<path d="M4 21v-7M4 10V3M12 21v-9M12 8V3M20 21v-5M20 12V3M2 14h4M10 8h4M18 16h4"/>',
    wifi: '<path d="M5 13a10 10 0 0 1 14 0M8.5 16.4a5 5 0 0 1 7 0M2 8.8a15 15 0 0 1 20 0M12 20h.01"/>',
    photos: '<rect x="3" y="3" width="18" height="18" rx="2"/><circle cx="9" cy="9" r="2"/><path d="m21 15-5-5L5 21"/>',
    videos: '<rect x="2" y="6" width="14" height="12" rx="2"/><path d="m16 10 6-3v10l-6-3"/>',
    music: '<path d="M9 18V5l12-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="18" cy="16" r="3"/>',
    docs: '<path d="M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8zM14 2v6h6"/>',
    reload: '<path d="M21 12a9 9 0 1 1-3-6.7L21 8M21 3v5h-5"/>',
    mini: '<rect x="3" y="3" width="18" height="18" rx="2"/><rect x="12" y="12" width="6" height="6"/>',
    check: '<path d="m4 12 5 5L20 6"/>', x: '<path d="M6 6l12 12M18 6 6 18"/>',
    save: '<path d="M12 3v12m-5-5 5 5 5-5M5 21h14"/>',
    tools: '<rect x="4" y="4" width="7" height="7" rx="1.5"/><rect x="13" y="13" width="7" height="7" rx="1.5"/><path d="M14 7.5h6M17 4.5v6M4 16.5h7"/>',
    webcam: '<circle cx="12" cy="10" r="7"/><circle cx="12" cy="10" r="2.5"/><path d="M7 21h10M12 17v4"/>',
    log: '<path d="M22 12h-4l-3 9L9 3l-3 9H2"/>'
  };
  const add = (el, k) => el && I[k] && el.insertAdjacentHTML('afterbegin', `<svg class="lg-ico" viewBox="0 0 24 24" aria-hidden="true">${I[k]}</svg>`);
  all('.tabs button').forEach(b => add(b, b.dataset.tab));
  all('.row h3').forEach(h => add(h, h.textContent.startsWith('Phone sound') ? 'audio' : h.textContent.trim()));
  add(document.querySelector('.wifi summary'), 'wifi');
  add(document.querySelector('.log summary'), 'log');
  for (const [id, k] of Object.entries({ dMini: 'mini', dCustom: 'Quality', selAll: 'check', selClear: 'x', selSave: 'save' })) add(document.getElementById(id), k);

  // share the theme with the mirror controls window
  const root = document.documentElement, share = () => { try { localStorage.setItem('lg-theme', root.dataset.theme || 'dark'); } catch {} };
  share(); new MutationObserver(share).observe(root, { attributeFilter: ['data-theme'] });

  dispatchEvent(new Event('resize')); // tab lens re-measures with icons

  // Sliding pill inside segmented controls
  all('.seg').forEach(seg => {
    const pill = document.createElement('span'); pill.className = 'lg-pill'; seg.prepend(pill);
    const move = () => {
      const on = seg.querySelector('[aria-checked="true"]');
      pill.hidden = !on; if (!on) return;
      pill.style.width = on.offsetWidth + 'px'; pill.style.height = on.offsetHeight + 'px';
      pill.style.translate = `${on.offsetLeft}px ${on.offsetTop}px`;
    };
    new MutationObserver(move).observe(seg, { subtree: true, attributeFilter: ['aria-checked'] });
    new ResizeObserver(move).observe(seg);
  });

  // Slider fill
  const fill = r => r.style.setProperty('--fill', (r.value - r.min) / (r.max - r.min) * 100 + '%');
  all('.range input').forEach(r => {
    fill(r); r.addEventListener('input', () => fill(r));
    // repaint only when the app sets the value, instead of checking twice a second
    const d = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value');
    Object.defineProperty(r, 'value', { configurable: true, get: () => d.get.call(r), set: v => { d.set.call(r, v); fill(r); } });
  });
})();
