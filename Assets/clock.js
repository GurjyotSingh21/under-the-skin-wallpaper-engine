// underTheSkin clock overlay. Injected into every wallpaper page (image/video player, web wallpapers, websites).
// The host answers {clockReady} with {clock: settings}, sends it again whenever settings change, and {clock: null} hides it.
// In the manager's preview the settings carry editable: true, which lets the clock be dragged; the drop is posted
// back as {clockMoved: {x, y}}.
(() => {
  // The app window's preview tiles are frames that stand in for the host themselves.
  const tile = window.__utsHost;
  const webview = tile || (window.chrome && window.chrome.webview);
  if ((window.top !== window && !tile) || window.__utsClock || !webview) return;
  window.__utsClock = true;

  // {held: true} keeps a web wallpaper still without hiding it; this clock runs on a timer, so it carries on.
  // Pictures and videos are held by player.html itself.
  if (!tile && location.pathname !== '/player.html') {
    const frame = window.requestAnimationFrame.bind(window), cancel = window.cancelAnimationFrame.bind(window);
    let wanted = false, held = false, waiting = new Map(), next = -1, stopped = [];
    window.requestAnimationFrame = (run) => held ? (waiting.set(next, run), next--) : frame(run);
    window.cancelAnimationFrame = (id) => { if (!waiting.delete(id)) cancel(id); };
    webview.addEventListener('message', (e) => {
      if (typeof e.data?.held !== 'boolean') return;
      wanted = e.data.held;
      // A page that only just started gets a moment to draw something worth holding.
      setTimeout(settle, wanted ? Math.max(0, 1500 - performance.now()) : 0);
    });
    const settle = () => {
      if (wanted === held) return;
      held = wanted;
      if (held) {
        stopped = [...document.querySelectorAll('video'), ...document.getAnimations()].filter((x) => x.paused === false || x.playState === 'running');
        stopped.forEach((x) => x.pause());
        return;
      }
      stopped.forEach((x) => x.play()?.catch?.(() => {}));
      const runs = [...waiting.values()];
      waiting.clear();
      runs.forEach((run) => frame(run));
    };
  }

  // Replaced by the host with {family: data URL}; named "UTS …" so they never clash with a page's own fonts.
  const FONTS = /*FONTS*/{};
  const VARIABLE = new Set(['UTS Outfit', 'UTS Montserrat', 'UTS Google Sans Flex', 'UTS Bodoni Moda', 'UTS Sofia Condensed']);

  // Each text line sets its designed spacing in --sp; the user's extra spacing (--lsx) is added on top. Letter
  // spacing also trails the last character, so lines pull that back with a matching negative right margin
  // (.trail) to stay truly centred or right-aligned.
  const CSS = `
    :host { all: initial; }
    .stage {
      --u: calc(min(1vh, 0.5625vw) * var(--scale) / 100);
      --pad: calc(var(--u) * 7);
      position: fixed; inset: 0; z-index: 2147483646; /* one below the player's depth cut-out */ pointer-events: none; box-sizing: border-box;
      display: flex; padding: var(--pad);
      color: var(--ink); font-family: 'UTS Outfit', 'Segoe UI Variable Display', 'Segoe UI', sans-serif;
      opacity: 0; transition: opacity .8s ease;
      /* Depth on a video: the player names the subject's cut-out here, and the clock is hidden wherever the subject is. */
      -webkit-mask-image: var(--uts-mask, none); mask-image: var(--uts-mask, none);
      -webkit-mask-size: var(--uts-mask-size, auto); mask-size: var(--uts-mask-size, auto);
      -webkit-mask-position: center; mask-position: center; -webkit-mask-repeat: no-repeat; mask-repeat: no-repeat;
      -webkit-mask-composite: xor; mask-composite: exclude;
    }
    .stage.on { opacity: 1; }
    .stage[data-v=top] { align-items: flex-start; }
    .stage[data-v=center] { align-items: center; }
    .stage[data-v=bottom] { align-items: flex-end; }
    .stage[data-h=left] { justify-content: flex-start; --align: flex-start; --text: left; }
    .stage[data-h=center] { justify-content: center; --align: center; --text: center; }
    .stage[data-h=right] { justify-content: flex-end; --align: flex-end; --text: right; }
    .stage[data-align=left] { --align: flex-start; --text: left; }
    .stage[data-align=center] { --align: center; --text: center; }
    .stage[data-align=right] { --align: flex-end; --text: right; }

    /* Custom: x/y run from 0 (flush left/top) to 1 (flush right/bottom) across the padded area. */
    .stage[data-v=custom] { display: block; }
    .stage[data-v=custom] .face {
      position: absolute;
      left: calc(var(--pad) + (100% - 2 * var(--pad)) * var(--x));
      top: calc(var(--pad) + (100% - 2 * var(--pad)) * var(--y));
      transform: translate(calc(var(--x) * -100%), calc(var(--y) * -100%));
    }

    .face {
      --sp: 0em;
      display: flex; flex-direction: column; align-items: var(--align); text-align: var(--text);
      line-height: 1; white-space: nowrap; font-variant-numeric: tabular-nums;
      filter: drop-shadow(0 calc(var(--u) * .15) calc(var(--u) * .7) rgba(0, 0, 0, .45));
    }
    .face, .face * { letter-spacing: calc(var(--sp) + var(--lsx)); }
    .trail { margin-right: calc(-1 * (var(--sp) + var(--lsx))); }
    .ampm:empty { display: none; }

    .stage.editable .face { pointer-events: auto; cursor: move; outline: 1px dashed transparent; outline-offset: calc(var(--u) * 1.5); }
    .stage.editable .face:hover, .stage.dragging .face { outline-color: rgba(255, 255, 255, .6); }

    /* Weekday: the big spaced-out day name */
    .wd-day { --sp: .32em; font-family: 'UTS Anurati', 'Anurati', 'UTS Michroma', sans-serif; font-size: calc(var(--u) * 8.5); }
    .wd-date { --sp: .55em; font-weight: 300; font-size: calc(var(--u) * 2.2); margin-top: calc(var(--u) * 2.4); text-transform: uppercase; }
    .wd-time { --sp: .3em; font-weight: 300; font-size: calc(var(--u) * 2.2); margin-top: calc(var(--u) * 1.3); }

    /* Script: thin numerals with the day written across them */
    .sc-time { --sp: -.02em; display: flex; align-items: flex-start; font-weight: 200; font-size: calc(var(--u) * 20); }
    .sc-time .ampm { --sp: .15em; font-size: .16em; font-weight: 400; margin: 1.1em 0 0 .5em; }
    .sc-day { font-family: 'UTS Great Vibes', cursive; font-size: calc(var(--u) * 9.5); line-height: 1.15; margin-top: calc(var(--u) * -6); padding: 0 .25em; transform: rotate(-5deg); }
    .sc-date { --sp: .6em; font-weight: 400; font-size: calc(var(--u) * 1.6); margin-top: calc(var(--u) * 1.2); text-transform: uppercase; opacity: .9; }

    /* Minimal: phone lock screen */
    .mi-date { --sp: .02em; font-weight: 500; font-size: calc(var(--u) * 2.5); opacity: .92; }
    .mi-time { --sp: -.03em; display: flex; align-items: baseline; font-weight: 600; font-size: calc(var(--u) * 16); margin-top: calc(var(--u) * .4); }
    .mi-sec { --sp: 0em; font-size: .3em; font-weight: 400; opacity: .75; margin-left: .15em; }
    .mi-time .ampm { --sp: .1em; font-size: .16em; font-weight: 500; margin-left: .5em; }

    /* Stacked: bold hours over outlined minutes, day and date alongside */
    .stacked { flex-direction: row; align-items: center; gap: calc(var(--u) * 3); text-align: left; }
    .st-digits { --sp: -.03em; font-weight: 800; font-size: calc(var(--u) * 15); line-height: .86; text-align: center; }
    .st-mm { color: transparent; -webkit-text-stroke: calc(var(--u) * .28) var(--ink); }
    .st-side { display: flex; flex-direction: column; gap: calc(var(--u) * .9); padding-left: calc(var(--u) * 2.6); border-left: calc(var(--u) * .28) solid var(--ink); }
    .st-day { --sp: .25em; font-weight: 600; font-size: calc(var(--u) * 3); text-transform: uppercase; }
    .st-date { --sp: .12em; font-weight: 300; font-size: calc(var(--u) * 2.4); text-transform: uppercase; }
    .st-side .ampm { --sp: .3em; font-weight: 400; font-size: calc(var(--u) * 1.7); opacity: .8; }

    /* Greeting: narrow column between two thin lines */
    /* Proportions measured from the reference photo, relative to the day's cap height. */
    .greet { align-items: center; text-align: center; }
    .stage:not([data-align=auto]) .greet { align-items: var(--align); text-align: var(--text); }
    .gr-rule { width: max(1px, calc(var(--u) * .2)); height: calc(var(--u) * 5.5); background: var(--ink); opacity: .85; }
    .gr-hello, .gr-date, .gr-time { font-family: 'UTS Montserrat', 'Montserrat', 'UTS Outfit', sans-serif; font-weight: 500; font-size: calc(var(--u) * 1.05); line-height: calc(var(--u) * 2.5); text-transform: uppercase; }
    .gr-hello { --sp: .25em; margin-top: calc(var(--u) * 1.1); }
    .gr-day { --sp: .04em; font-family: 'UTS Osaka Pulse', 'Osaka Pulse', 'UTS Turret Road', 'UTS Michroma', sans-serif; font-weight: 400; font-size: calc(var(--u) * 7); line-height: 1; margin: calc(var(--u) * .2) 0 calc(var(--u) * .9); }
    /* Turret Road is lighter than the reference, so thicken it; Osaka Pulse is already bold. */
    .stage:not(.nm) .gr-day { -webkit-text-stroke: calc(var(--u) * .14) var(--ink); }
    .gr-date { --sp: .2em; }
    .gr-time { --sp: .2em; margin: calc(var(--u) * .45) 0 calc(var(--u) * 1.35); }

    /* Analog: slim watch face */
    .an-dial { width: calc(var(--u) * 32); height: calc(var(--u) * 32); overflow: visible; }
    .an-ring { fill: rgba(0, 0, 0, .16); stroke: var(--ink); stroke-opacity: .35; stroke-width: 1.2; }
    .an-tick { stroke: var(--ink); stroke-opacity: .45; stroke-width: 1; stroke-linecap: round; }
    .an-tick.major { stroke-opacity: 1; stroke-width: 2.6; }
    .an-hand { stroke: var(--ink); stroke-linecap: round; }
    .an-h { stroke-width: 6; }
    .an-m { stroke-width: 3.6; }
    .an-s { stroke-width: 1.3; stroke-opacity: .85; }
    .an-pin { fill: var(--ink); }
    .an-day { --sp: .45em; font-family: 'UTS Michroma', sans-serif; font-size: calc(var(--u) * 2.4); margin-top: calc(var(--u) * 3.2); }
    .an-date { --sp: .3em; font-weight: 300; font-size: calc(var(--u) * 1.8); margin-top: calc(var(--u) * 1.1); text-transform: uppercase; }

    /* ---- Depth faces: oversized on purpose, so a wallpaper's subject can stand in front and the time still reads. ---- */
    .dp-line { --sp: .28em; font-weight: 500; font-size: calc(var(--u) * 2.3); text-transform: uppercase; }

    /* Tall: stretched condensed numerals */
    .ta-time { --sp: -.01em; font-family: 'UTS Sofia Condensed', sans-serif; font-weight: 800; font-size: calc(var(--u) * 74); line-height: .74; margin-top: calc(var(--u) * 2.5); }

    /* Glass: rounded translucent numerals with a lit edge */
    .glass { filter: none; }
    .gl-date { --sp: .01em; font-family: 'UTS Google Sans Flex', sans-serif; font-weight: 600; font-size: calc(var(--u) * 3); }
    .gl-time { --sp: -.035em; font-family: 'UTS Google Sans Flex', sans-serif; font-variation-settings: 'ROND' 100; font-weight: 700; font-size: calc(var(--u) * 52); line-height: .92;
      color: transparent; background: linear-gradient(170deg, color-mix(in srgb, var(--ink) 78%, transparent), color-mix(in srgb, var(--ink) 22%, transparent) 55%, color-mix(in srgb, var(--ink) 50%, transparent));
      -webkit-background-clip: text; background-clip: text; -webkit-text-stroke: calc(var(--u) * .16) color-mix(in srgb, var(--ink) 75%, transparent); }

    /* Split: hours and minutes on either side of the subject */
    .split { flex-direction: row; justify-content: space-between; align-items: center; width: calc(var(--u) * 158); }
    .sl-half { display: flex; flex-direction: column; align-items: flex-start; }
    .sl-half + .sl-half { align-items: flex-end; }
    .sl-num { --sp: -.01em; font-family: 'UTS Anton', sans-serif; font-size: calc(var(--u) * 62); line-height: 1.02; }

    /* Poster: the weekday across the whole screen */
    .po-day { --sp: -.005em; font-family: 'UTS Anton', sans-serif; font-size: calc(var(--u) * 40); line-height: 1.08; }
    .po-row { display: flex; justify-content: space-between; align-self: stretch; }

    /* Wide: heavy extended numerals */
    .wi-time { --sp: -.05em; font-family: 'UTS Archivo', sans-serif; font-stretch: 125%; font-weight: 900; font-size: calc(var(--u) * 42); line-height: .86; }
    .wide .po-row { margin-bottom: calc(var(--u) * 2.4); }

    /* Editorial: fashion-magazine italics */
    .ed-time { --sp: -.04em; font-family: 'UTS Bodoni Moda', serif; font-style: italic; font-weight: 500; font-size: calc(var(--u) * 58); line-height: .92; }
    .ed-row { display: flex; align-items: center; align-self: stretch; gap: calc(var(--u) * 3); }
    .ed-row i { flex: 1; height: max(1px, calc(var(--u) * .14)); background: var(--ink); opacity: .7; }

    /* Kanji: the day's character at poster size */
    .kanji { flex-direction: row; align-items: center; gap: calc(var(--u) * 4); }
    .kj-char { font-family: 'UTS Dela Gothic', sans-serif; font-size: calc(var(--u) * 78); line-height: 1; }
    .kj-side { writing-mode: vertical-rl; display: flex; flex-direction: column; gap: calc(var(--u) * 1.2); align-items: flex-start; }
    .kj-time { --sp: .06em; font-family: 'UTS Dela Gothic', sans-serif; font-size: calc(var(--u) * 8); }

    /* Ink: brushed weekday over a red sun */
    .ink { filter: none; }
    .ik-sun { position: relative; width: calc(var(--u) * 76); height: calc(var(--u) * 76); border-radius: 50%; background: #c4161c; display: flex; flex-direction: column; align-items: center; justify-content: center; }
    .ik-day { --sp: .02em; font-family: 'UTS Yuji Boku', serif; font-size: calc(var(--u) * 23); line-height: 1; }
    .ik-time { --sp: 0em; font-family: 'UTS Yuji Boku', serif; font-size: calc(var(--u) * 20); line-height: 1; margin-top: calc(var(--u) * 2); }

    /* Halo: an oversized dial that rings the subject */
    .ha-dial { width: calc(var(--u) * 86); height: calc(var(--u) * 86); overflow: visible; }
    .ha-num { fill: var(--ink); font: 600 11px 'UTS Outfit', sans-serif; letter-spacing: 0; text-anchor: middle; dominant-baseline: central; }

    /* Speed: slanted motorsport numerals */
    .sp-time { --sp: -.03em; font-family: 'UTS Barlow Condensed', sans-serif; font-style: italic; font-weight: 900; font-size: calc(var(--u) * 70); line-height: .78; padding-right: .06em; }
    .sp-bar { align-self: stretch; height: calc(var(--u) * 1.6); margin-bottom: calc(var(--u) * 3); transform: skewX(-14deg); background: linear-gradient(90deg, #e10600 0 22%, transparent 22% 24%, var(--ink) 24% 100%); }
    .sp-line { --sp: .12em; font-family: 'UTS Barlow Condensed', sans-serif; font-style: italic; font-weight: 900; font-size: calc(var(--u) * 5); text-transform: uppercase; margin-top: calc(var(--u) * 3); }

    /* Echo: the time repeated, only the middle one filled */
    .ec-time { --sp: -.01em; font-family: 'UTS Anton', sans-serif; font-size: calc(var(--u) * 34); line-height: .98; }
    .ec-ghost { color: transparent; -webkit-text-stroke: calc(var(--u) * .22) var(--ink); opacity: .75; }
    .echo .dp-line { margin-top: calc(var(--u) * 2); }
  `;

  const ticks = Array.from({ length: 60 }, (_, i) => {
    const major = i % 5 === 0;
    return `<line class="an-tick${major ? ' major' : ''}" y1="-90" y2="${major ? -79 : -85}" transform="rotate(${i * 6})"/>`;
  }).join('');

  const FACES = {
    weekday: `
      <div class="face">
        <div class="wd-day trail" data-k="dayUpper"></div>
        <div class="wd-date trail" data-k="dateLong"></div>
        <div class="wd-time trail">— <span data-k="timeFull"></span> —</div>
      </div>`,
    script: `
      <div class="face">
        <div class="sc-time"><span data-k="time"></span><span class="ampm" data-k="ampm"></span></div>
        <div class="sc-day" data-k="day"></div>
        <div class="sc-date trail" data-k="dateLong"></div>
      </div>`,
    minimal: `
      <div class="face">
        <div class="mi-date trail" data-k="dateShort"></div>
        <div class="mi-time"><span data-k="hm"></span><span class="mi-sec" data-k="secs"></span><span class="ampm" data-k="ampm"></span></div>
      </div>`,
    stacked: `
      <div class="face stacked">
        <div class="st-digits"><div data-k="hhPad"></div><div class="st-mm" data-k="mm"></div></div>
        <div class="st-side">
          <div class="st-day" data-k="day"></div>
          <div class="st-date" data-k="dayMonth"></div>
          <div class="ampm" data-k="ampm"></div>
        </div>
      </div>`,
    greeting: `
      <div class="face greet">
        <div class="gr-rule"></div>
        <div class="gr-hello trail">Good<br><span data-k="greetWord"></span></div>
        <div class="gr-day trail" data-k="dayShort"></div>
        <div class="gr-date trail" data-k="dayMonthFull"></div>
        <div class="gr-time trail" data-k="timePad"></div>
        <div class="gr-rule"></div>
      </div>`,
    analog: `
      <div class="face">
        <svg class="an-dial" viewBox="-100 -100 200 200">
          <circle class="an-ring" r="96"/>
          ${ticks}
          <line class="an-hand an-h" y1="10" y2="-50" data-hand="h"/>
          <line class="an-hand an-m" y1="12" y2="-73" data-hand="m"/>
          <line class="an-hand an-s" y1="18" y2="-82" data-hand="s"/>
          <circle class="an-pin" r="4"/>
        </svg>
        <div class="an-day trail" data-k="dayUpper"></div>
        <div class="an-date trail" data-k="dateLong"></div>
      </div>`,
    tall: `
      <div class="face">
        <div class="po-row"><div class="dp-line" data-k="day"></div><div class="dp-line trail" data-k="dayMonth"></div></div>
        <div class="ta-time trail" data-k="hm"></div>
      </div>`,
    glass: `
      <div class="face glass">
        <div class="po-row"><div class="gl-date" data-k="day"></div><div class="gl-date trail" data-k="dayMonth"></div></div>
        <div class="gl-time" data-k="hm"></div>
      </div>`,
    split: `
      <div class="face split">
        <div class="sl-half"><div class="sl-num" data-k="hhPad"></div><div class="dp-line" data-k="day"></div></div>
        <div class="sl-half"><div class="sl-num" data-k="mm"></div><div class="dp-line trail" data-k="dayMonth"></div></div>
      </div>`,
    poster: `
      <div class="face">
        <div class="po-day trail" data-k="dayUpper" data-fit="158"></div>
        <div class="po-row"><div class="dp-line" data-k="dateLong"></div><div class="dp-line trail" data-k="timeFull"></div></div>
      </div>`,
    wide: `
      <div class="face wide">
        <div class="po-row"><div class="dp-line" data-k="day"></div><div class="dp-line trail" data-k="dayMonth"></div></div>
        <div class="wi-time trail" data-k="hm"></div>
      </div>`,
    editorial: `
      <div class="face">
        <div class="ed-row"><div class="dp-line" data-k="day"></div><i></i><div class="dp-line trail" data-k="dateLong"></div></div>
        <div class="ed-time trail" data-k="hm"></div>
      </div>`,
    kanji: `
      <div class="face kanji">
        <div class="kj-char" data-k="kanji"></div>
        <div class="kj-side"><div class="kj-time" data-k="hm"></div><div class="dp-line" data-k="dateShort"></div></div>
      </div>`,
    ink: `
      <div class="face ink">
        <div class="ik-sun"><div class="ik-day trail" data-k="kanjiDay"></div><div class="ik-time" data-k="hm"></div></div>
      </div>`,
    halo: `
      <div class="face">
        <svg class="ha-dial" viewBox="-100 -100 200 200">
          ${ticks}
          ${Array.from({ length: 12 }, (_, i) => {
            const a = (i + 1) * Math.PI / 6;
            return `<text class="ha-num" x="${(68 * Math.sin(a)).toFixed(2)}" y="${(-68 * Math.cos(a)).toFixed(2)}">${i + 1}</text>`;
          }).join('')}
          <line class="an-hand an-h" y1="0" y2="-46" data-hand="h"/>
          <line class="an-hand an-m" y1="0" y2="-76" data-hand="m"/>
          <line class="an-hand an-s" y1="14" y2="-84" data-hand="s"/>
          <circle class="an-pin" r="4"/>
        </svg>
      </div>`,
    speed: `
      <div class="face">
        <div class="sp-bar"></div>
        <div class="sp-time trail" data-k="hm"></div>
        <div class="po-row"><div class="sp-line" data-k="day"></div><div class="sp-line trail" data-k="dayMonth"></div></div>
      </div>`,
    echo: `
      <div class="face echo">
        <div class="ec-time ec-ghost trail" data-k="hm"></div><div class="ec-time trail" data-k="hm"></div><div class="ec-time ec-ghost trail" data-k="hm"></div>
        <div class="dp-line trail" data-k="dateShort"></div>
      </div>`,
  };

  const POSITIONS = {
    center: ['center', 'center'], top: ['top', 'center'], bottom: ['bottom', 'center'],
    left: ['center', 'left'], right: ['center', 'right'],
    topleft: ['top', 'left'], topright: ['top', 'right'], bottomleft: ['bottom', 'left'], bottomright: ['bottom', 'right'],
    custom: ['custom', 'center'],
  };

  const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

  const KANJI = '日月火水木金土';

  let host, stage, fields = [], hands = {}, faceName = null, config = null, timer = 0, fontsLoading = null;

  // Many tiles run side by side, so each fetches only the fonts its face uses.
  const tileFonts = () => {
    if (!fontsLoading) {
      fontsLoading = true;
      for (const [family, url] of Object.entries(FONTS))
        document.fonts.add(new FontFace(family, `url("${url}")`, VARIABLE.has(family) ? { weight: '100 900' } : {}));
    }
    stage.getBoundingClientRect();
    return document.fonts.ready;
  };

  const loadFonts = () => tile ? tileFonts() : fontsLoading ??= Promise.all(Object.entries(FONTS).map(([family, data]) => {
    const face = new FontFace(family, `url(${data})`, VARIABLE.has(family) ? { weight: '100 900' } : {});
    document.fonts.add(face);
    return face.load().catch(() => {});
  }));

  const mount = () => {
    if (!host) {
      host = document.createElement('uts-clock');
      const root = host.attachShadow({ mode: 'closed' });
      const style = document.createElement('style');
      style.textContent = CSS;
      stage = document.createElement('div');
      stage.className = 'stage';
      stage.addEventListener('pointerdown', startDrag);
      root.append(style, stage);
    }
    // Some pages rebuild <body>; <html> survives that.
    if (!host.isConnected) document.documentElement.appendChild(host);
  };

  const pad = (n) => String(n).padStart(2, '0');

  const parts = (d) => {
    const H = d.getHours(), h24 = config.h24;
    const hh = h24 ? pad(H) : String(H % 12 || 12), mm = pad(d.getMinutes());
    const secs = config.seconds ? ':' + pad(d.getSeconds()) : '';
    const ampm = h24 ? '' : (H < 12 ? 'AM' : 'PM');
    const day = d.toLocaleDateString(undefined, { weekday: 'long' });
    const month = MONTHS[d.getMonth()];
    const kanji = KANJI[d.getDay()];
    return {
      hh, mm, secs, ampm, day, kanji,
      kanjiDay: kanji + '曜日',
      hhPad: hh.padStart(2, '0'),
      hm: `${hh}:${mm}`,
      time: `${hh}:${mm}${secs}`,
      timeFull: `${hh}:${mm}${secs}${ampm ? ' ' + ampm : ''}`,
      dayUpper: day.toUpperCase(),
      dayShort: day.slice(0, 3).toUpperCase(),
      dayMonthFull: `${d.getDate()} ${d.toLocaleDateString(undefined, { month: 'long' }).toUpperCase()}`,
      timePad: `${hh.padStart(2, '0')}:${mm}${secs}${ampm ? ' ' + ampm : ''}`,
      greetWord: H < 5 ? 'night' : H < 12 ? 'morning' : H < 17 ? 'afternoon' : H < 21 ? 'evening' : 'night',
      dayMonth: `${d.getDate()} ${month}`,
      dateShort: `${day}, ${d.getDate()} ${month}`,
      dateLong: `${d.getDate()} ${month} ${d.getFullYear()}`,
    };
  };

  // Sizes a line to span data-fit units, however long its text is.
  const fit = (el) => {
    el.style.fontSize = '';
    const width = el.getBoundingClientRect().width, size = parseFloat(getComputedStyle(el).fontSize);
    const unit = parseFloat(getComputedStyle(stage).paddingLeft) / 7;
    if (width > 0) el.style.fontSize = `calc(var(--u) * ${(size / unit * el.dataset.fit * unit / width).toFixed(2)})`;
  };
  const fitAll = () => stage.querySelectorAll('[data-fit]').forEach(fit);

  const render = () => {
    const now = new Date();
    const values = parts(now);
    for (const el of fields) {
      const text = values[el.dataset.k] ?? '';
      if (el.textContent !== text) {
        el.textContent = text;
        if (el.dataset.fit) fit(el);
      }
    }
    if (hands.h) {
      const s = now.getSeconds(), m = now.getMinutes() + s / 60, h = (now.getHours() % 12) + m / 60;
      hands.h.setAttribute('transform', `rotate(${h * 30})`);
      hands.m.setAttribute('transform', `rotate(${m * 6})`);
      hands.s.setAttribute('transform', `rotate(${s * 6})`);
      hands.s.style.display = config.seconds ? '' : 'none';
    }
  };

  const tick = () => {
    clearTimeout(timer);
    if (!config) return;
    render();
    timer = setTimeout(tick, 1000 - (Date.now() % 1000) + 15);
  };

  const place = (position, x, y) => {
    const [v, h] = POSITIONS[position] || POSITIONS.center;
    stage.dataset.v = v;
    stage.dataset.h = h;
    stage.style.setProperty('--x', x);
    stage.style.setProperty('--y', y);
  };

  const apply = (next) => {
    config = next;
    if (!config) {
      clearTimeout(timer);
      stage?.classList.remove('on');
      return;
    }
    mount();
    place(config.position, config.x, config.y);
    stage.dataset.align = config.align;
    stage.classList.toggle('editable', !!config.editable);
    stage.classList.toggle('nm', 'UTS Osaka Pulse' in FONTS);
    stage.style.setProperty('--scale', config.scale);
    stage.style.setProperty('--ink', config.color);
    stage.style.setProperty('--lsx', config.spacing + 'em');

    const name = FACES[config.face] ? config.face : 'weekday';
    if (name !== faceName) {
      faceName = name;
      stage.innerHTML = FACES[name];
      fields = [...stage.querySelectorAll('[data-k]')];
      hands = Object.fromEntries([...stage.querySelectorAll('[data-hand]')].map(el => [el.dataset.hand, el]));
    }
    tick();
    // Fade in only once the fonts are in, so the first frame isn't in a fallback font.
    loadFonts().then(() => { if (config) { fitAll(); stage.classList.add('on'); } });
  };

  // ---- dragging (preview only) ------------------------------------------------------------------------------

  function startDrag(e) {
    const face = stage.querySelector('.face');
    if (!config?.editable || !face || e.button !== 0) return;
    e.preventDefault();

    // Where the face sits now, expressed as custom x/y, so switching from a preset doesn't make it jump.
    const padPx = parseFloat(getComputedStyle(stage).paddingLeft) || 0;
    const start = face.getBoundingClientRect();
    const freeW = innerWidth - 2 * padPx - start.width, freeH = innerHeight - 2 * padPx - start.height;
    const clamp = (n) => Math.min(1, Math.max(0, n));
    const toX = (left) => freeW > 0 ? clamp((left - padPx) / freeW) : .5;
    const toY = (top) => freeH > 0 ? clamp((top - padPx) / freeH) : .5;
    let x = toX(start.left), y = toY(start.top);

    stage.classList.add('dragging');
    place('custom', x, y);
    face.setPointerCapture(e.pointerId);

    const move = (m) => {
      x = toX(start.left + m.clientX - e.clientX);
      y = toY(start.top + m.clientY - e.clientY);
      place('custom', x, y);
    };
    const end = () => {
      face.removeEventListener('pointermove', move);
      face.removeEventListener('pointerup', end);
      face.removeEventListener('pointercancel', end);
      stage.classList.remove('dragging');
      webview.postMessage({ clockMoved: { x, y } });
    };
    face.addEventListener('pointermove', move);
    face.addEventListener('pointerup', end);
    face.addEventListener('pointercancel', end);
  }

  webview.addEventListener('message', (e) => {
    const data = e.data;
    if (!data || typeof data !== 'object' || !('clock' in data)) return;
    if (document.documentElement) apply(data.clock);
    else document.addEventListener('DOMContentLoaded', () => apply(data.clock), { once: true });
  });
  webview.postMessage({ clockReady: true });
})();
