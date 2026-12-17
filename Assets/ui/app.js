// The app window. The host (ManagerForm.cs) sends {state} after every change and carries out the commands posted by
// send(); this page only draws. Names and paths are always set as text, never as markup.
//
// The left side is where you pick (a picture, or a face on the Clock page). The panel on the right previews the pair and
// edits the clock. Clock changes are saved at once for that type of wallpaper; the wallpaper changes only on Use.
const host = window.chrome.webview;
const send = (cmd, data = {}) => host.postMessage({ cmd, ...data });

const TYPES = { wallpapers: 'Wallpapers', live: 'Live', depth: 'Depth' };
const KIND = { wallpapers: 'still', live: 'Live', depth: 'Depth' }; // as in "a still wallpaper"
let S = null; // the latest state
const ui = Object.assign({ page: 'wallpapers', sort: 'new', display: null, show: null, tab: 'depth', clockType: null, sel: {}, open: { clockFine: true }, told: {} },
  JSON.parse(localStorage.getItem('ui2') || '{}'));
const remember = () => localStorage.setItem('ui2', JSON.stringify({ ...ui, find: undefined }));

// ---- small helpers ----------------------------------------------------------------------------------------------

const $ = (id) => document.getElementById(id);
const main = $('main');

function h(tag, props, ...kids) {
  const [name, ...classes] = tag.split('.');
  const el = document.createElement(name || 'div');
  if (classes.length) el.className = classes.join(' ');
  for (const [key, value] of Object.entries(props || {})) {
    if (value === undefined || value === null || value === false) continue;
    if (key.startsWith('on')) el.addEventListener(key.slice(2), value);
    else if (key === 'style') el.style.cssText = value;
    else if (key in el && key !== 'list') el[key] = value;
    else el.setAttribute(key, value === true ? '' : value);
  }
  el.append(...kids.flat().filter((k) => k !== null && k !== undefined && k !== false));
  return el;
}

// Glyphs from Segoe Fluent Icons, the icon font that ships with Windows 11.
const ICONS = {
  picture: 'E91B', live: 'E714', depth: 'E81E', clock: 'E823', shows: 'E786', gear: 'E713', add: 'E710', search: 'E721', close: 'E711',
  play: 'E768', pause: 'E769', next: 'E893', mute: 'E74F', sound: 'E767', back: 'E72B', check: 'E73E', web: 'E774', code: 'E943',
  info: 'E946', warning: 'E7BA', error: 'E783', full: 'E740', folder: 'E8B7', trash: 'E74D', flash: 'E945', star: 'E734', file: 'E8E5', down: 'E70D', screen: 'E7F4',
};
const ic = (name) => h('i.ic', { ariaHidden: 'true' }, String.fromCharCode(parseInt(ICONS[name], 16)));
const btn = (label, onclick, kind = '', icon = null, more = {}) => h('button.btn' + kind, { type: 'button', onclick, ...more }, icon && ic(icon), label && h('span', null, label));

const plural = (n, one, many = one + 's') => `${n} ${n === 1 ? one : many}`;
const item = (id) => S.backdrop.id === id ? S.backdrop : S.items.find((i) => i.id === id);
// A video with a cut-out is pictured by the frame the cut-out was made from, so its address changes with the cut-out.
const thumb = (i, size = 800, cut = false) => `/thumb/${encodeURIComponent(i.id)}/${cut ? 'cut' : 'pic'}/${size}?v=${encodeURIComponent(cut ? i.cut : i.entry + (i.kind === 'video' && i.cut ? i.cut : ''))}`;
const pictured = (i) => i.kind === 'image' || i.kind === 'video';
const backImage = (el, i) => { // changes the picture only when needed, so it doesn't blink
  const image = i && pictured(i) ? `url("${thumb(i)}")` : 'none';
  if (el.image !== image) { el.image = image; el.style.backgroundImage = image; }
};

/** Keeps a container's children in step with a list without rebuilding (or reloading) the ones that stay. */
function sync(box, list, make, keyOf = (i) => i.id) {
  const cells = box.cells ??= new Map();
  const keys = new Set(list.map(keyOf));
  for (const [key, cell] of cells) if (!keys.has(key)) { cell.el.remove(); cells.delete(key); }
  let at = box.firstChild;
  for (const i of list) {
    let cell = cells.get(keyOf(i));
    if (!cell) cells.set(keyOf(i), cell = make(i));
    if (cell.el === at) at = at.nextSibling;
    else box.insertBefore(cell.el, at);
    cell.update(i);
  }
}

/** Rebuilds a small area only when what it shows has changed, so open menus and focus survive unrelated updates. */
function redraw(el, signature, build) {
  const sig = JSON.stringify(signature);
  if (el.sig === sig) return;
  el.sig = sig;
  el.replaceChildren(...[build()].flat().filter(Boolean));
}

// ---- dialogs, menus, toasts -------------------------------------------------------------------------------------

function ask({ title, text, value, type = 'text', ok = 'OK' }) {
  return new Promise((resolve) => {
    const input = value === undefined ? null : h('input', { type, value, id: 'ask-value', ariaLabel: title, spellcheck: false });
    const dialog = h('dialog.ask', { onclose: () => { dialog.remove(); resolve(dialog.returnValue !== 'ok' ? null : input ? input.value.trim() : true); } },
      h('form', { method: 'dialog' }, h('h2', null, title), text && h('p', null, text), input,
        h('.row', null, h('button.btn', { type: 'button', onclick: () => dialog.close('') }, 'Cancel'), h('button.btn.go', { value: 'ok' }, ok))));
    document.body.append(dialog);
    dialog.showModal();
    input?.select();
  });
}

function menu(anchor, entries) {
  const box = h('.menu', { popover: 'auto' }, entries.map(([icon, label, about, run]) =>
    h('button', { type: 'button', onclick: () => { box.hidePopover(); run(); } }, ic(icon), h('span', null, label, about && h('small', null, about)))));
  box.addEventListener('toggle', (e) => { if (e.newState === 'closed') box.remove(); });
  document.body.append(box);
  box.showPopover();
  const a = anchor.getBoundingClientRect(), b = box.getBoundingClientRect();
  box.style.left = Math.max(8, Math.min(a.left, innerWidth - b.width - 8)) + 'px';
  box.style.top = (a.bottom + 6 + b.height > innerHeight ? Math.max(8, a.top - b.height - 6) : a.bottom + 6) + 'px';
}

const TOAST_ICONS = { info: 'info', success: 'check', notice: 'warning', error: 'error' };
/**
 * A short message over the page: a title, a plain reason and, where there is one, the next step.
 * @param kind info, success, notice (nothing broke, but it didn't happen) or error.
 * @param actions [[label, run]]. @param key A later message with the same key replaces this one.
 */
function toast({ title, detail, kind = 'info', actions = [], key, sticky = false }) {
  const box = $('toasts');
  if (key) [...box.children].filter((x) => x.key === key).forEach((x) => x.remove());
  const close = () => { clearTimeout(timer); el.remove(); };
  const el = h('.toast.' + kind, { role: kind === 'error' || kind === 'notice' ? 'alert' : 'status' }, ic(TOAST_ICONS[kind]),
    h('div', null, h('b', null, title), detail && h('p', null, detail), actions.length > 0 && h('.row', null, actions.map(([label, run]) => h('button.link', { type: 'button', onclick: () => { close(); run(); } }, label)))),
    h('button.btn.plain', { type: 'button', ariaLabel: 'Dismiss', title: 'Dismiss', onclick: close }, ic('close')));
  el.key = key;
  let timer = 0;
  const wait = () => { if (!sticky) timer = setTimeout(close, kind === 'error' || kind === 'notice' ? 12000 : actions.length ? 8000 : 5000); };
  el.addEventListener('pointerenter', () => clearTimeout(timer)); // stays while you read it
  el.addEventListener('pointerleave', wait);
  box.append(el);
  while (box.children.length > 3) box.firstChild.remove();
  wait();
}
const isHere = (id) => ui.page in TYPES && current()?.id === id;
const showIt = (id) => item(id) && !isHere(id) ? [['Show it', () => { const i = item(id); if (i) reveal(i); }]] : [];

/** A message from the host. */
function hostToast({ title, detail, kind, show, undo, added, key, log, sticky }) {
  const about = show && item(show);
  if (added && about && pageHolds(about)) reveal(about);
  toast({ title, detail, kind, key, sticky, actions: [...(undo ? [['Undo', () => send('undo', { token: undo })]] : []), ...(show ? showIt(show) : []), ...(log ? [['Open the log', () => send('openLog')]] : [])] });
}

// ---- what is on the desktop, and where Use goes -----------------------------------------------------------------

const which = () => S.displays.some((d) => d.id === ui.display) ? ui.display : null; // null = all displays
const targets = () => which() ? S.displays.filter((d) => d.id === which()) : S.displays;
const isOn = (i) => targets().length > 0 && targets().every((d) => d.item === i.id && !d.show);
const passing = (i) => S.displays.length < 2 && S.displays.some((d) => d.item === i.id && d.show); // only until the slideshow moves on
const showing = (i) => S.displays.some((d) => d.item === i.id);
const mainDisplay = () => S.displays.find((d) => d.main) || S.displays[0] || { width: 16, height: 9 };
const displayName = (id) => `Display ${S.displays.findIndex((d) => d.id === id) + 1}`;
const useLabel = (what = 'this wallpaper') => S.displays.length < 2 ? `Use ${what}` : which() ? `Use on ${displayName(which())}` : 'Use on all displays';

function apply(i) {
  flush(); // a face picked a moment ago arrives together with its picture
  if (S.items.includes(i)) send('apply', { id: i.id, display: which() });
}

// ---- the clock --------------------------------------------------------------------------------------------------

const look = (type) => S.clock.looks[type];
const faceOf = (id) => S.faces.find((f) => f.id === id);
const placeOf = (type, face = look(type).face) => look(type).placements[face] || faceOf(face).suggest;

// A preset is a corner or edge; as numbers, so sliders and custom placement can start from it.
const SPOTS = { TopLeft: [0, 0], Top: [50, 0], TopRight: [100, 0], Left: [0, 50], Center: [50, 50], Right: [100, 50], BottomLeft: [0, 100], Bottom: [50, 100], BottomRight: [100, 100] };
const spotOf = (p) => SPOTS[p.position] || [p.x, p.y];

function clockFor(type, { face = look(type).face, editable = false, big = false } = {}) {
  const p = placeOf(type, face);
  return { face: face.toLowerCase(), position: p.position.toLowerCase(), x: p.x / 100, y: p.y / 100, align: p.align.toLowerCase(), spacing: p.spacing / 100, scale: p.size,
    h24: S.clock.h24, seconds: S.clock.seconds, color: look(type).color, editable, ...(big && { position: 'center', align: 'center', scale: 200 }) };
}

/** @param always Draw the clock even while it is switched off, for choosing a face. */
const scene = (i, type, { always = false, ...over } = {}) => ({ pic: pictured(i) ? thumb(i, over.size) : null,
  cut: i.type === 'depth' && type === 'depth' && S.clock.depth ? thumb(i, over.size, true) : null, fit: i.fit,
  clock: S.clock.enabled || always ? clockFor(type, over) : null });

// Edits show at once and are sent on in small batches while a slider moves.
let queued = null, queueTimer = 0, editedAt = -1e9;
function flush() {
  clearTimeout(queueTimer);
  queueTimer = 0;
  if (queued) send(queued.cmd, queued.data);
  queued = null;
}
function queue(cmd, data) {
  if (queued && (queued.cmd !== cmd || queued.data.type !== data.type)) flush();
  queued = { cmd, data: { ...queued?.data, ...data } };
  queueTimer ||= setTimeout(flush, 50);
  editedAt = performance.now();
  draw();
}
const editShared = (patch) => { Object.assign(S.clock, patch); queue('clock', patch); };
const editSettings = (patch) => { Object.assign(S.settings, patch); queue('set', patch); };
const setFace = (type, face) => { flush(); look(type).face = face; queue('clock', { type, face }); flush(); tell(type); };
const setColor = (type, color) => { look(type).color = color; queue('clock', { type, color }); tell(type); };
function setPlace(type, patch) {
  const l = look(type);
  l.placements[l.face] = { ...placeOf(type), ...patch };
  queue('clock', { type, ...patch });
  tell(type);
}
/** Once per type: say that the change isn't just for this picture. */
function tell(type) {
  if (ui.told[type]) return;
  ui.told[type] = true;
  remember();
  toast({ title: `This clock is now on all your ${KIND[type]} wallpapers`, key: 'told' });
}
const moveClock = ({ x, y }) => { const type = panelType(); setPlace(type, { position: 'Custom', x: Math.round(x * 1000) / 10, y: Math.round(y * 1000) / 10 }); };

// ---- clock previews ---------------------------------------------------------------------------------------------
// Each one is a frame running the real clock on a real picture. Only those near the visible area exist.

const minis = new Set();
const watcher = (root) => new IntersectionObserver((entries) => {
  for (const e of entries) e.isIntersecting ? e.target.mini.mount() : e.target.mini.unmount();
}, { root, rootMargin: '300px' });
const inMain = watcher(main), inPanel = watcher($('side'));

/** @param data returns {pic, cut, fit, clock} for the frame. @param moved called with {x, y} after a drag. */
function mini(shot, data, { by = inMain, moved } = {}) {
  const me = {
    shot, moved, frame: null, ready: false, sent: '',
    mount() {
      if (me.frame) return;
      me.frame = h('iframe', { src: `tile.html?v=${S.fontVersion}`, title: 'Clock preview', tabIndex: -1, style: 'opacity:0' });
      me.ready = false;
      const poster = shot.querySelector(':scope > img, :scope > .blank');
      if (poster) poster.after(me.frame); else shot.prepend(me.frame);
    },
    unmount() { me.frame?.remove(); me.frame = null; },
    push() {
      if (!me.frame || !me.ready) return;
      const next = data();
      if (!next) return; // the panel is hidden
      const sig = JSON.stringify(next);
      if (sig === me.sent) return;
      me.sent = sig;
      me.frame.contentWindow.postMessage(next, location.origin);
    },
  };
  shot.mini = me;
  shot.classList.add('mini');
  minis.add(me);
  by ? by.observe(shot) : me.mount();
  return me;
}

function pushMinis() {
  for (const m of minis) {
    if (m.shot.isConnected) m.push();
    else { inMain.unobserve(m.shot); inPanel.unobserve(m.shot); m.unmount(); minis.delete(m); }
  }
}

addEventListener('message', (e) => {
  if (e.origin !== location.origin) return;
  for (const m of minis) {
    if (m.frame?.contentWindow !== e.source) continue;
    if (e.data.tile === 'ready') { m.ready = true; m.sent = ''; m.push(); }
    if (e.data.tile === 'drawn') m.frame.style.opacity = 1;
    if (e.data.moved) m.moved?.(e.data.moved);
    if (e.data.files) $('drop').hidden = false;
  }
});

// ---- selection --------------------------------------------------------------------------------------------------

const kept = new Set(); // wallpapers that changed type stay on the open page until you leave it
const isType = (type) => (i) => i.type === type || (kept.has(i.id) && ui.page === type);
const cuttable = (i) => i.id !== '_system' && (i.kind === 'video' || (i.kind === 'image' && !/\.gif$/i.test(i.entry))); // not GIFs, web wallpapers or websites
const uncut = (i) => cuttable(i) && i.type !== 'depth';
const makeable = (i) => uncut(i) || (kept.has(i.id) && i.type === 'depth');
const find = (i) => !ui.find || (i.name + ' ' + i.entry).toLowerCase().includes(ui.find.toLowerCase());
const sorted = (list) => ui.sort === 'name' ? [...list].sort((a, b) => a.name.localeCompare(b.name, undefined, { numeric: true })) : list;
const slot = () => ui.page === 'depth' && ui.tab === 'make' ? 'make' : ui.page === 'clock' ? clockType() : ui.page;
const choices = () => S.items.filter(slot() === 'make' ? makeable : ui.page === 'clock' ? (i) => i.type === clockType() : isType(ui.page));

function clockType() {
  if (!(ui.clockType in TYPES)) ui.clockType = S.backdrop.type;
  return ui.clockType;
}

/** What the panel is about. Something is always selected: the last choice here, else what is on the desktop, else the first. */
function current() {
  if (!(ui.page in TYPES) && ui.page !== 'clock') return null;
  const list = choices();
  return list.find((i) => i.id === ui.sel[slot()]) || list.find(showing) || sorted(list)[0] || (ui.page === 'clock' ? S.backdrop : null);
}
const panelType = () => ui.page === 'clock' ? clockType() : current()?.type || ui.page;
const pageHolds = (i) => ui.page in TYPES && ui.page === i.type && !(ui.page === 'depth' && ui.tab === 'make');

function select(i) {
  ui.sel[slot()] = i.id;
  if (ui.page in TYPES) ui.clockType = null; // the Clock page opens on whatever was looked at last
  ui.last = [i.type, i.id];
  remember();
  draw();
}

/** Opens a wallpaper's page with it selected and in view. */
function reveal(i) {
  if (i.type === 'depth') ui.tab = 'depth';
  ui.find = '';
  ui.sel[i.type] = i.id;
  if (!(ui.page === i.type && view?.tab === ui.tab)) go(i.type); else { const box = $('find'); if (box) box.value = ''; draw(); }
  main.querySelector('.card.sel')?.scrollIntoView({ block: 'center' });
}

// ---- wallpaper cards --------------------------------------------------------------------------------------------

const KINDS = { image: 'Picture', video: 'Video', web: 'Web wallpaper', url: 'Website' };
const address = (i) => i.entry.replace(/^https?:\/\/|\/$/g, '');

function still(i) {
  const blank = () => h('.blank', null, ic(i.kind === 'url' ? 'web' : i.kind === 'web' ? 'code' : i.kind === 'video' ? 'live' : 'picture'), i.kind === 'url' ? address(i) : KINDS[i.kind]);
  if (!pictured(i)) return blank();
  const img = h('img', { src: thumb(i), alt: '', loading: 'lazy', draggable: false });
  // Explorer has no picture for some videos; a paused frame of the video itself does instead.
  const frame = () => h('video', { src: i.file + '#t=1', muted: true, preload: 'metadata', onerror: (e) => e.target.replaceWith(blank()) });
  img.addEventListener('error', () => img.replaceWith(i.kind === 'video' ? frame() : blank()));
  return img;
}

/** Plays a live wallpaper inside its card. Web wallpapers run sandboxed; websites are never contacted from here. */
function motion(i) {
  if (i.kind === 'video') return h('video', { src: i.file, muted: true, loop: true, autoplay: true, playsInline: true });
  if (i.kind === 'web') return h('iframe', { sandbox: 'allow-scripts', src: i.file, title: i.name, tabIndex: -1 });
  return i.kind === 'image' ? h('img', { src: i.file, alt: '' }) : null;
}
const stopMotion = (el) => { if (el?.tagName === 'VIDEO') { el.removeAttribute('src'); el.load(); } el?.remove(); };

function card(first, { make = false } = {}) {
  let i = first, playing = null, timer = 0;
  const toMake = make && uncut(i);
  const hit = h('button.hit', { type: 'button', tabIndex: -1, onclick: () => select(i), ondblclick: () => apply(i), onkeydown: (e) => {
    if (e.key === 'Enter') { e.preventDefault(); if (!e.repeat) apply(i); }
    if (e.key === 'Delete') removeItem(i);
  } });
  const name = h('h3'), about = h('p'), tags = h('span');
  const use = h('button.btn.go.use', { type: 'button', tabIndex: -1, onclick: () => { select(i); toMake ? cut([i], S.quickFirst) : apply(i); } }, toMake ? 'Make depth' : 'Use');
  const shot = h('.shot', null, still(i), hit, tags, use);
  const el = h('article.card', null, shot, h('.cap', null, name, about));
  if (i.type === 'depth') mini(shot, () => scene(i, 'depth'));
  if ((i.type === 'live' || i.kind === 'video') && i.kind !== 'url') { // a video with depth still plays when pointed at
    el.addEventListener('pointerenter', () => { timer = setTimeout(() => { if (shot.isConnected) hit.before(playing = motion(i)); }, 200); });
    el.addEventListener('pointerleave', () => { clearTimeout(timer); stopMotion(playing); playing = null; });
  }
  return {
    el,
    update(next) {
      i = next;
      const now = showing(i), busy = S.job?.id === i.id, sel = current()?.id === i.id;
      name.textContent = i.name; name.title = i.name;
      hit.ariaLabel = i.name;
      hit.ariaPressed = String(sel);
      hit.tabIndex = sel ? 0 : -1; // Tab reaches the grid once; arrows move within it
      use.title = toMake ? `Uses ${S.quickFirst ? 'Quick' : 'Refined'}. Change that above.` : useLabel();
      use.disabled = toMake && !!S.job;
      about.textContent = busy ? 'Making the cut-out…' : make ? (i.type === 'depth' ? 'Now a Depth wallpaper' : i.cut === '' ? 'No clear subject found last time' : i.kind === 'video' ? 'Video' : '')
        : i.type === 'live' && i.kind !== 'video' ? KINDS[i.kind === 'image' ? 'image' : i.kind].replace('Picture', 'Animated picture') : '';
      about.hidden = !about.textContent;
      el.classList.toggle('sel', sel);
      const moving = i.kind === 'video' && i.type === 'depth';
      redraw(tags, [now, moving], () => [now && h('span.tag.now', null, 'On desktop'), moving && h('span.tag.moves', { title: 'A video: the subject keeps moving in front of the clock' }, ic('live'), 'Live')]);
      if (busy !== el.classList.contains('busy')) {
        el.classList.toggle('busy', busy);
        busy ? shot.append(h('.spin')) : shot.querySelector(':scope > .spin')?.remove();
      }
    },
  };
}
const cardKey = (i) => i.id + i.type; // a still that becomes depth needs a different kind of card

/** Arrow keys move along and between rows of the grid that has focus. */
function arrows(e) {
  const step = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: 0, ArrowDown: 0 }[e.key], hit = e.target.closest?.('.hit');
  if (step === undefined || !hit) return;
  const hits = [...hit.closest('.grid').querySelectorAll('.hit')], at = hits.indexOf(hit);
  const top = (x) => x.getBoundingClientRect().top, columns = hits.filter((x) => Math.abs(top(x) - top(hits[0])) < 4).length;
  const to = hits[at + (step || (e.key === 'ArrowUp' ? -columns : columns))];
  e.preventDefault();
  if (!to) return;
  to.focus({ preventScroll: true });
  to.closest('.card').scrollIntoView({ block: 'nearest' });
  if (hit.closest('.picks, .browse')) to.click(); // not in the slideshow editor, where a click adds or removes
}

/** Tab must be able to reach a grid even when its selected card is filtered out. */
function reachable(cards) {
  const hits = [...cards.querySelectorAll('.hit')];
  if (hits.length && !hits.some((x) => x.tabIndex === 0)) hits[0].tabIndex = 0;
}

async function removeItem(i) {
  if (await ask({ title: `Remove "${i.name}"?`, ok: 'Remove', text: i.source
    ? 'It came from the auto-import folder, so it will come back unless you delete the file there too.'
    : 'The copy in your library is deleted. Your original file is not touched.' })) send('remove', { id: i.id });
}

// ---- cut-outs ---------------------------------------------------------------------------------------------------

const CUTS = {
  quick: { name: 'Quick', icon: 'flash', time: '3 to 5 seconds', videoTime: '10 to 25 seconds', about: 'Best for one clear person or object on a plain background. Leaves the picture alone if it can\'t do it cleanly.' },
  refined: { name: 'Refined', icon: 'star', time: '15 to 45 seconds', videoTime: '1 to 4 minutes', about: 'Cleaner edges and handles busy pictures. Uses about 5 GB of memory while it works.' },
};
const method = (quick) => CUTS[quick ? 'quick' : 'refined'];
const isVideo = (i) => i?.kind === 'video';

/**
 * What to tell about one wallpaper's attempt; the panel and the toast share it.
 * @param video It is a video, which gets one cut-out for its whole loop.
 */
function outcome(code, detail, quick, has, video = false) {
  const same = has ? 'Your current cut-out is unchanged.' : 'Nothing was changed.';
  const again = ['Try again', (i) => cut([i], quick)], refined = ['Try Refined', (i) => cut([i], false)], own = ['Use my own PNG', (i) => send('ownCut', { id: i.id })];
  if (video) return {
    made: { kind: 'success', title: 'Ready as a Depth wallpaper' },
    declined: { kind: 'notice', title: 'Quick couldn\'t cut this video out cleanly', detail: `It couldn't tell the subject from the background. ${same}`, act: refined },
    none: { kind: 'notice', title: 'No clear person or object found', detail: `${same} Depth needs a subject that stands out from what is behind it.` },
    moving: { kind: 'notice', title: 'The subject moves too much for depth', detail: `One cut-out has to fit the whole video, so the subject must stay roughly in place and the scene must not change. ${same}`, act: quick ? refined : null },
    video: { kind: 'error', title: 'This video couldn\'t be read', detail: `Its frames couldn't be looked at. ${same} If it doesn't play as a wallpaper either, convert it to MP4 (H.264) and add it again.`, act: again },
    stopped: { kind: 'info', title: 'Cut-out stopped', detail: same },
    missing: { kind: 'error', title: 'The video\'s file is missing', detail: 'Remove it from your library and add it again.' },
    unreadable: { kind: 'error', title: 'This video couldn\'t be read', detail: `Its frames couldn't be looked at. ${same}`, act: again },
  }[code] || outcome(code, detail, quick, has);
  return {
    made: { kind: 'success', title: 'Ready as a Depth wallpaper' },
    declined: { kind: 'notice', title: 'Quick couldn\'t cut this one out cleanly', detail: `It couldn't tell the subject from the background. ${same}`, act: refined },
    none: { kind: 'notice', title: 'No clear person or object found', detail: `${same} You can use your own cut-out instead.`, act: own },
    stopped: { kind: 'info', title: 'Cut-out stopped', detail: same },
    memory: { kind: 'error', title: 'Not enough free memory', detail: `${quick ? 'The cut-out' : 'Refined'} needs ${quick ? 'more memory than is free' : 'about 5 GB'}${detail && !quick ? `, and ${detail} GB is free` : ''}. Close some apps and try again.`, act: again },
    unreadable: { kind: 'error', title: 'This picture can\'t be cut out', detail: 'The file is damaged, or its type isn\'t supported for cut-outs. Save it as JPG or PNG and add it again.' },
    missing: { kind: 'error', title: 'The picture\'s file is missing', detail: 'Remove it from your library and add it again.' },
    blocked: { kind: 'error', title: 'The cut-out wasn\'t allowed to start', detail: 'Windows or your security software stopped it. If it keeps happening, ask your IT team.' },
    download: { kind: 'error', title: 'Refined couldn\'t be downloaded', detail: 'Check your internet connection and try again. Quick works without it.', act: again },
    disk: { kind: 'error', title: 'The disk is full', detail: 'Free up some space and try again.', act: again },
    failed: { kind: 'error', title: 'The cut-out couldn\'t be made', detail: `Something went wrong. ${same}`, act: again },
  }[code];
}

function cutToast({ quick, ended, results }) {
  const key = 'cut';
  if (ended === 'busy') return toast({ kind: 'notice', title: 'A cut-out is already being made', detail: 'Wait for it to finish, or stop it first.', key });
  if (!results.length) { // only the download
    if (!ended) return toast({ kind: 'success', title: 'Refined is ready', detail: 'You can use it on any picture now.', key });
    const o = outcome(ended, null, quick, false);
    return toast({ ...o, detail: ended === 'stopped' ? 'You can download Refined again any time.' : o.detail, title: ended === 'stopped' ? 'Download stopped' : o.title, actions: ended === 'stopped' ? [] : [['Try again', () => send('getModel')]], key });
  }
  if (results.length === 1) {
    const [{ id, code, detail }] = results, i = item(id), o = i && outcome(code, detail, quick, i.type === 'depth', isVideo(i));
    if (!o) return;
    const named = o.detail && !isHere(id) ? `"${i.name}": ${o.detail}` : o.detail;
    return toast({ kind: o.kind, title: o.title, detail: code === 'made' ? i.name : named, key, actions: [...(o.act ? [[o.act[0], () => o.act[1](i)]] : []), ...showIt(id),
      ...(code === 'failed' ? [['Open the log', () => send('openLog')]] : [])] });
  }
  const of = (code) => results.filter((x) => x.code === code), made = of('made').length, rough = of('declined'), none = of('none').length, moving = of('moving').length;
  const bad = results.filter((x) => outcome(x.code, null, quick, false, isVideo(item(x.id)))?.kind === 'error'), videos = results.some((x) => isVideo(item(x.id))), things = videos ? 'wallpapers' : 'pictures';
  const why = ended && ended !== 'stopped' ? outcome(ended, results.find((x) => x.code === ended)?.detail, quick, false) : null;
  toast({
    key, kind: why ? 'error' : made === results.length ? 'success' : made || ended === 'stopped' ? 'info' : 'notice',
    title: why ? why.title : `${ended === 'stopped' ? 'Stopped. ' : ''}${made} of ${results.length} ${things} are ready as Depth wallpapers`,
    detail: [why && `${made} of ${results.length} ${things} are ready. ${why.detail}`, rough.length && `Quick couldn't cut ${rough.length} out cleanly.`, none && `${none} had no clear person or object.`, moving && `In ${moving}, the subject moves too much.`,
      !why && bad.length && `${bad.length} couldn't be read or made.`].filter(Boolean).join(' '),
    actions: rough.length && !why ? [[`Try Refined for ${rough.length}`, () => cut(rough.map((x) => item(x.id)).filter(Boolean), false)]] : [],
  });
}

async function cut(items, quick) {
  if (S.job) return cutToast({ ended: 'busy', results: [] });
  if (!items.length) return;
  if (!quick && !S.model.ready && !await ask({ title: 'Download Refined?', ok: 'Download',
    text: `It's a one-time download of ${S.model.megabytes} MB from huggingface.co. Your pictures and videos stay on this PC.` })) return;
  send('cut', { ids: items.map((i) => i.id), quick });
}
const jobText = () => {
  const j = S.job, seconds = Math.max(0, Math.round((Date.now() - j.started) / 1000));
  if (j.download !== null) return `Downloading Refined, once only: ${j.download}%`;
  if (j.stage === 'frames') return `Reading the video: frame ${Math.min(j.step + 1, j.of)} of ${j.of}.`;
  if (j.stage === 'cut') { // a video: Refined looks at two frames, and at up to five when those differ
    const frame = j.step ? `, frame ${j.step} of ${j.of > 2 ? j.of : 'at least 2'}` : '';
    return j.quick ? 'Quick, comparing the frames. A few seconds.' : `Refined${frame}, ${seconds} s so far. Each frame takes 15 to 45.`;
  }
  return j.quick ? 'Quick, 3 to 5 seconds.' : `Refined, ${seconds} s so far. Usually 15 to 45.`;
};
const preferCut = () => h('.seg', { role: 'group', ariaLabel: 'One-click cut-outs use' }, [true, false].map((quick) =>
  h('button', { type: 'button', ariaPressed: String(S.quickFirst === quick), onclick: () => { S.quickFirst = quick; send('set', { quickFirst: quick }); draw(); } }, method(quick).name)));

// ---- the panel --------------------------------------------------------------------------------------------------
// Built once and updated in place, so dragging, focus and open sections survive every change.

const INKS = [['#FFFFFF', 'White'], ['#F4E3C1', 'Cream'], ['#FFC83D', 'Gold'], ['#FF4B3E', 'Red'], ['#39D7FF', 'Cyan'], ['#FF5AC8', 'Pink'], ['#111111', 'Black']];
const DEPTH_SIX = ['Tall', 'Glass', 'Split', 'Poster', 'Wide', 'Halo'];
const words = (name) => name.replace(/(?!^)[A-Z]/g, (c) => ' ' + c.toLowerCase());

const drawPanel = (() => {
  const updates = [];
  let i = null, type = 'wallpapers', onClock = false;
  const on = (run) => { updates.push(run); };

  const slider = (label, id, min, max, get, text, set) => {
    const box = h('input', { type: 'range', min, max, id, ariaLabel: label, oninput: () => set(+box.value) }), out = h('output');
    on(() => { const v = Math.round(get()); if (+box.value !== v) box.value = v; out.textContent = text(v); });
    return h('.slide', null, h('span', null, label), out, box);
  };
  const section = (key, title, ...kids) => {
    const box = h('details.more', { ontoggle: () => { if (ui.open[key()] !== box.open) { ui.open[key()] = box.open; remember(); } } }, h('summary', null, title), h('.in', null, kids));
    on(() => { if (box.open !== !!ui.open[key()]) box.open = !!ui.open[key()]; });
    return box;
  };

  // Part A: the preview and Use. Stays put while the rest scrolls.
  const site = h('span.tag.site');
  const shot = h('.shot', null, site, h('button.btn.enlarge', { type: 'button', title: 'Enlarge', ariaLabel: 'Enlarge the preview', onclick: () => enlarge() }, ic('full')));
  mini(shot, () => i && scene(i, type, { editable: true }), { by: inPanel, moved: moveClock });
  const name = h('h2.name'), status = h('p.status');
  const use = btn('', () => apply(i), '.go.wide', 'check');
  on(() => {
    site.hidden = pictured(i); site.textContent = i.kind === 'url' ? address(i) : 'Web wallpaper';
    name.textContent = i.id === '_system' ? 'Your normal Windows wallpaper' : i.name; name.title = i.name;
    const own = S.items.includes(i), used = isOn(i), d = targets().find((x) => (item(x.item) || S.backdrop).type === type);
    status.textContent = !own ? `No ${KIND[type]} wallpapers yet, so this shows your desktop picture.`
      : showing(i) ? (!S.clock.enabled ? 'On your desktop. The clock is off.' : 'On your desktop. Clock changes show there straight away.')
      : i.kind === 'url' ? 'The website opens only when you use it.'
      : d && S.clock.enabled ? `Preview. Clock changes also show on your desktop, which has a ${KIND[type]} wallpaper on it.` : 'Preview. Not on your desktop yet.';
    use.hidden = !own; use.disabled = used;
    use.firstChild.hidden = !used;
    use.lastChild.textContent = used ? 'On your desktop' : passing(i) ? 'Keep this wallpaper' : useLabel();
  });

  // Part B: the clock for this type.
  const title = h('h2'), all = h('button.link', { type: 'button', onclick: () => { ui.clockType = type; ui.sel[type] = i.id; go('clock'); } }, 'All faces');
  const tiles = h('.six.grid.picks', { onkeydown: arrows });
  const tile = (face) => {
    const hit = h('button.hit', { type: 'button', title: face.name, ariaLabel: face.name, onclick: () => setFace(type, face.id) });
    const box = h('.shot', null, hit), el = h('.card', null, box);
    // Everyday faces are tiny at this size, so they are drawn larger and centred here; nowhere else is off scale.
    mini(box, () => i && scene(i, type, { face: face.id, big: !face.deep, always: true }), { by: inPanel });
    return { el, update() { const used = look(type).face === face.id; el.classList.toggle('on', used); hit.ariaPressed = String(used); hit.tabIndex = used ? 0 : -1; } };
  };
  on(() => {
    title.textContent = `Clock for ${TYPES[type]}`;
    all.hidden = tiles.hidden = onClock;
    const six = S.faces.filter((f) => type === 'depth' ? DEPTH_SIX.includes(f.id) : !f.deep);
    if (!six.some((f) => f.id === look(type).face)) six[5] = faceOf(look(type).face);
    if (!onClock) sync(tiles, six, tile);
  });

  const place = () => placeOf(type);
  const spots = h('.spots', { role: 'group', ariaLabel: 'Position' }, Object.keys(SPOTS).map((p) => h('button', { type: 'button', title: words(p), ariaLabel: words(p), onclick: () => setPlace(type, { position: p }) })));
  on(() => Object.keys(SPOTS).forEach((p, n) => { spots.children[n].ariaPressed = String(place().position === p); }));

  const custom = h('input', { type: 'color', id: 'clock-color', ariaLabel: 'Any color', oninput: () => setColor(type, custom.value.toUpperCase()) });
  const mix = h('label', { title: 'Any color' }, custom);
  const inks = h('.inks', { role: 'group', ariaLabel: 'Color' }, INKS.map(([value, label]) => h('button', { type: 'button', title: label, ariaLabel: label, style: `background:${value}`, onclick: () => setColor(type, value) })), mix);
  on(() => {
    const color = look(type).color;
    INKS.forEach(([value], n) => { inks.children[n].ariaPressed = String(color === value); });
    mix.setAttribute('aria-pressed', !INKS.some(([value]) => value === color));
    if (document.activeElement !== custom) custom.value = color;
  });

  const behind = h('input', { type: 'checkbox', id: 'clock-depth', onchange: () => editShared({ depth: behind.checked }) });
  const behindRow = h('label.switch', null, h('span', null, 'Behind the subject'), behind);
  on(() => { behind.checked = S.clock.depth; behindRow.hidden = type !== 'depth'; });

  const align = h('select', { id: 'clock-align', onchange: () => setPlace(type, { align: align.value }) }, ['Auto', 'Left', 'Center', 'Right'].map((a) => h('option', { value: a }, a)));
  on(() => { align.value = place().align; });
  const fine = section(() => onClock ? 'clockFine' : 'fine', 'Fine-tune',
    slider('Letter spacing', 'clock-spacing', -20, 100, () => place().spacing, (v) => v === 0 ? 'Normal' : (v > 0 ? '+' : '') + v, (v) => setPlace(type, { spacing: v })),
    h('label.field', null, 'Line up text', align),
    slider('Across', 'clock-x', 0, 100, () => spotOf(place())[0], (v) => v + '%', (v) => setPlace(type, { position: 'Custom', x: v, y: spotOf(place())[1] })),
    slider('Down', 'clock-y', 0, 100, () => spotOf(place())[1], (v) => v + '%', (v) => setPlace(type, { position: 'Custom', x: spotOf(place())[0], y: v })));

  const tools = h('.stack', null, tiles,
    h('.where', null, spots, slider('Size', 'clock-size', 50, 160, () => place().size, (v) => v + '%', (v) => setPlace(type, { size: v }))), inks, behindRow, fine);
  const off = h('.stack', null, h('p.dim', null, 'The clock is off.'), btn('Turn on the clock', () => editShared({ enabled: true }), '.go', 'clock'));
  on(() => { tools.hidden = !S.clock.enabled; off.hidden = S.clock.enabled; });

  // Part B: cut-out, for pictures only.
  const cuts = h('section.block'), running = h('p.dim');
  const cutButton = (kind, again) => h('button.btn.two', { type: 'button', disabled: !!S.job, title: CUTS[kind].about, onclick: () => cut([i], kind === 'quick') }, ic(CUTS[kind].icon), h('span', null, CUTS[kind].name + (again ? ' again' : ''), h('small', null, isVideo(i) ? CUTS[kind].videoTime : CUTS[kind].time)));
  on(() => {
    const mine = S.job && (S.job.id === i.id || S.job.download !== null), has = i.type === 'depth', video = isVideo(i), code = i.result?.code, told = code && outcome(code, i.result.detail, false, has, video);
    cuts.hidden = onClock || !cuttable(i);
    if (cuts.hidden) return;
    if (S.job) running.textContent = mine ? jobText() : `Busy with "${item(S.job.id)?.name || 'another picture'}".`;
    redraw(cuts, [i.id, has, i.cut, i.cutBy, i.canRestore, i.result, S.job && [S.job.id, mine]], () => [
      h('.row.apart', null, h('h2', null, has ? 'Cut-out' : 'Make it a Depth wallpaper'), has && i.cutBy && h('span.dim', null, `Made: ${CUTS[i.cutBy]?.name || 'your own PNG'}`)),
      video && !has && !S.job && !told && h('p.dim', null, 'The clock goes behind the subject while the video keeps playing. It works when the subject stays roughly in place.'),
      S.job ? h('.working', null, h('.spin'), running, btn('Stop', () => send('stopCut')))
        : code === 'made' ? h('p.dim', null, has && i.canRestore ? 'New cut-out in place. ' : video ? 'Now a Depth wallpaper that still plays. It uses your Depth clock.' : 'Now a Depth wallpaper, so it uses your Depth clock.', has && i.canRestore && h('button.link', { type: 'button', onclick: () => send('restoreCut', { id: i.id, cut: i.cut }) }, 'Put the old one back'))
        : told && h('.told.' + told.kind, null, h('b', null, told.title), h('p', null, told.detail)),
      h('.pair', null, cutButton('quick', has), cutButton('refined', has)),
      h('.row.apart', null, video ? h('span') : h('button.link.quiet', { type: 'button', disabled: !!S.job, onclick: () => send('ownCut', { id: i.id }) }, 'Use my own PNG'),
        has && h('button.link.quiet', { type: 'button', disabled: !!S.job, onclick: () => send('removeCut', { id: i.id }) }, 'Remove depth')),
    ]);
  });

  // Part B: everything about the file.
  const label = h('input', { type: 'text', id: 'item-name', spellcheck: false, onchange: () => label.value.trim() ? send('rename', { id: label.of, name: label.value }) : (label.value = i.name), onkeydown: (e) => { if (e.key === 'Enter') label.blur(); } });
  const fit = h('select', { id: 'item-fit', onchange: () => send('fit', { id: i.id, fit: fit.value }) }, [['Cover', 'Fill'], ['Contain', 'Fit inside'], ['Stretch', 'Stretch'], ['Center', 'Center']].map(([v, l]) => h('option', { value: v }, l)));
  const fitRow = h('label.field', null, 'Fit to screen', fit), shows = h('div'), facts = h('div');
  const details = section(() => 'details', 'Wallpaper details', h('label.field', null, 'Name', label), fitRow, shows, facts);
  on(() => {
    details.hidden = onClock || i.id === '_system';
    if (label.of !== i.id || document.activeElement !== label) { label.of = i.id; label.value = i.name; }
    fit.value = i.fit; fitRow.hidden = !pictured(i);
    redraw(shows, [i.id, i.source, S.shows.map((s) => [s.id, s.name, s.picked.includes(i.id), s.folder])], () => S.shows.length > 0 && [h('h3', null, 'In slideshows'), h('.checks', null, S.shows.map((s) => {
      const locked = s.folder && !!i.source;
      return h('label', { title: locked ? 'Included through the auto-import folder' : '' }, h('input', { type: 'checkbox', id: 'in-' + s.id, checked: locked || s.picked.includes(i.id), disabled: locked, onchange: (e) => send('showMember', { id: s.id, item: i.id, on: e.target.checked }) }), s.name);
    }))]);
    redraw(facts, [i.id, i.entry, i.added], () => h('.stack', null,
      h('dl.facts', null, h('dt', null, 'Added'), h('dd', null, new Date(i.added).toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' })),
        h('dt', null, i.kind === 'url' ? 'Address' : 'File'), h('dd', { title: i.entry }, i.entry)),
      h('.pair', null, i.kind !== 'url' && btn('Show the file', () => send('reveal', { id: i.id })), btn('Remove', () => removeItem(i), '.bad', null, { title: 'Remove from library' }))));
  });

  const body = h('.rest', null, h('section.stack', null, h('.row.apart', null, title, all), tools, off), cuts, details);
  $('side').append(h('.fixed', null, shot, name, status, use), body);

  function enlarge() {
    const big = h('.shot'), d = mainDisplay();
    const dialog = h('dialog.full', { onclose: () => dialog.remove(), style: `--ratio-n:${d.width / d.height}` }, big,
      h('.row', null, S.items.includes(i) && !isOn(i) && btn(useLabel(), () => { apply(i); dialog.close(); }, '.go'), btn('Close', () => dialog.close(), '', 'close')));
    document.body.append(dialog);
    dialog.showModal();
    mini(big, () => scene(i, type, { editable: true, size: 1600, always: true }), { by: null, moved: moveClock });
  }

  let last = null;
  return () => {
    i = current(); onClock = ui.page === 'clock';
    $('side').hidden = !i;
    if (!i) return;
    type = panelType();
    updates.forEach((run) => run());
    if (last !== ui.page + i.id) { last = ui.page + i.id; body.scrollTop = 0; }
  };
})();

// ---- library pages ----------------------------------------------------------------------------------------------
// Each page builds its frame once and returns {el, update}; update runs after every state change.

const searchBox = () => {
  const box = h('input', { id: 'find', type: 'text', placeholder: 'Search', value: ui.find || '', spellcheck: false, ariaLabel: 'Search', oninput: () => { ui.find = box.value; draw(); } });
  return h('label.search', null, ic('search'), box);
};
const sortBox = () => {
  const box = h('select', { id: 'sort', ariaLabel: 'Sort', onchange: () => { ui.sort = box.value; remember(); draw(); } }, h('option', { value: 'new' }, 'Newest first'), h('option', { value: 'name' }, 'By name'));
  box.value = ui.sort;
  return box;
};
const head = (title, ...tools) => h('header.head', null, h('h1', null, title), h('.row', null, tools));
const empty = (icon, title, text, ...actions) => h('.empty', null, ic(icon), h('h2', null, title), h('p', null, text), h('.row', null, actions));
const noMatch = () => h('.empty', null, ic('search'), h('p', null, `Nothing here matches "${ui.find}".`));
const grid = (kind = '', picks = false) => h('.grid' + kind + (picks ? '.picks' : ''), { onkeydown: arrows });

async function addSite() {
  const url = await ask({ title: 'Add a website', text: 'Web address to show as your wallpaper:', value: 'https://', type: 'url', ok: 'Add' });
  if (url) send('addUrl', { url });
}

function libraryPage(type, header, blank) {
  const cards = grid('.browse'), none = h('div');
  return {
    el: [header, cards, none],
    update() {
      const list = sorted(S.items.filter(isType(type)).filter(find));
      sync(cards, list, card, cardKey);
      reachable(cards);
      redraw(none, [list.length > 0, ui.find], () => list.length ? null : ui.find ? noMatch() : blank());
    },
  };
}

function depthPage() {
  const tabs = h('.seg', { role: 'group', ariaLabel: 'Depth' });
  const tab = (key) => { ui.tab = key; ui.find = ''; kept.clear(); remember(); go('depth'); };
  const top = [head('Depth', searchBox(), sortBox()), h('.tabs', null, tabs)];
  const drawTabs = () => {
    const tabList = [['depth', 'Depth wallpapers', S.items.filter((i) => i.type === 'depth').length], ['make', 'Make from a picture or video', S.items.filter(uncut).length]];
    redraw(tabs, [ui.tab, tabList], () => tabList.map(([key, label, n]) => h('button', { type: 'button', ariaPressed: String(ui.tab === key), onclick: () => tab(key) }, label, h('small', null, n))));
  };

  if (ui.tab !== 'make') {
    const page = libraryPage('depth', null, () => empty('depth', 'No Depth wallpapers yet', 'Here the clock stands behind the person or object in the picture. Pick one of your pictures or videos to make the first.', btn('Make from a picture or video', () => tab('make'), '.go', 'depth')));
    return { tab: 'depth', el: [...top, page.el[1], page.el[2]], update() { drawTabs(); page.update(); } };
  }

  const bar = h('.tools'), cards = grid('.browse'), none = h('div');
  return {
    tab: 'make',
    el: [...top, bar, cards, none],
    update() {
      drawTabs();
      // The one-click run is for pictures; a video takes longer, so each is started by hand.
      const all = S.items.filter(makeable), todo = all.filter((i) => i.type === 'wallpapers' && i.cut === null), list = sorted(all.filter(find));
      redraw(bar, [S.quickFirst, todo.length, !!S.job], () => [h('label', null, 'Use', preferCut()), h('span.dim.grow', null, method(S.quickFirst).about),
        todo.length > 0 && btn(`Make depth for ${plural(todo.length, 'new picture')}`, () => cut(todo, S.quickFirst), '', method(S.quickFirst).icon, { disabled: !!S.job })]);
      sync(cards, list, (i) => card(i, { make: true }), cardKey);
      reachable(cards);
      redraw(none, [list.length > 0, ui.find], () => list.length ? null : ui.find ? noMatch() : empty('picture', 'Nothing left to turn into depth', 'Add more pictures or videos and they show up here.', btn('Add pictures or videos', () => send('addFiles'), '.go', 'add')));
    },
  };
}

// ---- the Clock page ---------------------------------------------------------------------------------------------

function clockPage() {
  const toggle = (label, key) => {
    const box = h('input', { type: 'checkbox', id: 'clock-' + key, onchange: () => editShared({ [key]: box.checked }) });
    const el = h('label.switch', null, h('span', null, label), box);
    el.update = () => { box.checked = S.clock[key]; };
    return el;
  };
  const shared = [toggle('Show the clock', 'enabled'), toggle('24-hour', 'h24'), toggle('Seconds', 'seconds'), toggle('Main display only', 'mainOnly')];
  const tabs = h('.seg', { role: 'group', ariaLabel: 'Type of wallpaper' }), pics = h('.pics', { role: 'group', ariaLabel: 'Preview on' });
  const groups = [true, false].map((deep) => ({ deep, title: h('h2'), cards: grid('.faces', true) }));
  const sections = groups.map((g) => h('section', null, g.title, g.cards));

  const sample = (face) => {
    const pick = () => setFace(clockType(), face.id);
    const both = () => { pick(); apply(current()); };
    const hit = h('button.hit', { type: 'button', title: face.about, onclick: pick, ondblclick: both, onkeydown: (e) => { if (e.key === 'Enter') { e.preventDefault(); if (!e.repeat) both(); } } });
    const tag = h('span'), note = h('p'), use = h('button.btn.go.use', { type: 'button', tabIndex: -1, title: 'Use this clock and picture', onclick: both }, 'Use');
    const shot = h('.shot', null, hit, tag, use), el = h('article.card', null, shot, h('.cap', null, h('h3', null, face.name), note));
    mini(shot, () => current() && scene(current(), clockType(), { face: face.id, always: true }));
    return { el, update() {
      const used = look(clockType()).face === face.id, font = S.fonts.find((f) => f.usedBy === face.name && !f.file && !f.installed);
      el.classList.toggle('on', used);
      hit.ariaPressed = String(used); hit.ariaLabel = face.name; hit.tabIndex = used ? 0 : -1;
      use.hidden = !S.items.includes(current());
      redraw(tag, [used], () => used && h('span.tag.now', null, 'In use'));
      redraw(note, [font?.name], () => font && h('button.link.quiet', { type: 'button', onclick: () => go('settings') }, `Looks best with the ${font.name} font`));
    } };
  };

  return {
    el: [head('Clock'), h('.tools', null, h('span.dim', null, 'Same on every wallpaper'), shared), h('.pickrow', null, tabs, pics), sections],
    update() {
      const type = clockType(), list = S.items.filter((i) => i.type === type);
      shared.forEach((t) => t.update());
      shared[3].hidden = S.displays.length < 2;
      redraw(tabs, [type, Object.keys(TYPES).map((t) => look(t).face)], () => Object.entries(TYPES).map(([t, label]) =>
        h('button', { type: 'button', ariaPressed: String(t === type), onclick: () => { ui.clockType = t; remember(); pics.scrollLeft = 0; draw(); } }, label, h('small', null, faceOf(look(t).face).name))));
      sync(pics, [...list.filter(showing), ...list.filter((i) => !showing(i))], (first) => {
        let i = first;
        const tag = h('span', null, 'On desktop');
        const pic = h('button.pic', { type: 'button', onclick: () => select(i), ondblclick: () => apply(i) }, tag);
        const use = h('button.btn.go.use', { type: 'button', tabIndex: -1, onclick: () => { select(i); apply(i); } }, 'Use');
        if (!pictured(i)) pic.prepend(ic(i.kind === 'url' ? 'web' : 'code'));
        return { el: h('.card', null, pic, use), update(next) { i = next; pic.title = i.name; pic.ariaLabel = i.name; pic.ariaPressed = String(current().id === i.id); use.title = useLabel(); use.hidden = isOn(i); tag.hidden = !showing(i); backImage(pic, i); } };
      });
      pics.hidden = !list.length;
      const deepFirst = type === 'depth';
      if ((sections[0].style.order === '0') !== deepFirst || !sections[0].style.order) { sections[0].style.order = deepFirst ? 0 : 1; sections[1].style.order = deepFirst ? 1 : 0; }
      for (const g of groups) {
        g.title.textContent = g.deep ? 'Made for depth' : 'Everyday';
        sync(g.cards, S.faces.filter((f) => f.deep === g.deep), sample);
      }
    },
  };
}

// ---- slideshows -------------------------------------------------------------------------------------------------

const EVERY = [[5, '5 minutes'], [10, '10 minutes'], [15, '15 minutes'], [30, '30 minutes'], [60, '1 hour'], [1440, '1 day']];
const closest = (m) => EVERY.reduce((a, b) => Math.abs(b[0] - m) < Math.abs(a[0] - m) ? b : a);
const nextIn = (show) => {
  const minutes = (show.nextAt - Date.now()) / 60000;
  return S.settings.paused ? 'Won\'t change while paused' : 'Changes ' + (minutes <= 0 ? 'any moment' : minutes < 1 ? 'in under a minute' : minutes < 60 ? `in ${Math.floor(minutes)} min` : `in ${Math.floor(minutes / 60)} h ${Math.floor(minutes % 60)} min`);
};
const showOn = (s) => targets().length > 0 && targets().every((d) => d.show === s.id);
const applyShow = (s) => { flush(); send('showApply', { id: s.id, display: which() }); };
async function newShow() {
  const name = await ask({ title: 'New slideshow', value: `Slideshow ${S.shows.length + 1}`, ok: 'Create' });
  if (name) send('showNew', { name });
}
const openShow = (id) => { ui.show = id; go('shows'); };

function showsPage() {
  if (S.shows.some((s) => s.id === ui.show)) return showEditor(ui.show);
  ui.show = null;
  const cards = h('.grid.big'), none = h('div');
  return {
    el: [head('Slideshows', btn('New slideshow', newShow, '.go', 'add')), cards, none],
    update() {
      sync(cards, S.shows, (first) => {
        let s = first;
        const art = h('.mosaic'), tag = h('span'), name = h('h3'), about = h('p');
        const use = h('button.btn.go.use', { type: 'button', onclick: () => applyShow(s) }, 'Use');
        const el = h('article.card', null, h('.shot', null, art, h('button.hit', { type: 'button', onclick: () => openShow(s.id) }), tag, use), h('.cap', null, name, about));
        return { el, update(next) {
          s = next;
          const cover = s.members.map(item).filter((i) => i && pictured(i)).slice(0, 3);
          redraw(art, cover.map((i) => i.id), () => [0, 1, 2].map((n) => h('i', { style: cover[n] ? `background-image:url("${thumb(cover[n])}")` : '' })));
          redraw(tag, [s.active], () => s.active && h('span.tag.now', null, 'On desktop'));
          el.querySelector('.hit').ariaLabel = `Edit ${s.name}`;
          use.hidden = showOn(s);
          name.textContent = s.name;
          about.textContent = `${plural(s.members.length, 'wallpaper')}, every ${closest(s.interval)[1]}${s.shuffle ? ', shuffled' : ''}`;
        } };
      });
      redraw(none, [S.shows.length > 0], () => S.shows.length ? null : empty('shows', 'No slideshows yet', 'Make one, pick its wallpapers, and it changes your desktop on a timer.', btn('New slideshow', newShow, '.go', 'add')));
    },
  };
}

function showEditor(id) {
  const get = () => S.shows.find((s) => s.id === id);
  let only = 'all';
  const change = (data) => send('showEdit', { id, ...data });
  const title = h('h1'), about = h('p.dim'), clocks = h('p.dim.gap');
  const every = h('select', { id: 'show-every', onchange: () => change({ interval: +every.value }) }, EVERY.map(([m, label]) => h('option', { value: m }, label)));
  const shuffle = h('input', { type: 'checkbox', id: 'show-shuffle', onchange: () => change({ shuffle: shuffle.checked }) });
  const folder = h('input', { type: 'checkbox', id: 'show-folder', onchange: () => change({ folder: folder.checked }) });
  const tabs = h('.seg', { role: 'group', ariaLabel: 'Show' }, [['all', 'All'], ...Object.entries(TYPES), ['in', 'In this slideshow']].map(([key, label]) =>
    h('button', { type: 'button', ariaPressed: String(key === only), onclick: (e) => { only = key; [...tabs.children].forEach((b) => { b.ariaPressed = String(b === e.currentTarget); }); draw(); } }, label)));
  const cards = grid(), none = h('div'), next = btn('Next', () => send('showNext', { id }), '', 'next'), use = btn('', () => applyShow(get()), '.go', 'check');
  const rename = async () => { const name = await ask({ title: 'Rename slideshow', value: get().name, ok: 'Rename' }); if (name) change({ name }); };
  const drop = async () => { if (await ask({ title: `Delete "${get().name}"?`, text: 'The wallpapers stay in your library.', ok: 'Delete' })) { ui.show = null; send('showDelete', { id }); } };

  return {
    el: [btn('All slideshows', () => openShow(null), '.plain', 'back', { style: 'margin:-6px 0 8px -9px' }),
      h('header.head', null, h('div', null, title, about), h('.row', null, btn('Rename', rename), btn('Delete', drop, '.bad'), next, use)),
      h('.tools', null, h('label', null, 'Change every', every), h('label.switch', null, 'Shuffle', shuffle), h('label.switch', null, 'Include everything from the auto-import folder', folder)),
      clocks, h('.row.apart', { style: 'margin-bottom:16px' }, tabs, searchBox()), cards, none],
    update() {
      const s = get();
      if (!s) return openShow(null);
      title.textContent = s.name;
      about.textContent = plural(s.members.length, 'wallpaper') + (s.active ? `. ${nextIn(s)}.` : '');
      every.value = closest(s.interval)[0]; shuffle.checked = s.shuffle; folder.checked = s.folder;
      next.hidden = !s.active;
      use.disabled = showOn(s); use.firstChild.hidden = !showOn(s); use.lastChild.textContent = showOn(s) ? 'On your desktop' : useLabel('this slideshow');
      redraw(clocks, [S.clock.enabled, Object.keys(TYPES).map((t) => look(t).face)], () => S.clock.enabled && ['Each wallpaper uses the clock for its type: ', ...Object.entries(TYPES).flatMap(([t, label], n) =>
        [n ? ', ' : '', h('button.link.quiet', { type: 'button', onclick: () => { ui.clockType = t; go('clock'); } }, `${label} ${faceOf(look(t).face).name}`)]), '.']);
      const list = sorted(S.items.filter(find).filter((i) => only === 'all' || (only === 'in' ? s.members.includes(i.id) : i.type === only)));
      sync(cards, list, (first) => {
        let i = first;
        const locked = () => get().folder && i.source;
        const hit = h('button.hit', { type: 'button', onclick: () => locked()
          ? toast({ title: 'Included through the auto-import folder', detail: 'Switch that off above to pick wallpapers by hand.', kind: 'notice', key: 'locked' })
          : send('showMember', { id, item: i.id, on: !get().members.includes(i.id) }) });
        const name = h('h3'), note = h('p'), el = h('article.card.pick', null, h('.shot', null, still(i), hit, h('.mark', null, ic('check'))), h('.cap', null, name, note));
        return { el, update(n) {
          i = n;
          const on = get().members.includes(i.id);
          el.classList.toggle('on', on);
          hit.ariaPressed = String(on); hit.ariaLabel = i.name;
          name.textContent = i.name;
          note.textContent = get().current === i.id ? 'Showing now' : TYPES[i.type].replace(/s$/, '');
        } };
      });
      redraw(none, [list.length > 0, ui.find, only], () => list.length ? null : ui.find ? noMatch() : empty('shows', 'Nothing here yet', only === 'in' ? 'Choose All, then click the wallpapers you want in this slideshow.' : 'Add wallpapers to your library first.'));
    },
  };
}

// ---- settings ---------------------------------------------------------------------------------------------------

function settingsPage() {
  const box = h('.opts');
  const option = (title, about, ...control) => h('.opt', null, h('div', null, h('h3', null, title), about && h('p', null, about)), h('.row', null, control));
  const toggle = (title, about, key) => {
    const input = h('input', { type: 'checkbox', id: 'set-' + key, checked: S.settings[key], onchange: () => editSettings({ [key]: input.checked }) });
    return h('label.opt.switch', null, h('div', null, h('h3', null, title), h('p', null, about)), input);
  };
  const section = (title, about, ...rows) => h('section', null, h('h2', null, title), about && h('p.dim', null, about), h('div', null, rows));
  return {
    el: [head('Settings'), box],
    update() {
      const s = S.settings;
      redraw(box, [s.coveredPause, s.batteryPause, s.watchFolder, S.fonts, S.model.ready, S.quickFirst, !!S.job], () => [
        section('Cut-outs', 'A cut-out is what lets the clock stand behind the person or object in a picture, or in a video whose subject stays in place.',
          option('For one-click cut-outs, use', 'For Make depth on the Depth page. The panel beside a picture always offers both.', preferCut()),
          option('Quick', `Built in, ${CUTS.quick.time} (${CUTS.quick.videoTime} for a video). ${CUTS.quick.about}`),
          option('Refined', `${S.model.ready ? 'Downloaded and ready' : `Needs a one-time download of ${S.model.megabytes} MB`}, ${CUTS.refined.time} (${CUTS.refined.videoTime} for a video). ${CUTS.refined.about}`,
            !S.model.ready && btn('Download', () => send('getModel'), '', null, { disabled: !!S.job }))),
        section('Saving power', null,
          toggle('Pause behind full-screen apps', 'Stops drawing while a maximized or full-screen app hides the desktop.', 'coveredPause'),
          toggle('Pause on battery', 'Holds live wallpapers still while the laptop is unplugged. The clock keeps going.', 'batteryPause')),
        section('Library', null, option('Auto-import folder', s.watchFolder, btn('Open', () => send('openWatch')), btn('Change', () => send('changeWatch')))),
        section('Fonts you supply', 'Two everyday clock faces look best with a font that is free for personal use, so it can\'t be included.', S.fonts.map((f) => option(`${f.usedBy} face: ${f.name}`,
          f.file ? 'Using your font file' : f.installed ? 'Using the font installed in Windows' : `Using ${f.fallback} instead`,
          !f.file && btn('Get the font', () => send('fontPage', { key: f.key })), f.file && btn('Remove', () => send('fontRemove', { key: f.key })), btn('Choose file', () => send('fontPick', { key: f.key }))))),
        section('App', null, option('Keep running in the tray', 'Closing this window leaves your wallpaper on. Exit brings back your normal Windows wallpaper.', btn('Exit underTheSkin', () => send('exit'), '.bad'))),
      ]);
    },
  };
}

// ---- navigation -------------------------------------------------------------------------------------------------

const VIEWS = {
  wallpapers: () => libraryPage('wallpapers', head('Wallpapers', searchBox(), sortBox(), btn('Add pictures', () => send('addFiles'), '.go', 'add')),
    () => empty('picture', 'No still wallpapers yet', 'Add pictures, or drag them onto this window. Pictures with a cut-out are on the Depth page.', btn('Add pictures', () => send('addFiles'), '.go', 'add'))),
  live: () => {
    const add = (e) => menu(e.currentTarget, [
      ['live', 'Videos', 'MP4, WebM, MOV or an animated GIF', () => send('addFiles')],
      ['code', 'Web wallpaper folder', 'A folder with an index.html in it', () => send('addFolder')],
      ['web', 'Website', 'Any http or https address', addSite]]);
    return libraryPage('live', head('Live', searchBox(), sortBox(), btn('Add live wallpaper', add, '.go', 'add')),
      () => empty('live', 'No live wallpapers yet', 'Add a video, a web wallpaper folder or a website.', btn('Add live wallpaper', add, '.go', 'add')));
  },
  depth: depthPage, clock: clockPage, shows: showsPage, settings: settingsPage,
};

let view = null, where = '';
const scrolls = {};
const spot = () => ui.page + (ui.page === 'depth' ? ui.tab : ui.page === 'shows' ? ui.show : '');
function go(page) {
  flush();
  if (where) scrolls[where] = main.scrollTop;
  if (page !== ui.page) { ui.find = ''; kept.clear(); }
  if (page === 'clock' && ui.page in TYPES && ui.clockType === null && ui.last) { // carry on with what was just looked at
    const i = item(ui.last[1]);
    if (i) { ui.clockType = i.type; ui.sel[i.type] = i.id; }
  }
  ui.page = VIEWS[page] ? page : 'wallpapers';
  document.querySelectorAll('main video').forEach(stopMotion);
  view = VIEWS[ui.page]();
  main.className = ui.page;
  main.replaceChildren(...view.el.flat().filter(Boolean));
  draw();
  where = spot();
  main.scrollTop = scrolls[where] || 0;
  remember();
}

const navLinks = h('.links'), jobCard = h('.job');
$('nav').append(h('.brand', null, h('img', { src: 'icon.png', alt: '' }), h('b', null, 'underTheSkin')), navLinks, jobCard);
function drawNav() {
  const count = (type) => S.items.filter((i) => i.type === type).length;
  const links = [['wallpapers', 'Wallpapers', 'picture', count('wallpapers')], ['live', 'Live', 'live', count('live')], ['depth', 'Depth', 'depth', count('depth')], null,
    ['clock', 'Clock', 'clock', S.clock.enabled ? '' : 'Off'], ['shows', 'Slideshows', 'shows', S.shows.length || ''], null, ['settings', 'Settings', 'gear', '']];
  redraw(navLinks, [ui.page, links], () => links.map((l) => l ? h('a', { href: '#' + l[0], title: l[1], 'aria-current': l[0] === ui.page ? 'page' : null,
    onclick: (e) => { e.preventDefault(); if (l[0] === 'shows') ui.show = null; go(l[0]); } }, ic(l[2]), h('span', null, l[1]), h('small', null, l[3])) : h('hr')));

  const j = S.job, about = j && item(j.id);
  redraw(jobCard, j && [j.id, j.number, j.count, j.download], () => j && [h('.spin'), h('div', { title: j.download !== null ? jobText() : `Making depth: ${about?.name || ''}` },
    h('b', null, j.download !== null ? `Downloading ${j.download}%` : 'Making depth'), h('span', null, j.download !== null ? 'Refined, once only' : about?.name || ''), j.count > 1 && j.number > 0 && h('span', null, `${j.number} of ${j.count}`)),
    h('button.btn', { type: 'button', onclick: () => send('stopCut') }, 'Stop')]);
  jobCard.hidden = !j;
}

// ---- the footer: what is on the desktop, and nothing else -------------------------------------------------------

const drawBar = (() => {
  let shownItem = null;
  const open = () => { if (shownItem) reveal(shownItem); };
  const pic = h('button.pic', { type: 'button', title: 'Show in library', ariaLabel: 'Show in library', onclick: open });
  const line = h('.line'), name = h('button.title', { type: 'button', title: 'Show in library', onclick: open });
  const volume = h('input.vol', { type: 'range', min: 0, max: 100, id: 'volume', ariaLabel: 'Volume', title: 'Volume', oninput: () => editSettings({ volume: +volume.value }) });
  const mute = h('div'), sound = h('.part', null, volume, mute);
  const showName = h('b'), showWhen = h('span'), show = h('.part.show', null, h('div', null, showName, showWhen), btn('Next', () => send('next'), '', 'next', { title: 'Next wallpaper in the slideshow' }));
  const pause = h('div');
  const clear = btn('Remove from desktop', () => { flush(); send('clear', { display: which() }); }, '', 'close', { title: 'Bring back your normal Windows wallpaper' });
  $('bar').append(pic, h('.what', null, line, name), sound, show, pause, clear);
  const chooseDisplay = (e) => menu(e.currentTarget, [['screen', 'On all displays', null, () => setDisplay(null)], ...S.displays.map((d) => ['screen', `On ${d.label}`, `${d.width} × ${d.height}`, () => setDisplay(d.id)])]);
  const setDisplay = (id) => { ui.display = id; remember(); draw(); };

  return () => {
    const s = S.settings, all = targets(), d = all.find((x) => x.main) || all[0] || {};
    const differs = all.some((x) => x.item !== d.item), i = S.items.find((x) => x.id === d.item), used = all.some((x) => x.item);
    const running = S.shows.find((x) => all.some((y) => y.show === x.id));
    const on = all.map((x) => item(x.item)).filter(Boolean), audible = on.some((x) => x.kind !== 'image'), holdable = running || on.some((x) => x.type === 'live' || x.kind === 'video');
    shownItem = differs ? null : i;
    backImage(pic, i || S.backdrop);
    redraw(pic, [i && !pictured(i) && i.kind], () => i && !pictured(i) && ic(i.kind === 'url' ? 'web' : 'code'));
    pic.disabled = name.disabled = !shownItem;
    name.textContent = differs ? 'Different on each display' : i ? i.name : 'Your normal Windows wallpaper' + (S.clock.enabled ? ', with your clock' : '');
    const place = S.displays.length < 2 ? 'On your desktop' : which() ? `On ${S.displays.find((x) => x.id === which()).label}` : 'On all displays';
    redraw(line, [S.problem, s.paused && holdable, place, S.displays.length], () => S.problem ? h('span.bad', null, S.problem)
      : [S.displays.length > 1 ? h('button.link.quiet', { type: 'button', title: 'Choose a display', onclick: chooseDisplay }, place, ic('down')) : h('span', null, place), s.paused && holdable && h('span', null, ' · Paused')]);
    sound.hidden = !audible;
    volume.hidden = s.muted;
    if (+volume.value !== s.volume) volume.value = s.volume;
    redraw(mute, [s.muted], () => s.muted ? btn('Sound off', () => editSettings({ muted: false }), '.plain', 'mute', { title: 'Turn sound on' }) : btn('', () => editSettings({ muted: true }), '.plain', 'sound', { title: 'Mute', ariaLabel: 'Mute' }));
    show.hidden = !running;
    if (running) { showName.textContent = `Slideshow: ${running.name}`; showWhen.textContent = nextIn(running); }
    pause.hidden = !holdable;
    redraw(pause, [s.paused], () => btn(s.paused ? 'Resume' : 'Pause', () => send('pause'), s.paused ? '.go' : '', s.paused ? 'play' : 'pause', { title: s.paused ? 'Carry on' : 'Hold the wallpaper and slideshow still' }));
    clear.hidden = !used;
  };
})();

function draw() {
  if (!S || !view) return;
  const d = mainDisplay();
  document.body.style.setProperty('--ratio', `${d.width}/${d.height}`);
  drawNav();
  drawPanel();
  view.update();
  drawBar();
  pushMinis();
}

// ---- wiring -----------------------------------------------------------------------------------------------------

host.addEventListener('message', ({ data }) => {
  if (data.state) {
    const old = S;
    S = data.state;
    if (old) {
      // While a slider moves, the host's answers trail behind; what is on screen is newer.
      if (performance.now() - editedAt < 400) { S.clock = old.clock; Object.assign(S.settings, { volume: old.settings.volume, muted: old.settings.muted }); }
      const before = new Map(old.items.map((i) => [i.id, i.type]));
      for (const i of S.items) if (before.has(i.id) && before.get(i.id) !== i.type && (before.get(i.id) === ui.page || slot() === 'make')) kept.add(i.id);
      if (old.fontVersion !== S.fontVersion) for (const m of minis) if (m.frame) { m.unmount(); m.mount(); }
    }
    if (view) draw(); else go(ui.page);
  }
  if (data.opened) openShow(data.opened);
  if (data.toast) hostToast(data.toast);
  if (data.cut) cutToast(data.cut);
});
setInterval(() => { if (S?.job) draw(); }, 1000);
setInterval(() => { if (S?.shows.some((s) => s.active)) draw(); }, 15000);

// Mistakes in this page go to the app's log.
const complain = (text) => send('pageError', { text: String(text).slice(0, 600) });
addEventListener('error', (e) => complain(e.error?.stack || e.message));
addEventListener('unhandledrejection', (e) => complain(e.reason?.stack || e.reason));

addEventListener('keydown', (e) => {
  if (document.querySelector('dialog')) return;
  if (e.ctrlKey && e.key.toLowerCase() === 'f') { e.preventDefault(); $('find')?.focus(); $('find')?.select(); }
  if (e.key === 'Escape' && e.target.id === 'find') { e.target.value = ''; ui.find = ''; draw(); }
  if (e.key === 'F2' && ui.page in TYPES && current()) { ui.open.details = true; draw(); $('item-name').focus(); $('item-name').select(); }
});

let dragDepth = 0;
const hasFiles = (e) => e.dataTransfer?.types.includes('Files');
addEventListener('dragenter', (e) => { if (hasFiles(e)) { dragDepth++; $('drop').hidden = false; } });
addEventListener('dragleave', (e) => { if (hasFiles(e) && --dragDepth <= 0) { dragDepth = 0; $('drop').hidden = true; } });
addEventListener('dragover', (e) => { e.preventDefault(); if (e.dataTransfer) e.dataTransfer.dropEffect = hasFiles(e) ? 'copy' : 'none'; });
addEventListener('drop', (e) => {
  e.preventDefault();
  dragDepth = 0; $('drop').hidden = true;
  if (e.dataTransfer.files.length) host.postMessageWithAdditionalObjects({ cmd: 'drop' }, e.dataTransfer.files);
});

send('ready');
