/* Webcam tab: decodes the phone camera, applies zoom and picture settings on the GPU, feeds "Zlink Camera". */
(() => {
  const pane = $('#pane-webcam');
  const PICTURE = [ // key, label, min, max, step, neutral
    ['exposure', 'Exposure', -2, 2, .1, 0], ['brightness', 'Brightness', -.5, .5, .01, 0], ['contrast', 'Contrast', .5, 1.8, .01, 1],
    ['saturation', 'Saturation', 0, 2, .01, 1], ['warmth', 'Warmth', -1, 1, .02, 0], ['tint', 'Tint', -1, 1, .02, 0], ['sharpness', 'Sharpness', 0, 2, .05, 0]];
  const neutral = () => Object.fromEntries(PICTURE.map(p => [p[0], p[5]]));
  const S = Object.assign({ camera: '', height: 720, fps: 30, mirror: false, flip: false, rotate: 0, grid: false, timer: false, share: true }, neutral(), store.get('webcam', {}));
  const save = () => store.set('webcam', S);
  const view = { z: 1, x: .5, y: .5 };          // digital zoom and its centre, never saved
  let cameras = [], camError = '', infoFor = null, state = 'stopped', phoneZoom = 1, torch = false;
  let driver = null, inUse = false;

  pane.innerHTML = `
    <section class="wc-main">
      <div class="wc-fit"><div class="wc-view">
        <canvas width="1280" height="720"></canvas>
        <div class="wc-grid" hidden></div>
        <div class="wc-empty"><b></b><span></span></div>
        <div class="wc-badge" hidden></div><div class="wc-count" hidden></div>
      </div></div>
      <div class="wc-bar">
        <button class="go" id="wcStart">Start webcam</button>
        <button class="btn" id="wcShot">Take photo</button>
        <button class="btn" id="wcRec" aria-pressed="false">Record</button>
        <button class="btn" id="wcTimer" aria-pressed="false">3 s timer</button>
        <button class="btn" id="wcGrid" aria-pressed="false">Grid</button>
      </div>
      <div class="wc-cam"><span></span><button class="btn" id="wcDriver"></button><button class="switch" role="switch" id="wcShare" aria-label="Send video to Zlink Camera"></button></div>
    </section>
    <aside class="wc-side">
      <div class="wc-card"><h3>Camera</h3>
        <div class="wc-row"><span>Lens</span><select id="wcLens" aria-label="Lens"></select></div>
        <div class="wc-row"><span>Resolution</span><div class="seg" role="radiogroup" data-w="height"><button role="radio" data-v="720">720p</button><button role="radio" data-v="1080">1080p</button></div></div>
        <div class="wc-row"><span>Frame rate</span><div class="seg" role="radiogroup" data-w="fps"><button role="radio" data-v="30">30</button><button role="radio" data-v="60">60</button></div></div>
        <div class="wc-row"><span>Phone zoom</span><span><button class="btn" id="wcOut" aria-label="Zoom the phone out">−</button> <output id="wcPz">1.0×</output> <button class="btn" id="wcIn" aria-label="Zoom the phone in">+</button></span></div>
        <div class="wc-row"><span>Flashlight</span><button class="switch" role="switch" id="wcTorch" aria-label="Flashlight" aria-checked="false"></button></div>
      </div>
      <div class="wc-card"><h3>Zoom and position <button class="ghost" id="wcZr">Reset</button></h3>
        <label class="wc-slide range"><span>Zoom</span><input type="range" id="wcZoom" min="1" max="8" step="0.05" value="1"><output></output></label>
        <div class="wc-aim" tabindex="0" role="application" aria-label="Zoom target. Drag the ball, or use the arrow keys."><i class="wc-seen"></i><i class="wc-ball"></i></div>
        <div class="wc-note">Drag the ball to zoom in on that spot. Double-click it to go back to the middle. You can also scroll or drag on the picture.</div>
      </div>
      <div class="wc-card"><h3>Picture <button class="ghost" id="wcPr">Reset</button></h3>
        ${PICTURE.map(([k, n, min, max, step]) => `<label class="wc-slide range"><span>${n}</span><input type="range" data-p="${k}" min="${min}" max="${max}" step="${step}"><output></output></label>`).join('')}
      </div>
      <div class="wc-card"><h3>Orientation</h3>
        <div class="wc-row"><button class="btn" id="wcMirror">Mirror</button><button class="btn" id="wcFlip">Flip</button><button class="btn" id="wcRotate">Rotate 90°</button></div>
      </div>
    </aside>`;

  const q = s => pane.querySelector(s);
  const box = q('.wc-view'), canvas = q('canvas');

  /* ---------- drawing ---------- */
  const gl = canvas.getContext('webgl2', { antialias: false, alpha: false, powerPreference: 'low-power' });
  let program, uni = {}, texture, frameSize = null, pbo, fence = null, pboSize = [0, 0];
  function setup() {
    const shader = (type, src) => { const s = gl.createShader(type); gl.shaderSource(s, src); gl.compileShader(s); if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s)); return s; };
    program = gl.createProgram();
    gl.attachShader(program, shader(gl.VERTEX_SHADER, `#version 300 es
      void main() { gl_Position = vec4(vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2. - 1., 0, 1); }`));
    gl.attachShader(program, shader(gl.FRAGMENT_SHADER, `#version 300 es
      precision mediump float;
      uniform sampler2D tex; uniform vec2 size, centre, fit, texel; uniform float zoom, mirror, flip_, rot;
      uniform float exposure, brightness, contrast, saturation, warmth, tint, sharpness;
      out vec4 colour;
      void main() {
        vec2 s = vec2(gl_FragCoord.x / size.x, 1. - gl_FragCoord.y / size.y);
        vec2 r = (centre + (s - .5) / zoom - .5) / fit + .5;
        if (any(lessThan(r, vec2(0))) || any(greaterThan(r, vec2(1)))) { colour = vec4(0, 0, 0, 1); return; }
        if (mirror > .5) r.x = 1. - r.x;
        if (flip_ > .5) r.y = 1. - r.y;
        vec2 t = rot < .5 ? r : rot < 1.5 ? vec2(r.y, 1. - r.x) : rot < 2.5 ? 1. - r : vec2(1. - r.y, r.x);
        vec3 c = texture(tex, t).rgb;
        if (sharpness > 0.) c += sharpness * (c - .25 * (texture(tex, t + vec2(texel.x, 0)).rgb + texture(tex, t - vec2(texel.x, 0)).rgb
                                                      + texture(tex, t + vec2(0, texel.y)).rgb + texture(tex, t - vec2(0, texel.y)).rgb));
        c *= exp2(exposure);
        c = (c - .5) * contrast + .5 + brightness;
        c = mix(vec3(dot(c, vec3(.2126, .7152, .0722))), c, saturation);
        c += vec3(warmth * .1, -tint * .08, -warmth * .1);
        colour = vec4(clamp(c, 0., 1.), 1);
      }`));
    gl.linkProgram(program); gl.useProgram(program);
    ['size', 'centre', 'fit', 'texel', 'zoom', 'mirror', 'flip_', 'rot', ...PICTURE.map(p => p[0])].forEach(n => uni[n] = gl.getUniformLocation(program, n));
    texture = gl.createTexture(); gl.bindTexture(gl.TEXTURE_2D, texture);
    for (const [k, v] of [[gl.TEXTURE_MIN_FILTER, gl.LINEAR], [gl.TEXTURE_MAG_FILTER, gl.LINEAR], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE]]) gl.texParameteri(gl.TEXTURE_2D, k, v);
    pbo = gl.createBuffer(); fence = null; pboSize = [0, 0]; frameSize = null;
  }
  if (gl) { setup(); canvas.addEventListener('webglcontextlost', e => e.preventDefault()); canvas.addEventListener('webglcontextrestored', setup); }

  const clampView = () => { view.z = Math.min(8, Math.max(1, view.z)); const h = .5 / view.z; view.x = Math.min(1 - h, Math.max(h, view.x)); view.y = Math.min(1 - h, Math.max(h, view.y)); };
  function render() {
    if (!gl || !frameSize) return;
    let [w, h] = frameSize; if (S.rotate % 180) [w, h] = [h, w];
    const a = (w / h) / (canvas.width / canvas.height);
    gl.viewport(0, 0, canvas.width, canvas.height);
    gl.uniform2f(uni.size, canvas.width, canvas.height);
    gl.uniform2f(uni.centre, view.x, view.y);
    gl.uniform2f(uni.fit, Math.min(1, a), Math.min(1, 1 / a));
    gl.uniform2f(uni.texel, 1 / frameSize[0], 1 / frameSize[1]);
    gl.uniform1f(uni.zoom, view.z); gl.uniform1f(uni.mirror, +S.mirror); gl.uniform1f(uni.flip_, +S.flip); gl.uniform1f(uni.rot, S.rotate / 90);
    PICTURE.forEach(([k]) => gl.uniform1f(uni[k], S[k]));
    gl.drawArrays(gl.TRIANGLES, 0, 3);
  }

  /* ---------- Zlink Camera: read the picture back without stalling, one frame behind ---------- */
  let shared = null, waiting = false, tick = 0;
  const sharing = () => !!driver?.installed && S.share;
  function collect() {
    if (!fence || !shared || waiting) return;
    const s = gl.clientWaitSync(fence, 0, 0);
    if (s === gl.TIMEOUT_EXPIRED) return;
    gl.deleteSync(fence); fence = null;
    gl.bindBuffer(gl.PIXEL_PACK_BUFFER, pbo);
    gl.getBufferSubData(gl.PIXEL_PACK_BUFFER, 0, new Uint8Array(shared, 0, pboSize[0] * pboSize[1] * 4));
    gl.bindBuffer(gl.PIXEL_PACK_BUFFER, null);
    waiting = true; send({ cmd: 'camFrame', w: pboSize[0], h: pboSize[1] });
  }
  function readBack() {
    if (!sharing() || !shared) return;
    collect();
    // while no app is showing the camera, only probe now and then
    if (fence || (!inUse && tick++ % 15)) return;
    gl.bindBuffer(gl.PIXEL_PACK_BUFFER, pbo);
    if (pboSize[0] !== canvas.width || pboSize[1] !== canvas.height) { pboSize = [canvas.width, canvas.height]; gl.bufferData(gl.PIXEL_PACK_BUFFER, canvas.width * canvas.height * 4, gl.STREAM_READ); }
    gl.readPixels(0, 0, canvas.width, canvas.height, gl.RGBA, gl.UNSIGNED_BYTE, 0);
    gl.bindBuffer(gl.PIXEL_PACK_BUFFER, null);
    fence = gl.fenceSync(gl.SYNC_GPU_COMMANDS_COMPLETE, 0); gl.flush();
  }

  /* ---------- decoding ---------- */
  let decoder = null, config = null, needKey = true, note = '';
  function frame(f) {
    frameSize = [f.displayWidth, f.displayHeight];
    const seen = tab === 'webcam' && !document.hidden;
    if (gl && (seen || (sharing() && shared) || recorder)) {       // draw only if someone will see it
      gl.bindTexture(gl.TEXTURE_2D, texture);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGB, gl.RGB, gl.UNSIGNED_BYTE, f);
      render(); readBack();
    }
    f.close();
  }
  function closeDecoder() { if (decoder && decoder.state !== 'closed') decoder.close(); decoder = null; needKey = true; }
  function packet(m) {
    const data = Uint8Array.from(atob(m.data), c => c.charCodeAt(0));
    if (m.config) {
      config = data; closeDecoder();
      let i = 0; while (i + 6 < data.length && !(data[i] === 0 && data[i + 1] === 0 && data[i + 2] === 1 && (data[i + 3] & 31) === 7)) i++;
      const codec = 'avc1.' + [data[i + 4], data[i + 5], data[i + 6]].map(b => (b || 0).toString(16).padStart(2, '0')).join('');
      decoder = new VideoDecoder({ output: frame, error: e => { needKey = true; decoder = null; toast('Video decoder: ' + e.message); } });
      decoder.configure({ codec, optimizeForLatency: true });
      return;
    }
    if (!decoder || decoder.state !== 'configured' || (needKey && !m.key)) return;
    let chunk = data;
    if (m.key) { chunk = new Uint8Array(config.length + data.length); chunk.set(config); chunk.set(data, config.length); needKey = false; }
    decoder.decode(new EncodedVideoChunk({ type: m.key ? 'key' : 'delta', timestamp: m.pts, data: chunk }));
  }

  /* ---------- photo and recording ---------- */
  let recorder = null, counting = false;
  const base64 = blob => new Promise(res => { const r = new FileReader(); r.onload = () => res(r.result.slice(r.result.indexOf(',') + 1)); r.readAsDataURL(blob); });
  const stamp = () => { const d = new Date(), p = n => String(n).padStart(2, '0'); return `${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}-${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}`; };
  async function shot() {
    if (state !== 'live' || counting) return;
    if (S.timer) {
      counting = true; const c = q('.wc-count'); c.hidden = false;
      for (let n = 3; n; n--) { c.textContent = n; await new Promise(r => setTimeout(r, 1000)); }
      c.hidden = true; counting = false;
      if (state !== 'live') return;
    }
    render();                                   // the drawing buffer is only readable right after a draw
    canvas.toBlob(async b => b && send({ cmd: 'camShot', data: await base64(b) }), 'image/png');
  }
  function record() {
    if (recorder) { recorder.stop(); recorder = null; paint(); return; }
    if (state !== 'live') return;
    const type = ['video/webm;codecs=h264', 'video/webm;codecs=vp8', 'video/webm'].find(t => MediaRecorder.isTypeSupported(t));
    const name = `Webcam-${stamp()}.webm`; let first = true, queue = Promise.resolve();
    recorder = new MediaRecorder(canvas.captureStream(S.fps), { mimeType: type, videoBitsPerSecond: 8e6 });
    recorder.ondataavailable = e => { if (!e.data.size) return; const isFirst = first; first = false; queue = queue.then(async () => send({ cmd: 'camRec', name, first: isFirst, data: await base64(e.data) })); };
    recorder.start(1000); paint();
  }

  /* ---------- control ---------- */
  const lens = () => cameras.find(c => c.id === S.camera) || cameras[0];
  function start() {
    if (!ready()) return toast('Connect a phone first');
    if (!window.VideoDecoder || !gl) return toast('This PC cannot decode the camera. Update Microsoft Edge WebView2.');
    state = 'starting';
    send({ cmd: 'camStart', serial: selected, camera: lens()?.id || '', height: S.height, fps: S.fps, zoom: phoneZoom, torch });
    paint();
  }
  function stop() { send({ cmd: 'camStop' }); ended(); }
  function ended() { state = 'stopped'; inUse = false; if (recorder) { recorder.stop(); recorder = null; } closeDecoder(); paint(); }
  const restart = () => { if (state !== 'stopped') start(); };
  function askInfo() {
    if (!ready()) { infoFor = null; cameras = []; camError = ''; return paint(); }
    if (infoFor === selected) return paint();
    infoFor = selected; cameras = []; camError = ''; phoneZoom = 1; torch = false;
    send({ cmd: 'camInfo', serial: selected }); paint();
  }

  function paint() {
    const live = state === 'live', on = state !== 'stopped';
    q('.wc-empty').hidden = live;
    q('.wc-empty b').textContent = !ready() ? 'Connect your phone' : camError ? 'Webcam not available' : state === 'starting' ? 'Starting the camera…' : 'Camera is off';
    q('.wc-empty span').textContent = !ready() ? 'Plug it in with USB debugging on. Android 12 or newer is needed.' : camError || (on ? note : 'Press Start webcam. Unlock the phone if it asks.');
    canvas.style.visibility = live ? 'visible' : 'hidden';
    q('#wcStart').textContent = on ? 'Stop webcam' : 'Start webcam';
    q('#wcShot').disabled = !live; q('#wcRec').disabled = !live;
    q('#wcRec').textContent = recorder ? 'Stop recording' : 'Record';
    q('#wcRec').setAttribute('aria-pressed', !!recorder);
    q('#wcTimer').setAttribute('aria-pressed', S.timer); q('#wcGrid').setAttribute('aria-pressed', S.grid); q('.wc-grid').hidden = !S.grid;
    ['mirror', 'flip'].forEach(k => q(k === 'mirror' ? '#wcMirror' : '#wcFlip').setAttribute('aria-pressed', S[k]));
    q('#wcRotate').setAttribute('aria-pressed', S.rotate !== 0);
    const sel = q('#wcLens');
    const options = cameras.map(c => [c.id, `${c.facing[0].toUpperCase() + c.facing.slice(1)} camera ${c.id}${c.mp ? ` (${c.mp} MP)` : ''}`]);
    if (sel.dataset.k !== JSON.stringify(options)) { sel.dataset.k = JSON.stringify(options); sel.replaceChildren(...options.map(([v, t]) => new Option(t, v))); }
    sel.disabled = !cameras.length; if (lens()) sel.value = lens().id;
    pane.querySelectorAll('.seg').forEach(g => g.querySelectorAll('button').forEach(b => b.setAttribute('aria-checked', String(S[g.dataset.w]) === b.dataset.v)));
    q('#wcPz').textContent = phoneZoom.toFixed(1) + '×';
    q('#wcIn').disabled = q('#wcOut').disabled = q('#wcTorch').disabled = !live;
    q('#wcTorch').setAttribute('aria-checked', torch);
    const badge = q('.wc-badge'); badge.hidden = !live || !(recorder || inUse); badge.textContent = [recorder && 'Recording', inUse && 'In use by an app'].filter(Boolean).join('  ·  ');
    q('.wc-cam span').innerHTML = !driver ? 'Checking Zlink Camera…' : driver.installed ? '<b>Zlink Camera</b> is installed. Pick it in Zoom, Meet, Discord or OBS.'
      : driver.available ? 'Install <b>Zlink Camera</b> once so other apps can use your phone as a webcam.' : 'The camera driver was not downloaded. Run BUILD-WINDOWS.bat again with internet access.';
    q('#wcDriver').textContent = driver?.installed ? 'Remove camera' : 'Install camera';
    q('#wcDriver').disabled = !driver?.installed && !driver?.available;
    q('#wcShare').hidden = !driver?.installed; q('#wcShare').setAttribute('aria-checked', S.share);
    paintView(); paintPicture();
  }
  const fillRange = r => { r.style.setProperty('--fill', (r.value - r.min) / (r.max - r.min) * 100 + '%'); };
  function paintView() {
    clampView();
    const z = q('#wcZoom'); z.value = view.z; fillRange(z); z.nextElementSibling.textContent = view.z.toFixed(1) + '×';
    box.dataset.zoomed = view.z > 1;
    // the ball runs edge to edge of its box; the frame shows the part of the picture that is visible
    const bx = ballAt(view.x), by = ballAt(view.y);
    ball.style.left = bx * 100 + '%'; ball.style.top = by * 100 + '%';
    Object.assign(seen.style, { left: (view.x - .5 / view.z) * 100 + '%', top: (view.y - .5 / view.z) * 100 + '%', width: 100 / view.z + '%', height: 100 / view.z + '%' });
  }
  function paintPicture() { PICTURE.forEach(([k]) => { const r = q(`[data-p="${k}"]`); r.value = S[k]; fillRange(r); r.nextElementSibling.textContent = (+S[k]).toFixed(k === 'brightness' || k === 'contrast' || k === 'saturation' ? 2 : 1); }); }
  const redraw = () => { paintView(); render(); };

  /* ---------- the ball: put it anywhere and the picture zooms in there ---------- */
  const aim = q('.wc-aim'), ball = q('.wc-ball'), seen = q('.wc-seen');
  const ballAt = c => view.z > 1.001 ? Math.min(1, Math.max(0, (c - .5 / view.z) / (1 - 1 / view.z))) : .5;
  function point(bx, by) {
    if (view.z < 1.05) view.z = 2;              // nothing to move around in until it is zoomed
    const centre = b => .5 / view.z + Math.min(1, Math.max(0, b)) * (1 - 1 / view.z);
    view.x = centre(bx); view.y = centre(by); redraw();
  }
  const middle = () => { view.z = 1; view.x = view.y = .5; redraw(); };
  const pointAt = e => { const r = aim.getBoundingClientRect(); point((e.clientX - r.x - aim.clientLeft) / aim.clientWidth, (e.clientY - r.y - aim.clientTop) / aim.clientHeight); };
  let aiming = false;
  aim.addEventListener('pointerdown', e => { aiming = true; aim.setPointerCapture(e.pointerId); pointAt(e); });
  aim.addEventListener('pointermove', e => { if (aiming) pointAt(e); });
  aim.addEventListener('pointerup', () => aiming = false); aim.addEventListener('pointercancel', () => aiming = false);
  aim.addEventListener('dblclick', () => { view.x = view.y = .5; redraw(); });
  aim.addEventListener('keydown', e => {
    const d = { ArrowLeft: [-.05, 0], ArrowRight: [.05, 0], ArrowUp: [0, -.05], ArrowDown: [0, .05] }[e.key];
    if (d) { e.preventDefault(); point(ballAt(view.x) + d[0], ballAt(view.y) + d[1]); }
  });

  // where the pointer is, as a fraction of the picture
  const at = e => { const r = canvas.getBoundingClientRect(); return [(e.clientX - r.x) / r.width, (e.clientY - r.y) / r.height]; };
  function zoomAt(z, sx, sy) {
    const px = view.x + (sx - .5) / view.z, py = view.y + (sy - .5) / view.z;
    view.z = Math.min(8, Math.max(1, z)); view.x = px - (sx - .5) / view.z; view.y = py - (sy - .5) / view.z; redraw();
  }
  box.addEventListener('wheel', e => { e.preventDefault(); zoomAt(view.z * (e.deltaY < 0 ? 1.15 : 1 / 1.15), ...at(e)); }, { passive: false });
  box.addEventListener('dblclick', e => view.z > 1 ? zoomAt(1, .5, .5) : zoomAt(2.5, ...at(e)));
  let drag = null;
  box.addEventListener('pointerdown', e => { drag = at(e); box.setPointerCapture(e.pointerId); });
  box.addEventListener('pointermove', e => { if (!drag) return; const p = at(e); view.x -= (p[0] - drag[0]) / view.z; view.y -= (p[1] - drag[1]) / view.z; drag = p; redraw(); });
  box.addEventListener('pointerup', () => drag = null); box.addEventListener('pointercancel', () => drag = null);

  q('#wcZoom').oninput = e => {                  // the ball stays where it was put while the zoom changes
    const bx = ballAt(view.x), by = ballAt(view.y);
    view.z = +e.target.value; view.x = .5 / view.z + bx * (1 - 1 / view.z); view.y = .5 / view.z + by * (1 - 1 / view.z); redraw();
  };
  q('#wcZr').onclick = middle;
  q('#wcPr').onclick = () => { Object.assign(S, neutral()); save(); paintPicture(); render(); };
  pane.querySelectorAll('[data-p]').forEach(r => r.oninput = () => { S[r.dataset.p] = +r.value; save(); paintPicture(); render(); });
  q('#wcMirror').onclick = () => { S.mirror = !S.mirror; save(); paint(); render(); };
  q('#wcFlip').onclick = () => { S.flip = !S.flip; save(); paint(); render(); };
  q('#wcRotate').onclick = () => { S.rotate = (S.rotate + 90) % 360; save(); paint(); render(); };
  q('#wcGrid').onclick = () => { S.grid = !S.grid; save(); paint(); };
  q('#wcTimer').onclick = () => { S.timer = !S.timer; save(); paint(); };
  q('#wcStart').onclick = () => state === 'stopped' ? start() : stop();
  q('#wcShot').onclick = shot;
  q('#wcRec').onclick = record;
  q('#wcDriver').onclick = () => send({ cmd: 'camDriver', install: !driver?.installed });
  q('#wcShare').onclick = () => { S.share = !S.share; save(); paint(); };
  q('#wcLens').onchange = e => { S.camera = e.target.value; phoneZoom = 1; save(); restart(); paint(); };
  pane.querySelectorAll('.seg button').forEach(b => b.onclick = () => {
    const k = b.parentElement.dataset.w; S[k] = +b.dataset.v; save();
    if (k === 'height') { canvas.width = S.height === 1080 ? 1920 : 1280; canvas.height = S.height; inUse = false; }
    if (recorder) record();
    restart(); paint();
  });
  canvas.width = S.height === 1080 ? 1920 : 1280; canvas.height = S.height === 1080 ? 1080 : 720;
  // the phone zooms in steps of 1/16, the same as scrcpy does
  const step = closer => {
    const f = 1 + 1 / 16, c = lens(), n = Math.round(Math.log(phoneZoom) / Math.log(f)) + (closer ? 1 : -1);
    phoneZoom = Math.min(c?.zoomMax || 8, Math.max(c?.zoomMin || 1, f ** n));
    send({ cmd: 'camZoom', closer }); paint();
  };
  q('#wcIn').onclick = () => step(true); q('#wcOut').onclick = () => step(false);
  q('#wcTorch').onclick = () => { torch = !torch; send({ cmd: 'camTorch', on: torch }); paint(); };

  addEventListener('zlink-tab', e => { if (e.detail === 'webcam') { if (!shared) send({ cmd: 'camBuffer' }); send({ cmd: 'camStatus' }); askInfo(); render(); } });

  if (host) {
    host.addEventListener('sharedbufferreceived', e => { shared = e.getBuffer(); });
    host.addEventListener('message', ({ data: m }) => {
      switch (m.type) {
        case 'camPacket': if (state !== 'stopped') packet(m); break;
        case 'camState':
          if (m.state === 'stopped') { if (m.error) { toast(m.error); camError = m.error; } ended(); }
          else if (state !== 'stopped') { if (m.state === 'starting') closeDecoder(); state = m.state; note = m.note || ''; camError = ''; paint(); }
          break;
        case 'camInfo': if (m.serial === infoFor) { cameras = m.cameras || []; camError = m.error || ''; paint(); } break;
        case 'camDriver': driver = m; paint(); break;
        case 'camAck': waiting = false; if (inUse !== m.inUse) { inUse = m.inUse; paint(); } break;
        case 'devices':                                   // runs after the page has updated its device list
          setTimeout(() => {
            if (state !== 'stopped' && !ready()) stop();
            if (tab === 'webcam') askInfo();
          });
          break;
      }
    });
  }
  $('#devices')?.addEventListener('click', () => setTimeout(askInfo));
  paint();
})();
