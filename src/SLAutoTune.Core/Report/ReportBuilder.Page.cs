namespace SLAutoTune.Core.Report;

/// <summary>The style and the script of report.html: everything is in the file, nothing comes from the network.</summary>
public static partial class ReportBuilder
{
    private const string Css = """
:root{color-scheme:dark;--bg:#0b0f15;--card:#141b24;--in:#0f1620;--line:#243140;--grid:#1f2a37;--text:#dbe4ee;--dim:#8f9bad;--acc:#38d9f5;--good:#4ade80;--bad:#ff7b72;--same:#a9b6c6}
*{box-sizing:border-box}
body{margin:0;padding:2rem 1rem 3rem;color:var(--text);font:15px/1.55 system-ui,"Segoe UI",sans-serif;background:radial-gradient(900px 420px at 8% -8%,rgba(56,217,245,.13),transparent 70%),radial-gradient(900px 520px at 100% 0,rgba(192,132,252,.11),transparent 70%),var(--bg)}
main{max-width:1080px;margin:auto}
header{display:flex;flex-wrap:wrap;gap:.25rem 1.25rem;align-items:baseline;justify-content:space-between;margin-bottom:1rem}
.logo{font-size:1.45rem;font-weight:800;letter-spacing:.09em;color:var(--acc);background:linear-gradient(90deg,#38d9f5,#7c8cff,#c084fc);-webkit-background-clip:text;background-clip:text;-webkit-text-fill-color:transparent}
.meta,.cap{color:var(--dim);font-size:.9rem}.dim{color:var(--dim)}.warn{color:#fbbf24}
h1{font-size:1.45rem;line-height:1.3;margin:.15rem 0 1rem;font-weight:650}
h2{font-size:.95rem;text-transform:uppercase;letter-spacing:.12em;color:var(--acc);margin:2.1rem 0 .6rem;font-weight:650}
p{margin:.6rem 0}ul{margin:.25rem 0;padding-left:1.25rem}li{margin:.2rem 0}
code{background:var(--bg);padding:.1rem .35rem;border-radius:4px;font-size:.88em;overflow-wrap:anywhere}
.card{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:1.1rem 1.3rem;margin:.75rem 0}.scroll{overflow-x:auto}
.hero{position:relative;overflow:hidden;padding:1.4rem 1.5rem 1.3rem}
.hero::before{content:"";position:absolute;inset:0 0 auto 0;height:4px;background:linear-gradient(90deg,#38d9f5,#7c8cff,#c084fc)}
.hero.bad::before{background:var(--bad)}.hero.neutral::before,.hero.info::before{background:#51627a}
.kick{font-size:.8rem;letter-spacing:.12em;text-transform:uppercase;color:var(--dim);font-weight:650}
.tiles{display:grid;grid-template-columns:repeat(auto-fit,minmax(210px,1fr));gap:.75rem;margin:.25rem 0 .5rem}
.tile{background:var(--in);border:1px solid var(--line);border-radius:10px;padding:.8rem 1rem}
.tl{color:var(--dim);font-size:.88rem}.tv{display:flex;align-items:baseline;gap:.5rem;font-size:1.3rem;color:var(--dim);white-space:nowrap}.tv i{font-style:normal;font-size:1rem}
.tv b{font-size:2.1rem;line-height:1.25;color:var(--text);font-weight:700}.td{font-weight:650}.td small{color:var(--dim);font-weight:400;font-size:.85em}
.up{color:var(--good)}.down{color:var(--bad)}.same{color:var(--same)}
.kv{display:grid;grid-template-columns:8.5rem 1fr;gap:.4rem 1rem;margin-top:.9rem}.card>.kv:first-child{margin-top:0}.kv>div:nth-child(odd){color:var(--dim)}
.act{display:flex;flex-wrap:wrap;gap:.6rem;align-items:center;margin-top:1.1rem}.act[hidden]{display:none}
button{font:inherit;font-size:.92rem;color:var(--text);background:#1d2936;border:1px solid #33465b;border-radius:8px;padding:.42rem .95rem;cursor:pointer}button:hover{background:#26364a;border-color:#4a6480}
:focus-visible{outline:2px solid var(--acc);outline-offset:2px;border-radius:6px}#msg{color:var(--dim);font-size:.9rem}
table{border-collapse:collapse;width:100%;font-size:.92rem}th,td{padding:.45rem .6rem;border-bottom:1px solid var(--line);text-align:left;vertical-align:top}tr:last-child>td{border-bottom:0}
th{color:var(--dim);font-weight:600}.n{text-align:right;font-variant-numeric:tabular-nums}
.pill{display:inline-block;padding:.06rem .6rem;border-radius:99px;font-size:.82rem;font-weight:650;white-space:nowrap}td .pill{white-space:normal;border-radius:11px}td:last-child .pill{white-space:nowrap}.nw{white-space:nowrap}
.p-good{background:#17392a;color:var(--good)}.p-bad{background:#43201f;color:var(--bad)}.p-neutral,.p-info{background:#223040;color:#b9c6d5}
details{margin:.6rem 0}summary{cursor:pointer;color:var(--acc);font-weight:600}
.fp{margin-top:.5rem}.fg{margin:.85rem 0 .1rem;font-size:.92rem}
.fr{display:grid;grid-template-columns:minmax(9rem,17rem) 1fr 3.8rem 10rem;gap:0 .9rem;align-items:center;min-height:30px;border-radius:6px}.fr[tabindex]:hover{background:#1a2330}
.fl{padding-left:.6rem}.fx{position:relative;align-self:stretch;min-height:30px}.fx i{position:absolute;display:block}.fv{text-align:right;font-variant-numeric:tabular-nums}
.grid{top:0;bottom:0;width:1px;background:var(--grid)}.zero{top:0;bottom:0;width:1px;background:#64758b}
.wh{top:50%;height:2px;margin-top:-1px;border-radius:2px}.dot{top:50%;width:10px;height:10px;margin:-5px 0 0 -5px;border-radius:50%;box-shadow:0 0 0 2px var(--card)}
.fx .good{background:var(--good)}.fx .bad{background:var(--bad)}.fx .neutral,.fx .info{background:var(--same)}
.ax{min-height:22px}.ax .fx{min-height:22px}.ax span{position:absolute;top:2px;transform:translateX(-50%);font-size:.78rem;color:var(--dim);font-variant-numeric:tabular-nums;white-space:nowrap}
.lg{display:flex;flex-wrap:wrap;gap:.25rem 1.6rem;margin:.6rem 0 .8rem}.lg i{display:inline-block;width:18px;height:3px;border-radius:2px;vertical-align:middle;margin-right:.5rem}
.lc{display:grid;grid-template-columns:2.7rem 1fr;margin-right:.8rem}.ly,.lp{position:relative;height:270px}.lp{cursor:crosshair}
.ly span{position:absolute;right:.55rem;transform:translateY(-50%);font-size:.78rem;color:var(--dim);font-variant-numeric:tabular-nums}
.lp svg{position:absolute;inset:0;width:100%;height:100%;overflow:visible}.lp .g{stroke:var(--grid);stroke-width:1;vector-effect:non-scaling-stroke}
.lp polyline{fill:none;stroke-width:2;stroke-linejoin:round;stroke-linecap:round;vector-effect:non-scaling-stroke}
.st{position:absolute;bottom:.35rem;padding-left:.55rem;font-size:.78rem;color:var(--dim);pointer-events:none;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.cr{position:absolute;top:0;bottom:0;width:1px;background:#a9b6c6;pointer-events:none}.cr[hidden]{display:none}
.lx{position:relative;height:1.6rem}.lx span{position:absolute;top:.25rem;transform:translateX(-50%);font-size:.78rem;color:var(--dim);font-variant-numeric:tabular-nums;white-space:nowrap}
.tip{position:fixed;z-index:9;max-width:23rem;background:#0b0f15;border:1px solid #3a4c61;border-radius:8px;padding:.5rem .75rem;font-size:.86rem;line-height:1.45;pointer-events:none;box-shadow:0 8px 24px rgba(0,0,0,.45)}.tip[hidden]{display:none}
.tip i{display:inline-block;width:14px;height:3px;border-radius:2px;vertical-align:middle;margin-right:.45rem}.tip span{color:var(--dim);margin-left:.45rem}
@media(max-width:720px){.kv{grid-template-columns:1fr;gap:0}.kv>div:nth-child(even){margin-bottom:.55rem}.fr{grid-template-columns:1fr auto auto;padding:.25rem 0}.fl{padding-left:0}.fx{grid-column:1/-1;order:9;min-height:24px}.ax .fl,.ax .fv,.ax .fw,.ax .mi{display:none}.lp,.ly{height:210px}}
@media print{body{print-color-adjust:exact;-webkit-print-color-adjust:exact}.act{display:none}}
""";

    private const string Script = """
(() => {
  const D = JSON.parse(document.getElementById('data').textContent);
  const el = (t, c) => { const e = document.createElement(t); if (c) e.className = c; return e; };

  // Tooltips: every value in them is also in a table on the page.
  const tip = el('div', 'tip'); tip.hidden = true; document.body.append(tip);
  const show = (rows, x, y) => {
    tip.replaceChildren(...rows.map(r => {
      const d = el('div');
      if (r.color) { const i = el('i'); i.style.background = r.color; d.append(i); }
      const v = el(r.strong ? 'b' : 'span'); v.textContent = r.text; if (!r.strong) v.style.marginLeft = 0; d.append(v);
      if (r.note) { const s = el('span'); s.textContent = r.note; d.append(s); }
      return d;
    }));
    tip.hidden = false;
    const b = tip.getBoundingClientRect(), m = 14;
    tip.style.left = Math.max(8, x + m + b.width > innerWidth - 8 ? x - m - b.width : x + m) + 'px';
    tip.style.top = Math.max(8, Math.min(innerHeight - b.height - 8, y - b.height / 2)) + 'px';
  };
  const hide = () => { tip.hidden = true; };
  for (const row of document.querySelectorAll('[data-tip]')) {
    const rows = row.dataset.tip.split('|').map((t, i) => ({ text: t, strong: i === 0 }));
    row.addEventListener('pointermove', e => show(rows, e.clientX, e.clientY));
    row.addEventListener('pointerleave', hide);
    row.addEventListener('focus', () => { const b = row.getBoundingClientRect(); show(rows, b.left + b.width / 3, b.top + b.height / 2); });
    row.addEventListener('blur', hide);
  }

  const plot = document.getElementById('course');
  if (plot && D.course) {
    const cross = plot.querySelector('.cr'), n = D.course.n, lines = [...D.course.lines].reverse();
    let at = -1;
    const mark = (i, x, y) => {
      at = Math.max(0, Math.min(n - 1, i));
      cross.style.left = (at + .5) / n * 100 + '%'; cross.hidden = false;
      show([{ text: 'Second ' + (at + 1) }, ...lines.map(l => ({ color: l.color, strong: true, text: l.v[at].toFixed(1) + ' FPS', note: l.name }))], x, y);
    };
    plot.addEventListener('pointermove', e => { const b = plot.getBoundingClientRect(); mark(Math.floor((e.clientX - b.left) / b.width * n), e.clientX, e.clientY); });
    const off = () => { cross.hidden = true; hide(); };
    plot.addEventListener('pointerleave', off);
    plot.addEventListener('blur', off);
    plot.addEventListener('keydown', e => {
      const step = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
      if (!step) return;
      e.preventDefault();
      const b = plot.getBoundingClientRect();
      mark(at < 0 ? 0 : at + step, b.left + (at + .5) / n * b.width, b.top + b.height / 2);
    });
  }

  // The picture to share, drawn here: 1200 x 630, the size chats and feeds show whole.
  const draw = () => {
    const W = 1200, H = 630, M = 64, c = el('canvas'); c.width = W; c.height = H;
    const x = c.getContext('2d'), sans = 'system-ui, "Segoe UI", sans-serif';
    const font = (weight, size) => { x.font = weight + ' ' + size + 'px ' + sans; };
    const brand = (a, b) => { const g = x.createLinearGradient(a, 0, b, 0); g.addColorStop(0, '#38d9f5'); g.addColorStop(.5, '#7c8cff'); g.addColorStop(1, '#c084fc'); return g; };
    const text = (t, px, py, color, align) => { x.fillStyle = color; x.textAlign = align || 'left'; x.fillText(t, px, py); };
    const fit = (t, weight, size, width) => { do font(weight, size); while (x.measureText(t).width > width && (size -= 1) > 13); return size; };
    x.fillStyle = '#0b0f15'; x.fillRect(0, 0, W, H);
    for (const [gx, gy, rgb] of [[120, 20, '56,217,245'], [1110, 610, '192,132,252']]) {
      const g = x.createRadialGradient(gx, gy, 0, gx, gy, 640); g.addColorStop(0, 'rgba(' + rgb + ',.20)'); g.addColorStop(1, 'rgba(' + rgb + ',0)');
      x.fillStyle = g; x.fillRect(0, 0, W, H);
    }
    x.fillStyle = brand(0, W); x.fillRect(0, 0, W, 8);
    font(800, 34); text('SCPSL AUTO-TUNE', M, 84, brand(M, M + x.measureText('SCPSL AUTO-TUNE').width));
    font(500, 24); text(D.title + (D.date ? '  \u00b7  ' + D.date : ''), W - M, 82, '#8f9bad', 'right');

    if (D.big || !D.metrics) {
      font(750, 72); text(D.big || D.title, M, 270, '#f4f7fb');
      fit(D.headline, 500, 32, W - 2 * M); text(D.headline, M, 332, '#c3ccd8');
    } else {
      const col = (W - 2 * M - 56) / 2;
      D.metrics.forEach((m, i) => {
        const left = M + i * (col + 56), worst = m.pct.startsWith('+') ? '#f4f7fb' : '#c3ccd8';
        font(750, i ? 112 : 136); text(m.pct, left - 4, 236, i ? worst : m.pct.startsWith('+') ? brand(left, left + x.measureText(m.pct).width) : worst);
        font(550, 28); text(i ? m.name : 'average FPS', left, 280, '#8f9bad');
        const top = Math.max(m.before, m.after), room = col - 116;
        [[D.before, m.before, '#737f91'], [D.after, m.after, null]].forEach(([name, value, color], k) => {
          const y = 340 + k * 74, w = Math.max(10, room * value / top);
          font(500, 22); text(name, left, y - 10, '#c3ccd8');
          x.fillStyle = color || brand(left, left + room);
          x.beginPath(); if (x.roundRect) x.roundRect(left, y, w, 24, [0, 6, 6, 0]); else x.rect(left, y, w, 24); x.fill();
          font(700, 28); text(value.toFixed(1), left + w + 14, y + 22, '#f4f7fb');
        });
      });
    }
    x.fillStyle = '#243140'; x.fillRect(M, 512, W - 2 * M, 1);
    font(500, 21); const url = x.measureText(D.url).width; text(D.url, W - M, 556, '#8f9bad', 'right');
    if (D.pc) { fit(D.pc, 650, 28, W - 2 * M - url - 40); text(D.pc, M, 556, '#f4f7fb'); }
    fit(D.config, 500, 22, W - 2 * M); text(D.config, M, 594, '#c3ccd8');
    return c;
  };

  const act = document.getElementById('act');
  if (act) {
    act.hidden = false;
    const msg = document.getElementById('msg');
    const say = t => { msg.textContent = t; clearTimeout(say.timer); say.timer = setTimeout(() => { msg.textContent = ''; }, 6000); };
    const blob = () => new Promise((ok, no) => draw().toBlob(b => b ? ok(b) : no(new Error('no picture')), 'image/png'));
    document.getElementById('save').addEventListener('click', async () => {
      try {
        const a = el('a'); a.href = URL.createObjectURL(await blob()); a.download = D.file + '.png';
        document.body.append(a); a.click(); a.remove(); setTimeout(() => URL.revokeObjectURL(a.href), 10000);
        say('Saved to your downloads.');
      } catch { say('The browser could not save the picture.'); }
    });
    document.getElementById('copy').addEventListener('click', async () => {
      try { await navigator.clipboard.write([new ClipboardItem({ 'image/png': blob() })]); say('Copied: paste it into a chat.'); }
      catch { say('This browser does not let a page copy pictures: use Save as a picture.'); }
    });
    document.getElementById('ctext').addEventListener('click', async () => {
      try { await navigator.clipboard.writeText(D.text); say('Copied: paste it into a chat.'); }
      catch { say('This browser does not let a page copy text.'); }
    });
  }
  if (location.hash === '#picture') document.body.replaceChildren(draw());
})();
""";
}
