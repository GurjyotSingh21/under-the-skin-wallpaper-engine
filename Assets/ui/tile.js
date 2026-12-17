// Stands in for the host, so clock.js runs here exactly as it does on the desktop.
let toClock = () => {};
window.__utsHost = {
  addEventListener: (_, listener) => { toClock = listener; },
  postMessage: (message) => { if (message.clockMoved) parent.postMessage({ moved: message.clockMoved }, location.origin); },
};

const fits = { Contain: 'contain', Stretch: 'fill' };
const pictures = { pic: document.getElementById('pic'), cut: document.getElementById('cut') };
let latest = 0;

const load = (src) => {
  const img = new Image();
  img.src = src;
  return img.decode().then(() => src, () => null); // no preview for it: the clock goes on a plain card
};

addEventListener('message', async (e) => {
  if (e.source !== parent || e.origin !== location.origin) return;
  const { pic, cut, fit, clock } = e.data, turn = ++latest;
  // Both arrive before either is shown, so a new subject never stands on the old picture.
  const sources = [pic, cut];
  if (sources.some((src, n) => src && src !== Object.values(pictures)[n].getAttribute('src'))) {
    const loaded = await Promise.all(sources.map((src) => src && load(src)));
    if (turn !== latest) return;
    [pictures.pic.next, pictures.cut.next] = loaded;
  } else {
    [pictures.pic.next, pictures.cut.next] = sources;
  }
  for (const img of Object.values(pictures)) {
    img.style.objectFit = fits[fit] || 'cover';
    if (img.next && img.getAttribute('src') !== img.next) img.src = img.next;
    img.hidden = !img.next;
  }
  toClock({ data: { clock } });
  parent.postMessage({ tile: 'drawn' }, location.origin);
});
// Files dragged in from Explorer belong to the window, which covers itself with a drop area once it knows.
addEventListener('dragenter', (e) => { if (e.dataTransfer?.types.includes('Files')) parent.postMessage({ files: true }, location.origin); });
for (const type of ['dragover', 'drop']) addEventListener(type, (e) => e.preventDefault());

