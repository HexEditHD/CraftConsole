// CYANOTYPE chart primitives — plotted, not illustrated.
// The gauge is a fine arc inside a dashed reference ring, with the value
// set in mono. Values are always real text as well, so colour never
// carries the reading alone.
const NS = 'http://www.w3.org/2000/svg';

function el(tag, attrs = {}) {
  const n = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) n.setAttribute(k, v);
  return n;
}

function cssVar(name) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim();
}

/** Percent → status colour, resolved to a real value so it works as an
 *  SVG presentation attribute (which does not reliably accept var()).
 *  Near-monochrome by intent: plain ink for normal load, and the muted
 *  status hues only once a threshold is actually crossed. */
export function thresholdColor(percent) {
  if (percent >= 88) return cssVar('--bad')  || '#ff6f61';
  if (percent >= 68) return cssVar('--warn') || '#e8b24a';
  return cssVar('--n-700') || '#bed3e5';
}

/** Fine arc gauge inside a dashed reference ring. */
export function gauge(percent, { size = 104, label = '' } = {}) {
  const p = Math.max(0, Math.min(100, percent));
  const c = size / 2;
  const r = c - 8;
  const start = 135, sweep = 270;
  const arcLen = (2 * Math.PI * r) * (sweep / 360);

  const svg = el('svg', { viewBox: `0 0 ${size} ${size}`, width: size, height: size, role: 'img' });

  const polar = (deg, rr) => {
    const rad = (deg - 90) * Math.PI / 180;
    return [c + rr * Math.cos(rad), c + rr * Math.sin(rad)];
  };
  const [x1, y1] = polar(start, r);
  const [x2, y2] = polar(start + sweep, r);
  const d = `M${x1.toFixed(2)},${y1.toFixed(2)} A${r},${r} 0 1 1 ${x2.toFixed(2)},${y2.toFixed(2)}`;

  // Dashed reference ring — the drawn envelope the value is measured into.
  svg.append(el('path', {
    d, fill: 'none', stroke: cssVar('--grid') || '#16395c',
    'stroke-width': 1, 'stroke-dasharray': '2 3',
  }));
  // Solid measured value.
  svg.append(el('path', {
    d, fill: 'none', stroke: thresholdColor(p), 'stroke-width': 2.5,
    'stroke-dasharray': `${(arcLen * p / 100).toFixed(2)} ${arcLen.toFixed(2)}`,
    style: 'transition: stroke-dasharray .2s, stroke .2s',
  }));

  const num = el('text', {
    x: c, y: c, 'text-anchor': 'middle', 'dominant-baseline': 'middle',
    fill: cssVar('--ink') || '#ecf4fb',
    'font-size': '21', 'font-weight': '600',
    'font-family': "'JBMono', ui-monospace, monospace",
  });
  num.textContent = `${Math.round(p)}%`;

  const sub = el('text', {
    x: c, y: c + 18, 'text-anchor': 'middle',
    fill: cssVar('--ink-low') || '#7396b4',
    'font-size': '8.5', 'letter-spacing': '1.4',
    'font-family': "'JBMono', ui-monospace, monospace",
  });
  sub.textContent = label.toUpperCase();

  svg.append(num, sub);
  return svg;
}

/** Compact trend line with an area fill. `values` may contain nulls (gaps).
 *  `max` fixes the top of the scale (e.g. 100 for percent); otherwise the
 *  data's own peak is used. Stretches to its container's width. */
export function sparkline(values, { max, height = 48, color } = {}) {
  const W = 200;
  const stroke = color || cssVar('--n-700') || '#bed3e5';
  const svg = el('svg', {
    viewBox: `0 0 ${W} ${height}`, preserveAspectRatio: 'none',
    width: '100%', height, role: 'img', class: 'sparkline',
  });
  // Dashed baseline keeps an empty/short series looking like a chart, not a hole.
  svg.append(el('line', {
    x1: 0, y1: height - 0.5, x2: W, y2: height - 0.5,
    stroke: cssVar('--grid') || '#16395c', 'stroke-width': 1, 'stroke-dasharray': '2 3',
    'vector-effect': 'non-scaling-stroke',
  }));

  const n = values.length;
  const real = values.filter(v => v != null);
  if (n < 2 || !real.length) return svg;

  const top = (max && max > 0) ? max : (Math.max(...real) || 1);
  const pad = 2;
  const x = i => (i / (n - 1)) * W;
  const y = v => pad + (height - pad * 2) * (1 - Math.min(Math.max(v / top, 0), 1));

  // Split at nulls so a gap is drawn as a gap rather than interpolated across.
  const runs = [];
  let cur = [];
  values.forEach((v, i) => {
    if (v == null) { if (cur.length) runs.push(cur); cur = []; }
    else cur.push([x(i), y(v)]);
  });
  if (cur.length) runs.push(cur);

  for (const run of runs) {
    const pts = run.map(([px, py]) => `${px.toFixed(1)},${py.toFixed(1)}`).join(' ');
    if (run.length > 1) {
      const first = run[0][0].toFixed(1), last = run[run.length - 1][0].toFixed(1);
      svg.append(el('polygon', {
        points: `${first},${height} ${pts} ${last},${height}`,
        fill: stroke, 'fill-opacity': 0.14, stroke: 'none',
      }));
    }
    svg.append(el('polyline', {
      points: pts, fill: 'none', stroke, 'stroke-width': 1.5,
      'stroke-linejoin': 'round', 'vector-effect': 'non-scaling-stroke',
    }));
  }
  return svg;
}
