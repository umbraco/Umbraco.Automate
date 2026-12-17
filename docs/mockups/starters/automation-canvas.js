// Lays out a drawn automation canvas the way React Flow would, so mockups only state positions
// and connections:
//
// - .ua-canvas__viewport[data-x][data-y][data-zoom]   pan and zoom, like React Flow's viewport
// - .ua-node[id][data-x][data-y]                      a node's flow position (its top-left corner,
//                                                     or top-right in a right-to-left document)
// - .ua-handle[data-handle]                           a handle; side from its class: --top, --bottom,
//                                                     --start (inline start) or --end (inline end)
// - <path data-from="node:handle" data-to="node[:handle]" data-label="...">
//                                                     a line, drawn as a smoothstep path (rounded
//                                                     orthogonal corners, radius 5) like getSmoothStepPath
//
// Drawn from: React Flow 12 getSmoothStepPath (offset 20, border radius 5) and the canvas's own
// AutomationEdge.tsx (plain HTML label at the path's centre).

const OFFSET = 20;
const RADIUS = 5;

function sideOf(handle, rtl) {
	const c = handle.classList;
	if (c.contains('ua-handle--top')) return { x: 0, y: -1 };
	if (c.contains('ua-handle--bottom')) return { x: 0, y: 1 };
	if (c.contains('ua-handle--start')) return { x: rtl ? 1 : -1, y: 0 };
	return { x: rtl ? -1 : 1, y: 0 };
}

function centre(el, origin, zoom) {
	const r = el.getBoundingClientRect();
	return { x: (r.left + r.width / 2 - origin.left) / zoom, y: (r.top + r.height / 2 - origin.top) / zoom };
}

// Orthogonal route between two handles, in the spirit of getSmoothStepPath.
function route(s, sd, t, td) {
	const s0 = { x: s.x + sd.x * OFFSET, y: s.y + sd.y * OFFSET };
	const t0 = { x: t.x + td.x * OFFSET, y: t.y + td.y * OFFSET };
	if (sd.x !== 0 && td.x !== 0) {
		// side to side
		const forward = (t0.x - s0.x) * sd.x >= 0;
		if (forward) {
			const midX = (s.x + t.x) / 2;
			return [s, { x: midX, y: s.y }, { x: midX, y: t.y }, t];
		}
		const midY = (s.y + t.y) / 2;
		return [s, s0, { x: s0.x, y: midY }, { x: t0.x, y: midY }, t0, t];
	}
	if (sd.y !== 0 && td.y !== 0) {
		// top to bottom
		const midY = (s.y + t.y) / 2;
		return [s, { x: s.x, y: midY }, { x: t.x, y: midY }, t];
	}
	if (sd.x !== 0) {
		// side out, into a top or bottom
		if ((t.x - s0.x) * sd.x >= 0) return [s, { x: t.x, y: s.y }, t];
		return [s, s0, { x: s0.x, y: t0.y }, { x: t.x, y: t0.y }, t];
	}
	// top or bottom out, into a side
	if ((t.y - s0.y) * sd.y >= 0) return [s, { x: s.x, y: t.y }, t];
	return [s, s0, { x: t0.x, y: s0.y }, { x: t0.x, y: t.y }, t];
}

function toPath(points) {
	const pts = points.filter((p, i) => i === 0 || p.x !== points[i - 1].x || p.y !== points[i - 1].y);
	let d = `M${pts[0].x} ${pts[0].y}`;
	for (let i = 1; i < pts.length - 1; i++) {
		const [a, b, c] = [pts[i - 1], pts[i], pts[i + 1]];
		const r = Math.min(RADIUS, Math.hypot(b.x - a.x, b.y - a.y) / 2, Math.hypot(c.x - b.x, c.y - b.y) / 2);
		const ux = Math.sign(b.x - a.x), uy = Math.sign(b.y - a.y);
		const vx = Math.sign(c.x - b.x), vy = Math.sign(c.y - b.y);
		d += ` L${b.x - ux * r} ${b.y - uy * r} Q${b.x} ${b.y} ${b.x + vx * r} ${b.y + vy * r}`;
	}
	const last = pts[pts.length - 1];
	return `${d} L${last.x} ${last.y}`;
}

function midpoint(points) {
	// Centre of the path's length, where React Flow puts the label.
	const lengths = points.slice(1).map((p, i) => Math.hypot(p.x - points[i].x, p.y - points[i].y));
	let half = lengths.reduce((a, b) => a + b, 0) / 2;
	for (let i = 0; i < lengths.length; i++) {
		if (half <= lengths[i]) {
			const f = lengths[i] ? half / lengths[i] : 0;
			return { x: points[i].x + (points[i + 1].x - points[i].x) * f, y: points[i].y + (points[i + 1].y - points[i].y) * f };
		}
		half -= lengths[i];
	}
	return points[0];
}

function findHandle(viewport, ref, fallbackClass) {
	const [nodeId, handleId] = ref.split(':');
	const node = viewport.querySelector(`#${CSS.escape(nodeId)}`);
	if (!node) return null;
	if (handleId) return node.querySelector(`.ua-handle[data-handle="${CSS.escape(handleId)}"]`);
	return node.querySelector(`.ua-handle.${fallbackClass}`);
}

function draw() {
	const rtl = document.documentElement.dir === 'rtl';
	for (const viewport of document.querySelectorAll('.ua-canvas__viewport')) {
		const zoom = Number(viewport.dataset.zoom ?? 1);
		const tx = Number(viewport.dataset.x ?? 0);
		const ty = Number(viewport.dataset.y ?? 0);
		viewport.style.transform = `translate(${rtl ? -tx : tx}px, ${ty}px) scale(${zoom})`;

		for (const node of viewport.querySelectorAll('.ua-node[data-x]')) {
			node.style.insetInlineStart = `${node.dataset.x}px`;
			node.style.top = `${node.dataset.y}px`;
		}

		const origin = viewport.getBoundingClientRect();
		viewport.querySelectorAll('.ua-edge__label').forEach((l) => l.remove());
		for (const path of viewport.querySelectorAll('.ua-canvas__edges path[data-from]')) {
			const from = findHandle(viewport, path.dataset.from, 'ua-handle--source');
			const to = findHandle(viewport, path.dataset.to, 'ua-handle--target');
			if (!from || !to) {
				console.warn(`Mockup line ${path.dataset.from} -> ${path.dataset.to} has no handle`);
				continue;
			}
			const points = route(centre(from, origin, zoom), sideOf(from, rtl), centre(to, origin, zoom), sideOf(to, rtl));
			path.setAttribute('d', toPath(points));
			if (path.dataset.label) {
				const m = midpoint(points);
				const label = document.createElement('div');
				label.className = 'ua-edge__label';
				label.textContent = path.dataset.label;
				label.style.left = `${m.x}px`;
				label.style.top = `${m.y}px`;
				viewport.append(label);
			}
		}
	}
}

await customElements.whenDefined('uui-icon');
draw();
// Icons and fonts settle node sizes after the first pass; draw again once they have.
await document.fonts.ready;
setTimeout(draw, 600);
