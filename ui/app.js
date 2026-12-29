'use strict';
// Shows what the desktop side sends and asks it for changes. Every rule about safe fan speeds lives on the desktop side.
const $ = (id) => document.getElementById(id);
const SVG = 'http://www.w3.org/2000/svg';
const HISTORY = 600; // One reading per second, ten minutes.
const history = new Map(); // By the id of each temperature.
let names = {};
let state = null, reading = null, lights = null, fanChoice = null, draft = null, keyboard = { present: false, problem: null };

function make(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text != null) node.textContent = text;
  return node;
}
function draw(tag, attributes) {
  const node = document.createElementNS(SVG, tag);
  for (const [k, v] of Object.entries(attributes)) node.setAttribute(k, v);
  return node;
}
function button(text, action, className) {
  const node = make('button', className, text);
  node.type = 'button';
  node.addEventListener('click', action);
  return node;
}
const degrees = (v) => (v == null ? 'No data' : Math.round(v) + ' °C');
const send = (cmd, data) => window.chrome?.webview?.postMessage(JSON.stringify({ cmd, ...data }));
const custom = () => state && state.active !== 'Default';

function openPage(id) {
  for (const tab of document.querySelectorAll('nav button')) {
    const on = tab.dataset.page === id;
    if (on) tab.setAttribute('aria-current', 'page'); else tab.removeAttribute('aria-current');
    $(tab.dataset.page).hidden = !on;
  }
  if (id !== 'lighting' && lights?.finding) send('find', { key: null });
  if (id === 'lighting') showLighting();
  if (reading) showReading(reading, true);
}
for (const tab of document.querySelectorAll('nav button')) tab.addEventListener('click', () => openPage(tab.dataset.page));
$('state').addEventListener('click', () => openPage('monitor'));

const WORDS = { '': 'Normal', warm: 'Warm', hot: 'Too hot' };

// Rows are reused between readings, so keyboard focus and an open rename field survive updates.
function syncRows(box, items, build, fill) {
  const old = new Map([...box.children].map((row) => [row.dataset.id, row]));
  for (const [i, item] of items.entries()) {
    let row = old.get(item.id);
    old.delete(item.id);
    if (!row) {
      row = build(item);
      row.dataset.id = item.id;
    }
    if (box.children[i] !== row) box.insertBefore(row, box.children[i] || null);
    fill(row, item);
  }
  for (const row of old.values()) row.remove();
}

function buildFan() {
  const row = make('div', 'row'), name = make('button', 'name');
  name.type = 'button';
  name.title = 'Click to rename';
  name.addEventListener('click', () => rename(row, name));
  row.append(name, make('output'));
  return row;
}
function speedText(fan) {
  if (fan.value > 0) return Math.round(fan.value) + ' RPM';
  return fan.source === 'gpu' ? 'Resting' : '0 RPM';
}
function fillFan(row, fan) {
  row.dataset.original = fan.name;
  row.querySelector('.name').toggleAttribute('data-own', !!names[fan.id]);
  row.querySelector('.name').textContent = names[fan.id] || fan.name;
  const output = row.querySelector('output');
  const pace = paceOf(fan);
  output.replaceChildren(...(pace ? [make('span', 'pace', PACES[pace])] : []), speedText(fan));
  output.title = fan.source === 'gpu' && !(fan.value > 0) ? 'Graphics cards stop their fans while they are cool' : '';
}

function buildTemp() {
  const row = button('', () => { choose(row.dataset.part); $('seeAll').focus(); }, 'temp'), name = make('span'), bar = make('span', 'bar');
  name.append(make('span', 'label'), make('small'));
  bar.append(make('i'));
  row.append(name, make('output'), bar);
  // Pointing at a reading shows where that part sits in the drawing.
  row.addEventListener('pointerenter', () => $(row.dataset.part)?.classList.add('lit'));
  row.addEventListener('pointerleave', () => $(row.dataset.part)?.classList.remove('lit'));
  return row;
}
function fillTemp(row, item) {
  row.className = ('temp ' + item.status).trim();
  if (row.dataset.part !== item.part) $(row.dataset.part)?.classList.remove('lit');
  row.dataset.part = item.part;
  row.querySelector('.label').textContent = item.label;
  row.querySelector('small').textContent = item.status ? WORDS[item.status] : item.about;
  row.querySelector('output').textContent = item.shown;
  row.querySelector('.bar i').style.width = item.along + '%';
}

function rename(row, button) {
  const input = make('input');
  input.value = button.textContent;
  input.maxLength = 40;
  input.setAttribute('aria-label', 'New name');
  let done = false;
  const finish = (keep) => {
    if (done) return;
    done = true;
    if (keep) {
      const value = input.value.trim();
      if (value && value !== row.dataset.original && value !== translator.say(row.dataset.original)) names[row.dataset.id] = value; else delete names[row.dataset.id];
      send('fanName', { id: row.dataset.id, name: names[row.dataset.id] || '' });
    }
    button.textContent = names[row.dataset.id] || row.dataset.original;
    button.hidden = false;
    input.remove();
    button.focus();
  };
  input.addEventListener('keydown', (e) => { if (e.key === 'Enter') finish(true); if (e.key === 'Escape') finish(false); });
  input.addEventListener('blur', () => finish(true));
  button.hidden = true;
  row.prepend(input);
  input.select();
}

function drawLine(path, values) {
  const y = (t) => 113 - Math.max(20, Math.min(100, t)) * 1.05;
  let d = '', pen = 'M';
  values.forEach((v, i) => {
    if (v == null) { pen = 'M'; return; }
    d += pen + (400 - (values.length - 1 - i) * (362 / (HISTORY - 1))).toFixed(1) + ' ' + y(v).toFixed(1);
    pen = 'L';
  });
  path.setAttribute('d', d);
}

// A word for how fast a fan runs for what it can do.
const PACES = { slow: 'Slow', normal: 'Normal', fast: 'Fast', full: 'Full speed' };
// The drawing turns 30 times slower than the real fan, or it would be a blur: once every 1.8 seconds at 1000 RPM.
const DRAWN_RPM = 1000;
function paceOf(fan) {
  if (!(fan?.value > 0)) return null;
  const high = reading?.control?.fans.find((f) => f.id === fan.id)?.high || (fan.source === 'gpu' ? 3200 : 2000), part = fan.value / high;
  return part < 0.58 ? 'slow' : part < 0.78 ? 'normal' : part < 0.93 ? 'fast' : 'full';
}
function turn(node, fan) {
  const rpm = fan?.value > 0 ? fan.value : 0;
  node.dataset.pace = paceOf(fan) || 'rest';
  for (const rotor of node.matches('.edge') ? [node] : node.querySelectorAll('.rotor')) {
    rotor.classList.toggle('spin', rpm > 0);
    // Changing the rate keeps the blades where they are, so the drawing speeds up smoothly like the fan.
    for (const move of rotor.getAnimations({ subtree: true })) move.updatePlaybackRate(rpm / DRAWN_RPM || 1);
  }
}

// A fan from the front, drawn around 0,0 with a radius of 50. Its eight lights sit behind the clear blades, around the hub.
const wedge = (i, n, r) => { const p = (k) => [Math.cos(k * 2 * Math.PI / n - Math.PI / 2) * r, Math.sin(k * 2 * Math.PI / n - Math.PI / 2) * r].map((v) => v.toFixed(2)).join(' '); return `M0 0L${p(i)}A${r} ${r} 0 0 1 ${p(i + 1)}Z`; };
function drawFan(g, lit) {
  g.append(draw('rect', { x: -54, y: -54, width: 108, height: 108, rx: 12, fill: '#23272b', stroke: '#454b52' }));
  for (const [cx, cy] of [[-46, -46], [-46, 46], [46, -46], [46, 46]]) g.append(draw('circle', { cx, cy, r: 3, fill: '#111315' }));
  g.append(draw('circle', { r: 50, fill: '#0b0d0f', stroke: '#4d555d', 'stroke-width': 3 }));
  if (lit) {
    const aura = draw('g', { class: 'aura', filter: 'url(#soft)' });
    for (let i = 0; i < 8; i++) aura.append(draw('path', { d: wedge(i, 8, 43), fill: '#0b0d0f' }));
    g.append(aura, draw('circle', { class: 'lamp', r: 18, filter: 'url(#soft)' }));
  }
  for (const [name, from] of [['rotor ghost', -12], ['rotor', 0]]) {
    const rotor = draw('g', { class: name });
    rotor.append(draw('circle', { r: 46, fill: 'none' }));
    for (let i = 0; i < 7; i++) rotor.append(draw('use', { href: '#blade', transform: `rotate(${(i * 360 / 7 + from).toFixed(1)})` }));
    g.append(rotor);
  }
  g.append(draw('circle', { r: 14.5, fill: 'url(#hub)', stroke: '#14171a' }), draw('circle', { r: 10, fill: 'none', stroke: '#fff', 'stroke-opacity': 0.08 }));
}
for (const g of document.querySelectorAll('[data-fan]')) { g.classList.add(g.dataset.fan); drawFan(g, !!g.dataset.light); }

// ---- Monitor ----

const PARTS = ['partCpu', 'partGpu', 'partMemory', 'partDrive0', 'partDrive1', 'partFront', 'partRear', 'partBoard', 'partPower'];
// The board cannot count the front fans that share a connector, so the person says how many there are.
const frontFans = () => state?.frontFans ?? 3;
/** A processor with graphics of its own may appear as a card without a temperature. That is not a card to draw. */
const hasCard = (r) => r.gpu?.temp != null || !!history.get('gpu')?.some((v) => v != null);
let chosen = null, system = [];

/** Shows one part on its own, or everything again with null. */
function choose(part) {
  chosen = part === chosen ? null : part;
  if (reading && !reading.error) showMonitor(reading);
}
for (const id of ['partCpu', 'partGpu', 'partMemory', 'partDrive0', 'partDrive1', 'partFront', 'partRear', 'partPower']) {
  $(id).addEventListener('click', () => choose(id));
  $(id).addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); choose(id); } });
}
$('partFace').addEventListener('click', () => choose('partFront'));
$('seeAll').addEventListener('click', () => { const from = chosen; choose(null); document.querySelector(`#temps [data-part="${from}"]`)?.focus(); });
document.addEventListener('keydown', (e) => { if (e.key === 'Escape' && chosen && !$('monitor').hidden && !$('settings').open) choose(null); });

function showReading(r, again) {
  if (r.error) {
    $('headline').textContent = 'Sensors unavailable';
    $('detail').textContent = r.error;
    $('state').hidden = false;
    $('state').className = 'hot';
    $('state').textContent = 'Sensors unavailable';
    return;
  }
  reading = r = sortDrives(r);
  if (!again) {
    for (const { id, value } of r.temps) {
      if (!history.has(id)) history.set(id, []);
      const past = history.get(id);
      past.push(value);
      if (past.length > HISTORY) past.shift();
    }
  }
  const { caseFan, rearFan, others } = placeFans(r);
  // With a single group of case fans, its connector number says nothing useful.
  if (caseFan && !others.length) caseFan.name = 'Case fans'; else if (rearFan) { caseFan.name = 'Front fans'; rearFan.name = 'Rear fan'; }
  r.alerts = (r.alerts || []).map((a) => (rearFan && a.part === 'partFront' && a.id?.startsWith(rearFan.id + '/') ? { ...a, part: 'partRear' } : a));
  for (const f of r.fans) if (f.source === 'gpu') f.name = 'GPU';

  showAlerts(r.alerts);
  if (!$('monitor').hidden) showMonitor(r);
  if (!$('sensors').hidden) showDetails(r);
  if (!$('fansPage').hidden) showFans();
  if (state && !state.tourSeen && !document.hidden && !$('tour').open && !$('settings').open) startTour();
  placeTour();
}

/** Which fan is which. The board tells speeds, not places: the first group seen is taken for the front, and later ones are elsewhere. */
function placeFans(r) {
  const board = r.fans.filter((f) => f.source === 'board'), cpuFan = board.find((f) => /cpu/i.test(f.name)) || board[0], box = board.filter((f) => f !== cpuFan);
  let front = state?.frontFan;
  if (state && !front && box.length === 1) { front = state.frontFan = box[0].id; send('frontFan', { id: front }); }
  const caseFan = box.find((f) => f.id === front) || (box.length === 1 ? box[0] : null), others = box.filter((f) => f !== caseFan);
  return { cpuFan, caseFan, rearFan: caseFan && others.length ? others[0] : null, gpuFan: r.fans.find((f) => f.source === 'gpu'), box, others };
}
function askFront(fans) {
  const asking = fans.box.length > 1 && !fans.caseFan, shape = asking ? fans.box.map((f) => f.id).join('|') : '';
  $('askFront').hidden = !asking || !!chosen;
  if ($('frontChoices').dataset.shape === shape) return;
  $('frontChoices').dataset.shape = shape;
  $('frontChoices').replaceChildren(...(asking ? fans.box.map((f) => button(`${f.name}: ${Math.round(f.value)} RPM`, () => setFront(f.id))) : []));
}
function setFront(id) { state.frontFan = id; send('frontFan', { id }); showReading(reading, true); }
$('swapFans').addEventListener('click', () => { const { rearFan } = placeFans(reading); if (rearFan) setFront(rearFan.id); });

function showAlerts(alerts) {
  const worst = alerts.some((a) => a.level === 'hot') ? 'hot' : 'warm';
  $('state').hidden = !alerts.length;
  $('state').className = worst;
  $('state').textContent = alerts.length === 1 ? alerts[0].title : `${alerts.length} things need attention`;
  const box = $('alerts');
  const shape = JSON.stringify(alerts);
  if (box.dataset.shape !== shape) { // Rebuilt only when it changes, so screen readers announce it once.
    box.dataset.shape = shape;
    box.replaceChildren(...alerts.slice(0, 2).map((a) => {
      const card = make('div', 'alert ' + a.level), title = make('strong');
      const icon = draw('svg', { width: 18, height: 18, viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor', 'stroke-width': 2, 'stroke-linecap': 'round', 'aria-hidden': 'true' });
      icon.append(draw('path', { d: 'M12 3.500 22 20.500H2Z', 'stroke-linejoin': 'round' }), draw('path', { d: 'M12 10v4.500M12 17.500v.01' }));
      title.append(icon, a.title);
      card.append(title, make('p', '', a.text));
      return card;
    }));
    if (alerts.length > 2) box.append(make('p', '', `And ${alerts.length - 2} more in Sensors.`));
  }
  for (const id of PARTS) {
    const mine = alerts.filter((a) => a.part === id);
    $(id).classList.toggle('needs', mine.length > 0);
    $(id).classList.toggle('hot', mine.some((a) => a.level === 'hot'));
  }
}

let places = { memory: [], drives: {}, sticks: [], free: [] };
const placeOf = (drive) => places.drives[Object.keys(places.drives).find((m) => m.trim().toLowerCase() === (drive.model || '').toLowerCase())];

/** The drive with its own line to the CPU goes first, as on the board, whatever order Windows gives. */
function sortDrives(r) {
  const drives = r.temps.filter((t) => t.part?.startsWith('partDrive'));
  const rank = (drive) => { const place = placeOf(drive); return !place ? 2 : place.to === 'CPU' ? 0 : 1; };
  const sorted = [...drives].sort((a, b) => rank(a) - rank(b)), moved = new Map(sorted.map((d, i) => [d.part, 'partDrive' + i]));
  const rename = (item) => (moved.has(item.part) ? { ...item, part: moved.get(item.part) } : item);
  return { ...r, temps: [...r.temps.filter((t) => !drives.includes(t)), ...sorted].map(rename), alerts: (r.alerts || []).map(rename) };
}

const sizeText = (gb) => (gb >= 950 ? `${Math.round(gb / 100) / 10} TB` : `${Math.round(gb)} GB`);
const fact = (title, label) => system.find((g) => g.title === title)?.rows.find((x) => x[0] === label)?.[1];
const totalRam = () => (places.sticks || []).reduce((sum, s) => sum + s.size, 0);
const ramSpeed = () => places.sticks?.[0]?.speed;
const along = (item) => Math.max(0, Math.min(100, ((item.value ?? 20) - 20) / (item.limit - 20) * 100));

/** Every part with a value of its own, with the short name that the drawing and the list share. */
function listParts(r) {
  let drives = 0;
  const list = r.temps.filter((t) => t.part !== 'partGpu' || hasCard(r)).map((t) => {
    const label = t.part === 'partCpu' ? 'CPU' : t.part === 'partGpu' ? 'GPU' : `${t.facts?.life == null && !placeOf(t) ? 'Drive' : 'SSD'} ${++drives}`;
    return { ...t, label, about: t.part === 'partCpu' ? r.cpu?.name || '' : t.part === 'partGpu' ? r.gpu?.name || '' : t.name, shown: degrees(t.value), along: along(t) };
  });
  const warmth = Math.max(...Object.values(lights?.memoryTemps || {}));
  if (r.ram) {
    list.push({ id: 'ram', part: 'partMemory', label: 'RAM', status: '', about: [totalRam() ? `${totalRam()} GB` : '', ramSpeed() ? `${ramSpeed()} MT/s` : ''].filter(Boolean).join(', '),
      shown: warmth > 0 ? degrees(warmth) : `${r.ram.percent}%`, along: warmth > 0 ? along({ value: warmth, limit: 85 }) : r.ram.percent });
  }
  return list;
}

const JEDEC = [2133, 2400, 2666, 2933, 3200]; // Speeds that DDR4 reaches without XMP.
// What the makers promise, in MB/s to read and to write. A drive does not tell this itself.
const RATED = [[/SNV2S.?250G/i, 3000, 1300], [/SNV2S.?(500|1000)G/i, 3500, 2100], [/SNV2S.?[24]000G/i, 3500, 2800], [/MZ[A-Z0-9]L4512HBLU/i, 3500, 2500]];
/** What the lanes of a slot can carry at most, in MB/s, from a text such as "PCIe 3.0 x2". */
function linkLimit(link) {
  const found = /^PCIe ([1-5])\.0 x(\d+)$/.exec(link || '');
  return found ? Math.floor([0, 250, 500, 984.6, 1969, 3938][found[1]] * found[2] / 10) * 10 : null;
}

/** An M.2 drive at the scale of the board, 1.2 units to the millimeter: 22 mm wide and as long as its type says. */
function drawDrive(box, i, length) {
  if (box.dataset.length === String(length)) return;
  box.dataset.length = length;
  // On the board both connectors are on the right, one under the other, so a short drive only reaches less far to the left.
  const y = 276 + i * 44, w = length * 1.2, pins = 134, left = pins - w, chip = (toPins, width) => draw('rect', { x: pins - toPins - width, y: y + 4, width, height: 18, rx: 1.5, fill: '#0d1114', stroke: '#3a4a55' });
  box.replaceChildren(draw('rect', { x: left, y, width: w, height: 26, rx: 2, fill: '#1f3a48', stroke: '#4d6271' }), draw('rect', { class: 'pins', x: pins - 4, y: y + 2, width: 4, height: 22, fill: '#b08d57' }), draw('circle', { cx: left, cy: y + 13, r: 3.5, fill: '#7b858e', stroke: '#1a1e22' }),
    ...(length > 60 ? [chip(9, 15), chip(29, 24), chip(58, 24)] : [chip(8, 12), chip(24, 17)]));
}

const TINT = { gpu: 'var(--ice)', cpu: '#9aa5f0', rest: 'var(--mute)' };
let powerPeak = 0;
/**
 * What the whole PC takes from the wall. Only the CPU and the graphics card measure their own power. The rest are typical
 * values: they barely change with the work, so they are marked as estimates. Null without the CPU, as half a sum would mislead.
 */
function powerOf(r, fans) {
  if (r.cpu?.power == null || (hasCard(r) && r.gpu?.power == null)) return null;
  const list = [], add = (label, watts, tint) => { if (watts > 0) list.push({ label, watts: Math.max(1, Math.round(watts)), tint: tint || TINT.rest, measured: !!tint }); };
  if (hasCard(r)) add('GPU', r.gpu.power, TINT.gpu);
  add('CPU', r.cpu.power, TINT.cpu);
  add('Motherboard', 18 + r.cpu.power * 0.1);   // Its regulators lose about a tenth of what they give the CPU.
  const sticks = places.sticks?.length || 2;
  add('RAM', sticks * 3);
  const drives = r.temps.filter((t) => t.part?.startsWith('partDrive'));
  add(drives.length > 1 ? 'SSDs' : 'SSD', drives.length * 2.5);
  // A 120 mm fan takes about 2 W at full speed, and far less when it is slower.
  const spin = (fan, count) => { const high = r.control?.fans.find((f) => f.id === fan?.id)?.high || 2000; return fan?.value > 0 ? count * (0.3 + 1.7 * Math.min(1, fan.value / high) ** 3) : 0; };
  add('Fans', spin(fans.cpuFan, 1) + spin(fans.caseFan, Math.max(1, frontFans())) + spin(fans.rearFan, 1));
  // Its effect and brightness matter little here: some 1 W for each device with its lights on. The keyboard counts too, by USB.
  if (state?.lightsEnabled && !state.allDark && lights && !lights.rival) add('Lights', parts().filter((p) => p.on && lightOf(p.key).Mode !== 'Off').length);
  add('Lost in the power supply', list.reduce((sum, p) => sum + p.watts, 0) * 0.13);   // A common one delivers some 88% of what it takes.
  const total = list.reduce((sum, p) => sum + p.watts, 0);
  powerPeak = Math.max(powerPeak, total);
  return { total, parts: list };
}

function describePart(part, r, fans) {
  if (part === 'partPower') {
    const power = powerOf(r, fans);
    if (!power) return null;
    let from = 0;
    const stops = power.parts.map((p) => { const start = from; from += p.watts / power.total * 100; return `${p.tint} ${start}% ${from}%`; });
    return { name: 'Power', model: 'The CPU and the GPU are measured. The rest, with ≈, is estimated.', shown: `≈ ${power.total} W`, status: '', side: `max ${powerPeak} W`, word: '', limit: '', along: 100, peaks: true, paint: `linear-gradient(90deg, ${stops.join(', ')})`,
      rows: power.parts.map((p) => [p.label, `${p.measured ? '' : '≈ '}${p.watts} W`, p.tint]) };
  }
  const item = listParts(r).find((x) => x.part === part), percent = (v) => (v == null ? null : `${Math.round(v)}%`), watts = (v) => (v == null ? null : `${v} W`);
  if (part === 'partFront' || part === 'partRear') {
    const front = part === 'partFront', fan = front ? fans.caseFan : fans.rearFan, high = fan && r.control?.fans.find((f) => f.id === fan.id)?.high, pace = paceOf(fan);
    return fan && { name: front ? 'Front fans' : 'Rear fan', model: 'On one connector of the motherboard', shown: speedText(fan), status: '', side: pace ? PACES[pace] : '', word: '', limit: high > 0 ? `Highest ${high} RPM` : '', along: high > 0 ? Math.min(100, fan.value / high * 100) : 0,
      rows: front && frontFans() > 1 ? [['How many', `${frontFans()}`], ['Reading', 'One for all of them'], ['Control', 'All at once']] : [] };
  }
  if (!item) return null;
  const common = { name: item.label, shown: item.shown, status: item.status, along: item.along, side: item.peak == null ? '' : `max ${Math.round(item.peak)}°`, peak: item.peak == null ? null : along({ value: item.peak, limit: item.limit }), word: WORDS[item.status], limit: item.hot ? `Too hot from ${Math.round(item.hot)}°` : '', id: item.id };
  if (part === 'partCpu') return { ...common, model: fact('Processor', 'Model') || item.about, rows: [['Load', percent(r.cpu?.load)], ['Average clock', r.cpu?.clock == null ? null : `${Math.round(r.cpu.clock)} MHz`], ['Power', watts(r.cpu?.power)], ['Cooler', fans.cpuFan && speedText(fans.cpuFan)], ['Cores', fact('Processor', 'Cores')], ['Motherboard', fact('Motherboard', 'Model')]] };
  if (part === 'partGpu') return { ...common, model: [fact('Graphics card', 'Model') || item.about, fact('Graphics card', 'Memory')].filter(Boolean).join(', '),
    rows: [['Hot spot', r.gpu?.hotSpot == null ? null : degrees(r.gpu.hotSpot)], ['Video memory', r.gpu?.memory == null ? null : `${degrees(r.gpu.memory)}, max ${Math.round(r.gpu.memoryPeak ?? r.gpu.memory)}°`], ['Load', percent(r.gpu?.load)], ['Power', watts(r.gpu?.power)], ['Fans', fans.gpuFan && speedText(fans.gpuFan)]] };
  if (part === 'partMemory') {
    const sticks = places.sticks || [], slots = sticks.map((s) => s.slot).filter(Boolean), sizes = new Set(sticks.map((s) => s.size)), warmth = lights?.memoryTemps, warm = Object.entries(warmth || {}), kit = /F4-(\d{4})/.exec(sticks[0]?.part || '')?.[1];
    const each = sizes.size === 1 ? `${sticks[0].size} GB` : null, used = r.ram.used != null && totalRam() ? `${r.ram.used} of ${totalRam()} GB` : '';
    return { name: 'RAM', shown: warm.length ? item.shown : `${r.ram.percent}% used`, status: '', side: used, word: '', limit: '', along: item.along, model: sticks[0]?.part || '',
      rows: [['In use', warm.length ? `${r.ram.percent}%` : null], ['Speed', ramSpeed() ? (Number(kit) === ramSpeed() && !JEDEC.includes(ramSpeed()) ? `${ramSpeed()} MT/s, XMP on` : `${ramSpeed()} MT/s`) : null],
        ['Sticks', slots.length === sticks.length && slots.length ? `${slots.join(', ')}${each ? `: ${each} each` : ''}` : sticks.length ? `${sticks.length}` : null], ['Free slots', places.free?.length ? places.free.join(', ') : null],
        ...warm.map(([slot, v]) => [`Stick in ${slot}`, degrees(v)]), ['Temperature', warmth && !warm.length ? 'No thermometer' : null]] };
  }
  const f = item.facts || {}, place = placeOf(item), rated = RATED.find(([shape]) => shape.test(item.model || '')), cap = linkLimit(place?.link);
  return { ...common, model: [item.model, f.size && sizeText(f.size)].filter(Boolean).join(', '),
    rows: [['Slot', place?.slot && place.to ? `${place.slot}, ${place.to === 'CPU' ? 'straight to the CPU' : 'through the chipset'}` : null], ['Connection', place?.link], ['Top write speed', rated && `${rated[2]} MB/s`], ['Top read speed', rated && `${rated[1]} MB/s`], ['Limit of its slot', cap && `${cap} MB/s`],
      ['Used space', f.size && f.free != null ? `${sizeText(f.size - f.free)} of ${sizeText(f.size)}` : null], ['Life left', percent(f.life)], ['Written so far', f.written == null ? null : sizeText(f.written)], ['Time on', f.hours == null ? null : `${Math.round(f.hours)} h`]] };
}

function showPart(d, r) {
  $('partDetail').className = d.status || '';
  $('partName').textContent = d.name;
  $('partModel').textContent = d.model;
  $('partValue').textContent = d.shown;
  $('partSide').textContent = d.side;
  $('partFill').style.width = d.along + '%';
  $('partFill').style.background = d.paint || '';
  $('partPeak').hidden = d.peak == null;
  $('partPeak').style.left = (d.peak || 0) + '%';
  $('partWord').textContent = d.word;
  $('partLimit').textContent = d.limit;
  fillRows($('partRows'), d.rows.filter((x) => x[1]));
  $('peaks').hidden = (d.peak == null && !d.peaks) || !r.peaksSince;
  if (r.peaksSince) {
    const since = new Date(r.peaksSince), today = since.toDateString() === new Date().toDateString();
    $('peaksSince').textContent = `Highest since ${since.toLocaleString(document.documentElement.lang, { ...(today ? {} : { day: 'numeric', month: 'short' }), hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })}`;
  }
  $('chart').parentElement.hidden = !d.id;
  if (d.id) drawLine($('line'), history.get(d.id) || []);
}
/** The rows are kept while their names stay, so that a text selection survives. */
function fillRows(box, rows) {
  const shape = rows.map((x) => x[0] + (x[2] || '')).join('|');
  if (box.dataset.shape !== shape) {
    box.dataset.shape = shape;
    box.replaceChildren(...rows.map(([label, , tint]) => { const row = make('div'), name = make('dt', tint ? 'tinted' : '', label); if (tint) name.style.setProperty('--tint', tint); row.append(name, make('dd')); return row; }));
  }
  box.querySelectorAll('dd').forEach((cell, i) => { if (cell.dataset.source !== rows[i][1]) { cell.dataset.source = rows[i][1]; cell.textContent = rows[i][1]; } });
}

function showMonitor(r) {
  const [cpu, gpu] = r.temps, list = listParts(r), drives = list.filter((t) => t.part.startsWith('partDrive')), ram = list.find((t) => t.id === 'ram');
  syncRows($('temps'), list, buildTemp, fillTemp);
  syncRows($('fans'), r.fans.filter((f) => f !== placeFans(r).rearFan), buildFan, fillFan);   // The rear one tells its speed when it is clicked.

  const known = r.temps.filter((t) => t.value != null);
  const worst = known.find((t) => t.status === 'hot') || known.find((t) => t.status === 'warm');
  $('headline').textContent = !known.length ? 'No temperature yet' : r.alerts.length ? 'Needs attention' : worst ? 'Working hard' : 'Everything is cool';
  $('detail').textContent = known.length ? 'Click a component to see its details.' : 'Temperatures need administrator rights and the PawnIO driver.';

  for (const [part, value, item] of [['partCpu', 'svgCpu', cpu], ['partGpu', 'svgGpu', gpu]]) {
    $(value).textContent = item.value == null ? '' : degrees(item.value);
    $(part).dataset.status = item.status;
  }
  $('partGpu').toggleAttribute('hidden', !hasCard(r));
  $('svgRam').textContent = ram?.shown || '';
  for (const i of [0, 1]) {
    const drive = drives[i], part = $('partDrive' + i);
    part.toggleAttribute('hidden', !drive);
    if (!drive) continue;
    const [name, value] = part.querySelectorAll('tspan'), size = drive.facts?.size, free = drive.facts?.free;
    name.textContent = drive.label;
    value.textContent = drive.shown;
    part.querySelector('.tiny').textContent = size ? sizeText(size) + (free == null ? '' : ` · ${Math.round((1 - free / size) * 100)}%`) : drive.name;
    part.setAttribute('aria-label', drive.label);
    drawDrive(part.querySelector('.stick'), i, /^MZAL|SAMSUNG MZAL/i.test(drive.model || '') ? 42 : 80);
    part.dataset.status = drive.status;
  }

  const fans = placeFans(r), { cpuFan, caseFan, rearFan, gpuFan } = fans;
  $('partRear').toggleAttribute('hidden', !rearFan);
  for (const [selector, fan] of [['.cpuRotor', cpuFan], ['.cpuEdge', cpuFan], ['.frontRotor', caseFan], ['.frontEdge', caseFan], ['.rearEdge', rearFan], ['.gpuRotor', gpuFan]]) {
    for (const node of document.querySelectorAll('#pc ' + selector)) turn(node, fan);
  }
  const power = powerOf(r, fans);
  $('svgPower').textContent = power ? `≈ ${power.total} W` : '';
  $('svgPower').parentElement.toggleAttribute('hidden', !power);
  const about = chosen && describePart(chosen, r, fans);
  if (!about) chosen = null;
  askFront(fans);
  $('swapFans').hidden = !rearFan || (chosen !== 'partFront' && chosen !== 'partRear');
  for (const node of document.querySelectorAll('.overview')) node.hidden = !!about;
  $('partDetail').hidden = !about;
  $('pc').classList.toggle('picked', !!about);
  for (const node of document.querySelectorAll('#pc .hit')) node.classList.toggle('chosen', !!about && (node.id === chosen || (node.id === 'partFace' && chosen === 'partFront')));
  if (about) showPart(about, r);
  paintLights(true);
}

function fillGroups(box, groups) {
  box.replaceChildren(...groups.map((group) => {
    const section = make('section'), list = make('dl');
    for (const [label, value] of group.rows) {
      const row = make('div');
      row.append(make('dt', '', label), make('dd', '', value));
      list.append(row);
    }
    section.append(make('h2', '', group.title), list);
    return section;
  }));
}

/** No sensor sees dust. The desktop side compares the heat of the same work over the weeks. */
function showDust(d) {
  $('dust').hidden = !d;
  if (!d) return;
  $('dustText').textContent = d.learned < 100 ? `Learning how your PC heats up: ${d.learned}%. It needs at least five days with games or heavy work.`
    : d.extra == null ? `It already knows your PC. Comparing: day ${d.days} of ${d.needs}.`
      : d.dusty ? `With the same work it runs ${d.extra} °C hotter than at its best. It may be dust.` : `No sign of dust. With the same work it is ${d.extra} °C above its best.`;
  $('dustMore').textContent = d.cleaned && d.before > 0 ? `Before you cleaned it, it was ${d.before} °C above.` : '';
  $('cleaned').hidden = d.learned < 100;
}

function showDetails(r) {
  showDust(r.dust);
  const groups = r.details.map((g) => ({
    title: g.title,
    rows: g.rows.map((x) => [x.name, x.unit === '%' ? `${Math.round(x.value)}%` : `${x.unit === 'W' ? x.value : Math.round(x.value)} ${x.unit}`]),
  }));
  // Values change every second; the list is rebuilt only when its rows do, so a text selection survives.
  const shape = JSON.stringify(groups.map((g) => [g.title, g.rows.map((x) => x[0])]));
  const box = $('details');
  if (box.dataset.filled !== shape) { fillGroups(box, groups); box.dataset.filled = shape; }
  else box.querySelectorAll('dd').forEach((cell, i) => {
    const text = groups.flatMap((g) => g.rows)[i][1];
    if (cell.textContent !== text) cell.textContent = text;
  });
  $('idle').textContent = r.idleHeaders ? `${r.idleHeaders} fan ${r.idleHeaders === 1 ? 'connector' : 'connectors'} on the board without a signal.` : '';
}

function showSystem(groups) {
  system = groups;
  fillGroups($('groups'), groups);
  const memory = groups.find((g) => g.title === 'RAM');
  drawSticks(memory ? memory.rows.length : 0);
}

const SLOTS = ['A1', 'A2', 'B1', 'B2'];
let sticks = 0;
function drawSticks(count = sticks) {
  sticks = count;
  const box = $('sticks');
  box.replaceChildren();
  const known = places.memory.length === count && places.memory.every((x) => SLOTS.includes(x));
  // Without the board's word, pairs are drawn in the second and fourth slot, where they normally sit, but without a name.
  const filled = known ? places.memory.map((x) => SLOTS.indexOf(x)) : count === 1 ? [1] : count === 2 ? [1, 3] : [0, 1, 2, 3].slice(0, count);
  for (let i = 0; i < 4; i++) {
    const on = filled.includes(i), x = 240 + i * 19;
    box.append(draw('rect', { x: on ? x - 3 : x, y: 52, width: on ? 12 : 6, height: 110, rx: 2, fill: '#2a2f34', stroke: on ? '#5b646d' : 'none' }));
    if (on) for (let k = 0; k < 5; k++) box.append(draw('rect', { class: 'memoryLight', 'data-stick': filled.indexOf(i), x: x - 1, y: 54.500 + k * 21.200, width: 8, height: 20.200, rx: 1.500, fill: '#5b646d' }));
    if (!on || !known) continue;
    const label = draw('text', { x: x + 3, y: 46, class: 'tiny mid' });
    label.textContent = SLOTS[i];
    box.append(label);
  }
}

// ---- Profiles ----

function showState(s) {
  const switched = state?.active !== s.active;
  state = s;
  if (switched) draft = null;
  for (const [box, all] of [[$('profiles'), true], [$('pickProfile'), false]]) {
    if (!box.children.length) {
      for (const name of s.names.filter((n) => all || n !== 'Default')) {
        const choice = button(name, () => send('profile', { name }));
        choice.dataset.name = name;
        if (name === 'Default') choice.title = 'The BIOS controls the fans';
        box.append(choice);
      }
    }
    for (const choice of box.children) if (all) choice.setAttribute('aria-pressed', choice.dataset.name === s.active);
  }
  $('keepRunning').checked = s.keepRunning;
  $('cooler').value = $('pc').dataset.type = s.cooler || 'standard';
  $('frontCount').value = String(frontFans());
  showFrontFans();
  names = { ...s.fanNames };
  showTheme(s.theme || 'dark');
  $('darkWithPc').checked = s.darkWithPc;
  useLanguage(s.language || 'en');
  showFans();
  showLighting();
}

$('cooler').addEventListener('change', (e) => { $('pc').dataset.type = e.target.value; send('cooler', { type: e.target.value }); });
/** Draws as many front fans as the case has. */
function showFrontFans() {
  for (const node of document.querySelectorAll('#pc [data-front]')) node.toggleAttribute('hidden', Number(node.dataset.front) > frontFans());
  $('partFront').toggleAttribute('hidden', !frontFans());
}
$('frontCount').addEventListener('change', (e) => { state.frontFans = Number(e.target.value); showFrontFans(); if (reading && !reading.error) showMonitor(reading); send('frontFans', { count: state.frontFans }); });
$('openSettings').addEventListener('click', () => { askCopy(false); $('copyNote').textContent = ''; $('settings').showModal(); });
function askCopy(asking) {
  $('copyWhat').hidden = !asking;
  $('copyButtons').hidden = asking;
}
$('saveCopy').addEventListener('click', () => send('saveCopy'));
$('loadCopy').addEventListener('click', () => { askCopy(true); $('copyNo').focus(); });
$('copyNo').addEventListener('click', () => { askCopy(false); $('loadCopy').focus(); });
for (const [id, onlyThisPc] of [['copyAll', false], ['copyPc', true]]) $(id).addEventListener('click', () => { askCopy(false); draft = null; send('loadCopy', { onlyThisPc }); });
$('restore').addEventListener('click', () => { $('restoreSure').showModal(); $('restoreNo').focus(); });
$('restoreYes').addEventListener('click', () => { draft = null; send('restore'); });

const icon = (paths) => {
  const svg = draw('svg', { width: 18, height: 18, viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor', 'stroke-width': 1.8, 'stroke-linecap': 'round', 'stroke-linejoin': 'round', 'aria-hidden': 'true' });
  svg.append(draw('path', { d: paths }));
  return svg;
};
const THEMES = {
  dark: ['Dark', 'M20 14.500A8.500 8.500 0 0 1 9.500 4a8.500 8.500 0 1 0 10.500 10.500Z'],
  light: ['Light', 'M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8ZM12 2.500v2M12 19.500v2M2.500 12h2M19.500 12h2M5.300 5.300l1.400 1.400M17.300 17.300l1.400 1.400M5.300 18.700l1.400-1.400M17.300 6.700l1.400-1.400'],
  system: ['System', 'M3.500 5h17v11h-17ZM9 20h6M12 16v4'],
};
for (const [key, [name, paths]] of Object.entries(THEMES)) {
  const choice = button('', () => send('theme', { theme: key }));
  choice.dataset.theme = key;
  choice.setAttribute('role', 'radio');
  choice.append(icon(paths), make('span', '', name));
  $('themes').append(choice);
}
function showTheme(theme) { for (const choice of $('themes').children) choice.setAttribute('aria-checked', choice.dataset.theme === theme); }

for (const [value, name] of Object.entries(LANGUAGES)) { const option = make('option', '', name); option.value = value; $('language').append(option); }
$('language').addEventListener('change', (e) => { useLanguage(e.target.value); send('language', { language: e.target.value }); });
function useLanguage(language) {
  $('language').value = language;
  translator.use(language);
}
$('darkWithPc').addEventListener('change', (e) => send('darkWithPc', { on: e.target.checked }));
$('keepRunning').addEventListener('change', (e) => send('keepRunning', { on: e.target.checked }));

// ---- Fans ----

const PROBLEMS = {
  ignored: 'Does not respond',
  stalls: 'Stops at low speed',
  silent: 'Reports no speed',
  stopped: 'Stopped spinning',
};
const X = (t) => 50 + (t - 20.5) * 10.133, Y = (v) => 278 - v * 2.64;
const role = () => (fanChoice?.cpu ? 'cpu' : 'case');
const curveKey = () => (fanChoice?.cpu ? 'CpuCurve' : 'CaseCurve');

function showFans() {
  const control = reading?.control;
  if (!state || !control) return;
  const label = (f) => names[f.id] || reading.fans.find((x) => x.id === f.id)?.name || f.name;
  fanChoice = control.fans.find((f) => f.id === fanChoice?.id) || control.fans[0] || null;
  const tested = control.fans.length > 0 && control.fans.every((f) => f.tested), some = control.fans.some((f) => f.works);

  $('fanLead').textContent = !control.fans.length ? 'No controllable fans were found.' : custom() ? `Profile: ${state.active}` : 'Profile: Default';
  syncRows($('fanList'), control.fans, (f) => {
    const row = button('', () => { fanChoice = reading.control.fans.find((x) => x.id === f.id); draft = null; showFans(); }, 'pick');
    row.append(make('span'), make('small'));
    return row;
  }, (row, f) => {
    row.setAttribute('aria-pressed', f.id === fanChoice?.id);
    row.children[0].textContent = label(f);
    const problem = f.fault || f.problem;
    row.children[1].className = problem ? 'bad' : '';
    row.children[1].textContent = `${f.rpm} RPM` + (problem ? `. ${PROBLEMS[problem]}` : f.percent != null && !control.testing ? ` at ${f.percent}%` : !control.testing && f.tested ? ', set by the BIOS' : '');
  });
  $('fanFloor').textContent = fanChoice ? `Lowest speed for ${label(fanChoice)}: ${fanChoice.floor}%.` : '';

  // The test card shows until every fan has been tested, and again whenever something is wrong.
  const trouble = control.fans.some((f) => f.fault || (f.tested && !f.works));
  $('testCard').hidden = !control.fans.length || (tested && !trouble && !control.testing && !control.message);
  $('testTitle').textContent = control.testing ? `Testing at ${control.testPercent}%` : trouble ? 'Some fans need another look' : tested ? 'Fan test' : 'Test your fans first';
  $('testText').textContent = control.testing ? `About ${control.testLeft} seconds left. You will hear the fans speed up and slow down.`
    : trouble ? 'Those fans stay with the BIOS. On some Gigabyte boards the BIOS overrides apps: open Smart Fan in the BIOS, set those fans to Full Speed and test again. They will then run at full speed whenever this app is closed.'
      : 'It takes half a minute and checks that each fan does what it is told. Until then the BIOS controls them.';
  $('testMessage').textContent = control.message || (state.needsRestart ? 'The app closed unexpectedly before. Restart Windows so that the BIOS gets its own settings back.' : '');
  $('testBar').hidden = !control.testing;
  $('testBar').firstElementChild.style.width = control.testDone + '%';
  $('startTest').hidden = control.testing;
  $('startTest').textContent = tested ? 'Test again' : 'Test fans';
  $('cancelTest').hidden = !control.testing;

  const usable = !!fanChoice?.works && some;
  $('defaultCard').hidden = custom() || !some || control.testing;
  $('fanResults').replaceChildren(...control.fans.filter((f) => f.works).map((f) => make('p', '', `${label(f)}: from ${f.low} to ${f.high} RPM`)));
  $('curveCard').hidden = !custom() || !usable || control.testing;
  if (!$('curveCard').hidden) showCurve(label(fanChoice));
}

function curvePoints() { return draft || state.profiles[state.active][curveKey()]; }

function speedAt(points, temp) {
  const ts = [...state.curveTemps, 85], vs = [...points, 100];
  if (temp >= 85) return 100;
  if (temp <= ts[0]) return vs[0];
  const i = ts.findIndex((t) => temp <= t);
  return Math.round(vs[i - 1] + (vs[i] - vs[i - 1]) * (temp - ts[i - 1]) / (ts[i] - ts[i - 1]));
}

function showCurve(name) {
  const temps = state.curveTemps, points = curvePoints();
  const [cpu, gpu] = reading.temps;
  const follows = fanChoice.cpu ? cpu.value : Math.max(cpu.value ?? 0, gpu.value ?? 0);
  $('curveTitle').textContent = `${name} · ${state.active}`;
  const now = make('span', '', fanChoice.cpu ? 'Processor at ' : 'Hottest of processor and graphics card: ');
  now.append(make('b', '', degrees(follows)), ', fan at ', make('b', '', fanChoice.percent == null ? 'BIOS speed' : fanChoice.percent + '%'));
  $('curveNow').replaceChildren(now);

  const line = `M50 ${Y(points[0])}` + temps.map((t, i) => `L${X(t)} ${Y(points[i])}`).join('') + `L${X(85)} ${Y(100)}L790 ${Y(100)}`;
  $('curveLine').setAttribute('d', line);
  $('curveArea').setAttribute('d', line + `L790 ${Y(0)}L50 ${Y(0)}Z`);
  const at = Math.max(20.5, Math.min(93, follows ?? 20.5)), y = Y(speedAt(points, at));
  $('curveMark').setAttribute('d', `M${X(at)} ${Y(0)}V${y}`);
  $('curveDot').setAttribute('cx', X(at));
  $('curveDot').setAttribute('cy', y);

  if (!$('curvePoints').children.length) buildCurve();
  temps.forEach((t, i) => {
    const dot = $('curvePoints').children[i], slider = $('curveSliders').children[i];
    dot.setAttribute('cx', X(t));
    dot.setAttribute('cy', Y(points[i]));
    const input = slider.querySelector('input');
    input.min = fanChoice.floor;
    input.value = points[i];
    slider.querySelector('output').textContent = points[i] + '%';
  });
  const factory = state.factory[state.active][curveKey()];
  $('resetCurve').disabled = factory.every((v, i) => v === points[i]);
}

function buildCurve() {
  state.curveTemps.forEach((t, i) => {
    const dot = draw('circle', { r: 9 });
    dot.addEventListener('pointerdown', (e) => {
      dot.setPointerCapture(e.pointerId);
      const move = (m) => {
        const box = $('curve').getBoundingClientRect();
        movePoint(i, (278 - (m.clientY - box.top) * (316 / box.height)) / 2.64);
      };
      const end = () => { dot.removeEventListener('pointermove', move); saveCurve(); };
      dot.addEventListener('pointermove', move);
      dot.addEventListener('lostpointercapture', end, { once: true });
    });
    $('curvePoints').append(dot);
    const slider = make('label', 'slider'), head = make('span', '', `At ${t}°`), input = make('input');
    input.type = 'range';
    input.max = 100;
    input.setAttribute('aria-label', `Speed at ${t} degrees`);
    input.addEventListener('input', () => movePoint(i, Number(input.value)));
    input.addEventListener('change', saveCurve);
    head.append(make('output'));
    slider.append(head, input);
    $('curveSliders').append(slider);
  });
}

function movePoint(index, value) {
  const v = Math.max(fanChoice.floor, Math.min(100, Math.round(value)));
  // A fan may never slow down as it gets hotter, so neighbours move along.
  draft = curvePoints().map((old, j) => (j === index ? v : j < index ? Math.min(old, v) : Math.max(old, v)));
  $('curveSaved').textContent = '';
  showFans();
}

let savedTimer = 0;
function saveCurve() {
  if (!draft) return;
  const points = draft;
  state.profiles[state.active][curveKey()] = points;
  draft = null;
  send('curve', { profile: state.active, role: role(), points });
  $('curveSaved').textContent = 'Saved';
  clearTimeout(savedTimer);
  savedTimer = setTimeout(() => { $('curveSaved').textContent = ''; }, 2500);
}

$('cleaned').addEventListener('click', () => { send('cleaned'); $('cleaned').hidden = true; });
$('resetPeaks').addEventListener('click', () => { powerPeak = 0; send('resetPeaks'); });
$('startTest').addEventListener('click', () => send('test'));
$('cancelTest').addEventListener('click', () => send('cancelTest'));
$('resetCurve').addEventListener('click', () => { draft = [...state.factory[state.active][curveKey()]]; saveCurve(); showFans(); });

// ---- Lighting ----

const MODES = { Static: 'One color', Breathing: 'Breathing', Cycle: 'Color cycle', Rainbow: 'Rainbow', Aurora: 'Aurora', Wave: 'Wave', Comet: 'Snake', Scanner: 'Scanner', Sparkle: 'Sparkle', Embers: 'Embers', Off: 'Off' };
const KEY_MODES = { Ripple: 'Ripple', Reaction: 'Key reaction', Flash: 'Key flash', Trail: 'Key trail', Raindrops: 'Raindrops', Sine: 'Sine wave', Wheel: 'Wheel', Windmill: 'Windmill', Waterfall: 'Waterfall', Blossom: 'Blossom' };
const COLORED = ['Static', 'Breathing', 'Wave', 'Comet', 'Scanner', 'Sparkle', 'Ripple', 'Reaction', 'Flash', 'Raindrops', 'Sine', 'Wheel'], STILL = ['Static', 'Off'];
const warms = (light) => !!light.ByTemperature && COLORED.includes(light.Mode);
const COLORS = { Red: '#ff2020', Orange: '#ff8000', Amber: '#ffaa00', Yellow: '#ffdc00', Lime: '#a0ff00', Green: '#00e050', Turquoise: '#00e0c0', Cyan: '#00c0ff', Ice: '#7cc4e8', Blue: '#2a5cff', Indigo: '#5a30ff', Violet: '#9a50ff', Magenta: '#ff30e0', Pink: '#ff4fa3', 'Warm white': '#ffd9a8', White: '#ffffff' };
// Rounds per second of the effects that the keyboard shares, at each speed, and where a round is when the effect begins. The same as in src/LightEffects.cs.
const ROUNDS = { Cycle: [0, 0.156, 0.303, 0.588], Rainbow: [0, 0.212, 0.411, 0.799], Breathing: [-0.1, 0.198, 0.384, 0.746], Comet: [0, 0.294, 0.504, 0.924], Scanner: [0, 0.67, 1.2, 1.9], Wave: [0.5, 0.361, 0.7, 1.357], Snake: [0, 0.294, 0.504, 0.924] };
function roundsOf(light) {
  const speed = light.Speed || 2, known = ROUNDS[light.Mode];
  if (light.pace) return light.pace;
  return state?.paces?.[`${light.Mode}/${speed}`] || (known && { Turns: known[speed], Offset: known[0] });
}
// Where each of the four colors is reached. The same as in src/TemperatureSteps.cs.
const HEAT = [40, 60, 75, 85];
const hottest = () => Math.max(HEAT[0], ...(reading?.temps || []).slice(0, 2).map((t) => t.value ?? 0));
const LABELS = ['Front fans', 'CPU cooler', 'LED strip', 'Rear fan', 'Other light'];
const STOPS = [[79, 168, 224], [76, 201, 176], [242, 176, 69], [238, 90, 59]];
let search = null, target = 'all';
// Either all devices share one light, or each has its own. There is nothing in between.
const linked = (list) => !list.some((p) => ownLight(p.key));

// The same formulas as src/LightEffects.cs, so that the preview shows what the lights do. The keyboard draws its own effects; these resemble them.
const part1 = (v) => v - Math.floor(v), chance = (i) => part1(Math.sin(i * 12.9898 + 1) * 43758.5453), wave = (v) => 0.5 + 0.5 * Math.sin(v * 2 * Math.PI);
const hue = (turns) => { const h = part1(turns) * 6; return [5, 3, 1].map((k) => { const o = (k + h) % 6; return 255 * (1 - Math.max(0, Math.min(1, Math.min(o, 4 - o)))); }); };
/** The keyboard has effects of its own. Where it cannot do the same as the other lights, this is the one it plays. */
function onKeyboard(light) {
  if (warms(light) && keyboard.color) light = { ...light, ByTemperature: false, Color: keyboard.color };
  if (light.Mode === 'Comet') return { ...light, Mode: 'Snake', pace: roundsOf(light) };
  if (light.Mode === 'Wave' || light.Mode === 'Aurora') return { ...light, Mode: 'Stream', ByTemperature: warms(light), Color: light.Mode === 'Aurora' ? '#18d8a0' : light.Color, pace: roundsOf({ ...light, Mode: 'Wave' }) };
  return light;
}
function colorAt(light, seconds, i, n, y = 0, rows = 3) {
  const speed = (light.Speed || 2) - 1, pace = roundsOf(light), round = pace ? seconds * pace.Turns + pace.Offset : 0, t = seconds * [0.5, 1, 2][speed], x = i / n, seed = i + Math.round(y * 97);
  let rgb = [1, 3, 5].map((k) => parseInt(light.Color.slice(k, k + 2), 16)), share = 1;
  if (light.ByTemperature) {
    const t = Math.max(HEAT[0], Math.min(HEAT[3], Math.round(hottest()))), k = t < HEAT[1] ? 0 : t < HEAT[2] ? 1 : 2, p = k + (t - HEAT[k]) / (HEAT[k + 1] - HEAT[k]);
    rgb = STOPS[k].map((v, j) => v + (STOPS[k + 1][j] - v) * (p - k));
  }
  switch (light.Mode) {
    case 'Off': return [26, 30, 34];
    case 'Cycle': rgb = hue(-round); break;
    case 'Rainbow': rgb = hue(x * 0.85 - round); break;
    case 'Waterfall': rgb = hue(t / 4 - y * 0.6); break;
    case 'Windmill': rgb = hue(t / 5 + Math.atan2(y - 0.4, (x - 0.46) * 3) / 6.283); break;
    case 'Aurora': { const drift = wave(t / 9 + x * 0.6), veil = wave(t / 5 - x * 0.9); rgb = [20 + 110 * drift * (1 - veil), 40 + 190 * veil, 90 + 150 * drift]; break; }
    case 'Wave': share = 0.1 + 0.9 * wave(round - x + 0.25); break;
    case 'Stream': share = 0.3 + 0.7 * wave(round - x * 1.8 + 0.25); break;
    case 'Scanner': { const at = part1(round) * 2; share = Math.max(0, 1 - Math.abs(i / (n - 1 || 1) - (at > 1 ? 2 - at : at)) * 2.2) ** 1.5; break; }
    case 'Blossom': rgb = hue(t / 4 - Math.hypot(x - 0.46, (y - 0.33) / 3) * 1.4); break;
    case 'Wheel': share = 0.08 + 0.92 * wave(t / 3 + Math.atan2(y - 0.4, (x - 0.46) * 3) / 6.283) ** 2; break;
    case 'Flash': share = Math.max(0.04, 1 - Math.abs(Math.abs(x - 0.46) * 2 - part1(t / 2) * 1.2) * 5) * (Math.round(y * 3) === 1 ? 1 : 0.05); break;
    case 'Trail': rgb = hue(chance(seed)); share = Math.max(0.03, 1 - part1(t * 0.35 + chance(seed + 9)) * 1.6); break;
    case 'Embers': { const heat = 0.6 * wave(t * 0.45 + chance(seed)) + 0.4 * wave(t * 0.8 + chance(seed + 50)); rgb = [255, 50 + 95 * heat, 20 * heat]; share = 0.35 + 0.65 * heat; break; }
    case 'Breathing': share = 0.08 + 0.92 * Math.abs(Math.cos(round * Math.PI)); break;
    case 'Comet': share = Math.max(0, 1 - part1(round - x) * 1.8) ** 1.5; break;
    case 'Sparkle': share = 0.06 + 0.94 * wave(t * 0.4 + chance(seed)) ** 3; break;
    case 'Ripple': share = Math.max(0, 1 - Math.abs(Math.hypot(x - 0.46, (y - 0.33) / 3) - part1(t / 2) * 0.7) * 7); break;
    case 'Reaction': share = Math.max(0.04, 1 - part1(t * 0.5 + chance(seed)) * 2.5); break;
    case 'Raindrops': share = Math.max(0.04, 1 - part1(t * 0.7 + chance(i) - y * 0.35) * 2.2); break;
    case 'Snake': { const row = Math.round(y * rows), at = (row + (row % 2 ? 1 - x : x)) / rows; share = Math.max(0.03, Math.min(1, (0.34 - part1(round - at)) / 0.1)); break; }
    case 'Sine': share = Math.max(0.04, 1 - Math.abs(y - 0.33 - 0.33 * Math.sin((x - t / 3) * 6.283)) * 3.2); break;
  }
  share *= 0.3 + light.Brightness * 0.007; // On screen, dim lights are shown a little brighter than they are.
  return rgb.map((v) => Math.round(v * share));
}
const css = (rgb) => `rgb(${rgb.join(' ')})`;

const profile = () => state.profiles[state.active];
const ownLight = (key) => profile().Own?.[key];
const lightOf = (key) => { const l = ownLight(key) || profile().Light; return state.allDark ? { ...l, Mode: 'Off' } : l; };

function parts() {
  if (!lights) return [];
  const saved = new Map(state.lights.map((l) => [l.Key, l])), list = [];
  for (let i = 0; i < lights.memory; i++) list.push({ key: 'memory' + i, label: lights.memory === 1 ? 'RAM' : `RAM ${i + 1}`, slot: places.memory.length === lights.memory ? places.memory[i] : null, on: (saved.get('memory' + i) || saved.get('memory'))?.On ?? true, kind: 'memory' });
  // Connectors with the same name are one thing to the person, so they share a switch.
  for (const zone of lights.zones) {
    const part = saved.get(zone.key);
    if (!part?.Label) continue;
    const same = list.find((p) => p.key === part.Label);
    if (same) { same.keys.push(zone.key); same.on = same.on || part.On; continue; }
    list.push({ key: part.Label, keys: [zone.key], label: part.Label, on: part.On, kind: /fan|cooler/i.test(part.Label) ? 'fan' : 'strip' });
  }
  if (keyboard.present) list.push({ key: 'keyboard', label: 'Keyboard', on: state.keyboardOn, kind: 'keyboard' });
  return list;
}

/** The four slots of the board, with the one of this stick filled. */
function drawSlots(slot) {
  const art = draw('svg', { viewBox: '0 0 34 28', class: 'slots', 'aria-hidden': 'true' });
  SLOTS.forEach((name, i) => art.append(draw('rect', { x: 1 + i * 8.5, y: 1, width: 6.5, height: 26, rx: 1.5, class: name === slot ? 'here' : '' })));
  return art;
}

function switchPart(p, on) {
  if (p.kind === 'keyboard') send('keyboardLights', { on });
  else if (p.kind === 'memory') send('lightPart', { key: p.key, label: p.label, on });
  else p.keys.forEach((key) => send('lightPart', { key, label: p.label, on }));
}

function showLighting() {
  if (!state || !lights) return;
  const board = lights.zones.length > 0, any = board || lights.memory > 0 || keyboard.present, list = parts();
  const together = linked(list);
  if (together) target = 'all'; else if (!list.some((p) => p.key === target)) target = list[0].key;
  $('lightLead').textContent = !any ? (lights.waiting ? 'Looking for your lights' : lights.rival ? 'Waiting for OpenRGB to close' : 'No lights were found') : list.length ? `Profile: ${state.active}` : 'No lights identified yet.';
  $('rivalCard').hidden = !lights.rival;
  $('boardCard').hidden = !lights.boardMissing || !!search;
  const found = lights.memoryFound || [], usable = found.length > 0 && found.every((s) => s.ok);
  $('memoryCard').hidden = lights.rival || !!lights.memory || !!search || (!found.length && !(state.memoryAllowed && lights.memoryProblem));
  $('memoryTitle').textContent = usable ? 'RAM lights found' : found.length ? 'RAM lights not recognized' : 'The RAM lights did not answer';
  $('memoryText').textContent = usable ? `The controller is ${found[0].version}, with ${found[0].leds} lights per stick, which TermoGauge knows. It would change only their live color, never save anything on them, and never touch the chip that holds the RAM's own data. Switching the PC off and on always brings back their original effect.`
    : found.length ? `This controller, ${found[0].version || 'without a name'}, is not one that TermoGauge knows, so it leaves it alone.` : lights.memoryProblem;
  $('allowMemory').parentElement.hidden = !usable && !state.memoryAllowed;
  $('allowMemory').textContent = usable ? 'Use the RAM lights' : 'Try again';
  $('offCard').hidden = state.lightsEnabled || !any || lights.rival || !!search;
  $('releaseLights').hidden = !state.lightsEnabled || !any || !!search;
  $('darkCard').hidden = !state.allDark || !state.lightsEnabled || !!search;
  $('linkBox').hidden = $('linkNote').hidden = list.length < 2;
  $('linked').checked = together;

  const named = (mode) => MODES[mode] || KEY_MODES[mode];
  syncRows($('lightParts'), list.map((p) => ({ ...p, id: p.key })), (p) => {
    const row = make('div', 'target'), pick = button('', () => { focusOn(p.id); }, 'pick');
    pick.append(make('i'), make('span'), make('small'));
    if (p.slot) { pick.classList.add('has'); pick.append(drawSlots(p.slot)); }
    row.append(pick);
    const label = make('label', 'switch'), input = make('input');
    input.type = 'checkbox';
    input.addEventListener('change', () => switchPart(parts().find((x) => x.key === p.id), input.checked));
    label.append(input, make('span'));
    row.append(label);
    return row;
  }, (row, p) => {
    const [, name, about] = row.firstChild.children;
    row.firstChild.setAttribute('aria-pressed', (together ? focused : target) === p.id);
    name.textContent = p.label;
    if (p.slot) name.append(make('small', 'where', p.slot));
    about.textContent = !p.on ? 'Turned off' : warms(lightOf(p.id)) ? (lightOf(p.id).Mode === 'Static' ? 'By temperature' : `${named(lightOf(p.id).Mode)}, by temperature`) : named(lightOf(p.id).Mode);
    const input = row.querySelector('input');
    input.checked = p.on;
    input.disabled = !state.lightsEnabled;
    input.setAttribute('aria-label', `Control ${p.label}`);
  });
  $('lightProblem')?.remove();
  if (keyboard.problem && state.keyboardOn) { const note = make('p', 'warmText', 'The keyboard did not answer. Check its cable.'); note.id = 'lightProblem'; $('lightParts').after(note); }
  // Once the connectors are known this has no daily use, so it becomes a small button at the end of the page.
  $('findLights').hidden = !board || !!search || state.lights.some((l) => l.Label && !l.Key.startsWith('memory'));
  $('findAgain').hidden = !board || !!search || !$('findLights').hidden;

  $('findCard').hidden = !search || !board;
  $('effectCard').hidden = !any || !!search;
  if (any && !search) showEffect(list);
}

// While the lights are linked a device can be picked first: the first change made then belongs to it alone.
let focused = null;
function focusOn(key) {
  if (linked(parts())) focused = focused === key ? null : key; else target = key;
  showLighting();
}

function showEffect(list) {
  const part = list.find((p) => p.key === (target === 'all' ? focused : target)), light = (part && ownLight(part.key)) || profile().Light;
  $('effectTitle').textContent = part ? part.label : 'All lights';
  $('effectNote').textContent = !part ? 'They all change at once' : part.slot ? `Only the stick in slot ${part.slot} changes` : part.kind === 'keyboard' ? 'Only the keyboard changes' : '';

  const modes = part?.kind === 'keyboard' ? { ...MODES, Off: undefined, ...KEY_MODES } : MODES, box = $('modes');
  if (part?.kind === 'keyboard') { delete modes.Off; modes.Off = MODES.Off; }   // Off stays last.
  if (box.dataset.shape !== Object.keys(modes).join()) {
    box.dataset.shape = Object.keys(modes).join();
    box.replaceChildren(...Object.entries(modes).map(([mode, text]) => {
      const tile = button('', () => changeLight({ Mode: mode })), art = make('canvas');
      art.width = 240; art.height = 72;
      tile.dataset.mode = mode;
      tile.setAttribute('role', 'radio');
      tile.append(art, text);
      return tile;
    }));
  }
  for (const tile of box.children) tile.setAttribute('aria-checked', tile.dataset.mode === light.Mode);
  const warm = warms(light);
  $('byTemperature').checked = !!light.ByTemperature;
  $('colors').hidden = warm;
  $('heat').hidden = $('heatNote').hidden = !warm;
  $('keyboardNote').hidden = !warm || !keyboard.present || !state.keyboardOn || (!!part && part.kind !== 'keyboard');
  $('colorBox').hidden = !COLORED.includes(light.Mode);
  if (!$('colors').children.length) {
    for (const [name, hex] of Object.entries(COLORS)) {
      const swatch = button('', () => changeLight({ Color: hex }));
      swatch.style.background = hex;
      swatch.dataset.color = hex;
      swatch.setAttribute('aria-label', name);
      swatch.title = name;
      $('colors').append(swatch);
    }
    const mine = make('input');
    mine.type = 'color';
    mine.title = 'Another color';
    mine.setAttribute('aria-label', 'Another color');
    mine.addEventListener('change', () => changeLight({ Color: mine.value }));
    $('colors').append(mine);
    [['Slow', 1], ['Normal', 2], ['Fast', 3]].forEach(([name, value]) => { const b = button(name, () => changeLight({ Speed: value })); b.dataset.speed = value; $('speed').append(b); });
  }
  for (const swatch of $('colors').querySelectorAll('button')) swatch.setAttribute('aria-pressed', swatch.dataset.color === light.Color.toLowerCase());
  $('colors').lastChild.value = light.Color;
  $('brightBox').hidden = light.Mode === 'Off';
  if (document.activeElement !== $('bright')) $('bright').value = light.Brightness;
  $('brightValue').textContent = light.Brightness + '%';
  $('speedBox').hidden = STILL.includes(light.Mode);
  for (const b of $('speed').children) b.setAttribute('aria-pressed', Number(b.dataset.speed) === (light.Speed || 2));
  showBeat(light);
  showPreview(list);
}

function showPreview(list) {
  const box = $('lightPreview'), shape = list.map((p) => p.key + (p.slot || '')).join('|');
  if (box.dataset.shape !== shape) {
    box.dataset.shape = shape;
    box.replaceChildren(...list.map((p) => {
      const figure = button('', () => focusOn(p.key));
      figure.dataset.key = p.key;
      let art;
      if (p.kind === 'keyboard') { art = make('canvas'); art.width = 460; art.height = 200; } else {
        art = draw('svg', { viewBox: p.kind === 'fan' ? '-58 -58 116 116' : p.kind === 'memory' ? '0 0 150 60' : '0 0 130 60', 'aria-hidden': 'true' });
        if (p.kind === 'fan') { const g = draw('g', {}); drawFan(g, true); art.append(g); }
        else if (p.kind === 'memory') {
          art.append(draw('path', { d: 'M3 20H147V54H82l-3 -4 -3 4H3Z', fill: '#2a2f34', stroke: '#4a5057' }));
          for (let i = 0; i < 5; i++) art.append(draw('rect', { class: 'led', x: 4 + i * 28.500, y: 7, width: 28, height: 13, rx: 2 }));
        } else art.append(draw('rect', { class: 'led', x: 6, y: 22, width: 118, height: 16, rx: 8 }));
      }
      figure.append(art, p.label);
      if (p.slot) figure.append(make('span', 'where', `Slot ${p.slot}`));
      return figure;
    }));
  }
  for (const figure of box.children) figure.setAttribute('aria-pressed', figure.dataset.key === (target === 'all' ? focused : target));
  paintLights(true);
}

function paintCanvas(canvas, light, seconds, cols, rows, frame) {
  const g = canvas.getContext('2d'), w = canvas.width, h = canvas.height, pad = frame ? 14 : 10, gap = frame ? 5 : 4;
  const cw = (w - pad * 2 - gap * (cols - 1)) / cols, ch = (h - pad * 2 - gap * (rows - 1)) / rows;
  g.clearRect(0, 0, w, h);
  if (frame) { g.fillStyle = '#23272b'; g.beginPath(); g.roundRect(0, 0, w, h, 16); g.fill(); }
  for (let y = 0; y < rows; y++) for (let x = 0; x < cols; x++) {
    g.fillStyle = css(light ? colorAt(light, seconds, x, cols, y / rows, rows) : [58, 64, 71]);
    g.beginPath(); g.roundRect(pad + x * (cw + gap), pad + y * (ch + gap), cw, ch, 4); g.fill();
  }
}

const calm = matchMedia('(prefers-reduced-motion:reduce)');
let paintedAt = 0, effectsFrom = 0;
/** Colors every drawing of a light: the case on Monitor, and the devices and effects on Lighting. */
function paintLights(now) {
  if (!state || !lights) return;
  const seconds = calm.matches ? 1.3 : (performance.now() - effectsFrom) / 1000, list = parts();
  // While this app controls the lights the drawings wear their colors; otherwise they are gray, or a preview on Lighting.
  const wears = (key, preview) => { const p = list.find((x) => x.key === key); return p?.on && (preview || (state.lightsEnabled && !lights.rival)) ? lightOf(key) : null; };
  const fill = (nodes, light, none) => nodes.forEach((node, i) => { node.style.fill = light ? css(colorAt(light, seconds, i, nodes.length)) : none; });
  if (!$('monitor').hidden) {
    const front = wears('Front fans');
    document.querySelectorAll('#pc [data-light] .aura').forEach((aura) => fill([...aura.children], front, '#0b0d0f'));
    const glow = front ? colorAt(front, seconds, 0, 8) : null, bright = !!glow && Math.max(...glow) > 70;
    $('pc').style.setProperty('--front', glow ? css(glow) : '#5b646d');
    document.documentElement.style.setProperty('--spill', bright ? css(glow) : 'transparent');   // Its gradient is outside the drawing.
    $('partFace').classList.toggle('shining', bright);
    for (let i = 0; i < 4; i++) fill([...document.querySelectorAll(`#sticks [data-stick="${i}"]`)], wears('memory' + i), '#5b646d');
  }
  if ($('lighting').hidden) return;
  for (const row of $('lightParts').children) {
    const light = wears(row.dataset.id, true);
    row.querySelector('i').style.background = light ? css(colorAt(light, seconds, 0, 8)) : '';
  }
  if ($('effectCard').hidden) return;
  for (const figure of $('lightPreview').children) {
    const key = figure.dataset.key, light = wears(key, true), art = figure.firstChild;
    if (key === 'keyboard') paintCanvas(art, light && onKeyboard(light), seconds, 16, 5, true);
    else { const leds = art.querySelectorAll('.aura path, .led'); fill([...leds], light, art.querySelector('.aura') ? '#0b0d0f' : '#3a4047'); }
  }
  // The little pictures look like a keyboard, so they show what the keyboard does, unless another device is being changed.
  const chosen = target === 'all' ? focused : target, asKeyboard = (chosen ? chosen === 'keyboard' : list.some((x) => x.kind === 'keyboard' && x.on)) ? onKeyboard : (x) => x;
  const part = target !== 'all' && ownLight(target), light = part || profile().Light;
  for (const tile of $('modes').children) paintCanvas(tile.firstChild, asKeyboard({ ...light, Mode: tile.dataset.mode, Brightness: 100 }), seconds, 12, 3, false);
}
function tick(now) {
  if (now - paintedAt > 66 && !document.hidden) { paintedAt = now; if (!calm.matches) paintLights(); }
  requestAnimationFrame(tick);
}
requestAnimationFrame(tick);

// ---- Keeping step with the keyboard ----
// The S98 plays its effects by itself and tells nobody where it is, so the person shows it: a press each time something easy to see happens.

const BEATS = {
  Cycle: ['the whole keyboard turns red', 'It is red now'], Rainbow: ['the left end of the keyboard turns red', 'It is red now'], Breathing: ['the keyboard is at its brightest', 'It is brightest now'],
  Comet: ['the light starts again at the top left', 'It starts now'], Scanner: ['the light reaches the left end', 'It is there now'],
};
const PRESSES = 5;
let beats = [], beatFor = '';
function showBeat(light) {
  const mine = keyboard.present && lightOf('keyboard'), key = `${light.Mode}/${light.Speed || 2}`;
  const fits = !!BEATS[light.Mode] && !!mine && state.keyboardOn && state.lightsEnabled && !state.allDark && !lights.rival && mine.Mode === light.Mode && (mine.Speed || 2) === (light.Speed || 2);
  $('beatBox').hidden = !fits;
  if (!fits) return;
  $('beatText').textContent = `Press the button each time ${BEATS[light.Mode][0]}.`;
  $('beat').textContent = BEATS[light.Mode][1];
  if (beatFor !== key) { beatFor = key; beats = []; $('beatNote').textContent = state.paces?.[key] ? 'Already adjusted. Press again if they drift apart.' : 'One press lines the lights up. Five in a row also learn the speed of the keyboard.'; }
}
/** The steadiest pace through some moments, one round apart, and how far the worst one is from it, in rounds. */
function steady(moments) {
  const n = moments.length, middle = (n - 1) / 2, mean = moments.reduce((a, b) => a + b) / n;
  const round = moments.reduce((sum, m, i) => sum + (i - middle) * (m - mean), 0) / moments.reduce((sum, _, i) => sum + (i - middle) ** 2, 0);
  return { round, last: mean + (n - 1 - middle) * round, off: Math.max(...moments.map((m, i) => Math.abs(m - mean - (i - middle) * round))) / round };
}
function beat() {
  const light = lightOf('keyboard'), pace = roundsOf(light), now = (performance.now() - effectsFrom) / 1000;
  if (!pace) return;
  if (beats.length && now - beats.at(-1) < 0.25) return;   // The same press twice.
  // A long silence begins a new series.
  if (beats.length && now - beats.at(-1) > Math.max(3, 4 / pace.Turns)) beats = [];
  beats.push(now);
  let turns = pace.Turns, at = now, left = PRESSES - beats.length, note = left === 1 ? 'Lined up. Press once more to learn the speed.' : `Lined up. Press ${left} more times in a row to learn the speed.`;
  if (beats.length >= PRESSES) {
    beats = beats.slice(-12);
    const found = steady(beats);
    if (found.off > 0.2 || found.round < 0.3 || found.round > 40) { beats = [now]; note = 'Those presses were uneven, so the speed stays as it was. Try again.'; } else { turns = 1 / found.round; at = found.last; note = `Learned: one round every ${found.round.toFixed(1)} s.`; }
  }
  const learned = { Turns: turns, Offset: -part1(turns * at) };
  state.paces = { ...state.paces, [beatFor]: learned };
  send('pace', { mode: light.Mode, speed: light.Speed || 2, turns: learned.Turns, offset: learned.Offset });
  $('beatNote').textContent = note;
}
// On the way down, as the way up comes a little later.
$('beat').addEventListener('pointerdown', (e) => { if (e.button === 0) beat(); });
$('beat').addEventListener('click', (e) => { if (e.detail === 0) beat(); });

function changeLight(change) {
  const list = parts(), p = profile();
  state.allDark = false;
  if (linked(list) && focused && list.some((x) => x.key === focused)) {
    // One device goes its own way, so all of them do. Each starts from what it shows now.
    p.Own = Object.fromEntries(list.map((x) => [x.key, { ...p.Light }]));
    target = focused;
    send('unlinkLights', { profile: state.active, devices: list.map((x) => x.key) });
  }
  focused = null;
  const all = linked(list), light = { ...(all ? p.Light : ownLight(target) || p.Light), ...change };
  if (all) p.Light = light; else p.Own[target] = light;
  sendLight(all ? null : target, light);
  showLighting();
}
const sendLight = (device, light) => send('light', { profile: state.active, device, mode: light.Mode, color: light.Color, brightness: light.Brightness, speed: light.Speed || 2, byTemperature: !!light.ByTemperature });
$('byTemperature').addEventListener('change', (e) => changeLight({ ByTemperature: e.target.checked }));
$('linked').addEventListener('change', (e) => {
  const list = parts(), p = profile();
  if (e.target.checked) {
    // The light on screen becomes everybody's, unless only the keyboard can show it.
    const light = ownLight(target);
    if (light && MODES[light.Mode]) { p.Light = { ...light }; sendLight(null, p.Light); }
    p.Own = {};
    send('linkLights', { profile: state.active });
  } else {
    p.Own = Object.fromEntries(list.map((x) => [x.key, { ...p.Light }]));
    target = focused || list[0].key;
    send('unlinkLights', { profile: state.active, devices: list.map((x) => x.key) });
  }
  focused = null;
  showLighting();
});

function findNext() {
  const zone = search.zones[search.at];
  if (!zone) { endFind(); return; }
  send('find', { key: zone.key });
  $('findTitle').textContent = `What is blinking? ${search.at + 1} of ${search.zones.length}`;
  $('findChoices').replaceChildren(...LABELS.map((label) => button(label, () => answer(label))), button('Nothing', () => answer('')));
  showLighting();
  $('findChoices').firstChild.focus();
}
function answer(label) {
  send('lightPart', { key: search.zones[search.at].key, label, on: true });
  search.at += 1;
  findNext();
}
function endFind() {
  search = null;
  send('find', { key: null });
  showLighting();
}

const startSearch = () => { search = { at: 0, zones: [...lights.zones] }; findNext(); };
$('findLights').addEventListener('click', startSearch);
$('findAgain').addEventListener('click', startSearch);
$('lightsBack').addEventListener('click', () => send('allDark', { on: false }));
$('closeRival').addEventListener('click', () => send('closeRival'));
$('stopFind').addEventListener('click', endFind);
$('allowMemory').addEventListener('click', () => send('allowMemory', { on: true }));
$('retryLights').addEventListener('click', () => send('refreshLights'));
$('takeLights').addEventListener('click', () => send('lightsEnabled', { on: true }));
$('releaseLights').addEventListener('click', () => { send('lightsEnabled', { on: false }); scrollTo(0, 0); });   // The card at the top takes them back.
$('bright').addEventListener('input', (e) => { $('brightValue').textContent = e.target.value + '%'; });
$('bright').addEventListener('change', (e) => changeLight({ Brightness: Number(e.target.value) }));

// ---- Tour ----

// For the first time, and again from Settings: the page it needs, what it points at, and as few words as will do.
const TOUR = [
  ['monitor', () => document.querySelector('.case'), 'Your PC, live', 'Click any part, here or in the list, to see its details.'],
  ['monitor', () => $('profiles'), 'One click, one mood', 'Silent, Gaming and Night change fans and lights together. Default leaves the fans to the BIOS.'],
  ['fansPage', () => ($('testCard').hidden ? $('fanList') : $('testCard')), 'Test your fans once', 'It takes half a minute. After it, your profile can control their speed by temperature.'],
  ['lighting', () => ($('findLights').hidden ? $('lightParts') : $('findLights')), 'Your lights', 'Change them all at once or one by one. If the case lights are missing, find them here.'],
  ['monitor', () => $('openSettings'), 'Make it yours', 'Language, appearance and a copy of your settings. When you close the window, the app stays next to the clock.'],
];
let tourStep = 0;
function startTour() {
  if ($('settings').open) $('settings').close();
  choose(null);
  tourStep = 0;
  if (!state.tourSeen) { state.tourSeen = true; send('tourSeen'); }   // Shown once is enough, even if it is cut short.
  $('tour').showModal();
  showTour();
}
function showTour() {
  const [page, target, title, text] = TOUR[tourStep], last = tourStep === TOUR.length - 1;
  openPage(page);
  $('tourTitle').textContent = title;
  $('tourText').textContent = text;
  $('tourCount').textContent = `${tourStep + 1} of ${TOUR.length}`;
  $('tourBack').hidden = !tourStep;
  $('tourSkip').hidden = last;
  $('tourNext').textContent = last ? 'Done' : 'Next';
  target()?.scrollIntoView({ block: 'nearest' });
  placeTour();
  $('tourNext').focus();
}
/** The light goes on the target, and the bubble to the side with the most room: below, above, right, left or inside. */
function placeTour() {
  if (!$('tour').open) return;
  const seen = TOUR[tourStep][1]()?.getBoundingClientRect(), box = seen?.width ? seen : new DOMRect(innerWidth / 2, innerHeight / 3, 0, 0), bubble = $('tourBubble'), arrow = $('tourArrow'), w = bubble.offsetWidth, h = bubble.offsetHeight, gap = 20, edge = 12;
  Object.assign($('tourSpot').style, { left: box.left - 6 + 'px', top: box.top - 6 + 'px', width: box.width + 12 + 'px', height: box.height + 12 + 'px' });
  const fit = (v, size, room) => Math.max(edge, Math.min(room - size - edge, v)), midX = box.left + box.width / 2, midY = box.top + box.height / 2;
  let x = fit(midX - w / 2, w, innerWidth), y = fit(midY - h / 2, h, innerHeight), side = 'none';
  if (box.bottom + gap + h + edge <= innerHeight) { y = box.bottom + gap; side = 'top'; } else if (box.top - gap - h >= edge) { y = box.top - gap - h; side = 'bottom'; } else if (box.right + gap + w + edge <= innerWidth) { x = box.right + gap; side = 'left'; } else if (box.left - gap - w >= edge) { x = box.left - gap - w; side = 'right'; }
  Object.assign(bubble.style, { left: x + 'px', top: y + 'px' });
  arrow.hidden = side === 'none';
  const along = (v, from, size) => Math.max(18, Math.min(size - 32, v - from - 7)) + 'px';
  Object.assign(arrow.style, { left: side === 'left' ? '-7px' : side === 'right' ? w - 7 + 'px' : along(midX, x, w), top: side === 'top' ? '-7px' : side === 'bottom' ? h - 7 + 'px' : along(midY, y, h) });
}
$('tourNext').addEventListener('click', () => { if (tourStep === TOUR.length - 1) $('tour').close(); else { tourStep += 1; showTour(); } });
$('tourBack').addEventListener('click', () => { tourStep -= 1; showTour(); });
$('tourSkip').addEventListener('click', () => $('tour').close());
$('tour').addEventListener('close', () => openPage('monitor'));   // Escape ends here too.
$('showTour').addEventListener('click', startTour);
window.addEventListener('resize', placeTour);

// ---- Messages ----

const handlers = {
  reading: showReading,
  system: showSystem,
  effectsStart(seconds) { effectsFrom = performance.now() - (seconds || 0) * 1000; beats = []; },
  notify(alert) { send('notify', { title: translator.say(alert.title), text: translator.say(alert.text) }); },
  places(value) { places = value; $('version').textContent = 'Version ' + value.version; drawSticks(); $('lightParts').replaceChildren(); showLighting(); if (reading) showReading(reading, true); },
  copy(text) { $('copyNote').textContent = text; },
  state: showState,
  lights(value) { lights = value; if (!value.zones.length) search = null; showLighting(); },
  keyboard(value) { keyboard = value; showLighting(); },
  history(past) { for (const [id, values] of Object.entries(past)) history.set(id, values);
  },
};

drawSticks(0);
if (window.chrome && window.chrome.webview) {
  window.chrome.webview.addEventListener('message', (e) => handlers[e.data.type]?.(e.data.data));
  window.chrome.webview.postMessage(JSON.stringify({ cmd: 'ready' }));
}
