// FilmSense SDK Playground: the page. Every action calls the local server (Program.cs), which uses the SDK and answers
// with the whole state; the page redraws from it.
"use strict";
const $ = id => document.getElementById(id);
let state = null;

// ---- the badge: the SDK only works while it is on screen ------------------------------------------------------------
function badgeVisible() {
  const el = $("fs-badge");
  if (!el) return false;
  const r = el.getBoundingClientRect(), cs = getComputedStyle(el);
  if (cs.display === "none" || cs.visibility !== "visible" || parseFloat(cs.opacity) < 0.99) return false;
  if (r.width < 140 || r.height < 24 || r.left < 0 || r.top < 0 || r.right > innerWidth || r.bottom > innerHeight) return false;
  const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
  return !!hit && el.contains(hit);
}

async function call(method, url, body) {
  const headers = { "X-FS-Badge": badgeVisible() ? "visible" : "hidden" };
  const opts = { method, headers };
  if (body instanceof File) { opts.body = body; }
  else if (body !== undefined) { headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }
  const r = await fetch(url, opts);
  return r.json();
}

async function act(url, body, busyText) {
  setBusy(busyText);
  try { render(await call("POST", url, body)); }
  catch (e) { showError(String(e)); }
  finally { setBusy(null); }
}

function setBusy(text) {
  document.body.classList.toggle("busy", !!text);
  document.querySelectorAll("button").forEach(b => b.disabled = !!text);
  if (text) $("fitInfo").textContent = text;
}

function showError(msg) {
  const e = $("error");
  e.textContent = msg || "";
  e.classList.toggle("hidden", !msg);
}

const fmt = v => (typeof v !== "number" || !isFinite(v)) ? "–" : String(Number(v.toPrecision(6)));
const esc = s => String(s ?? "").replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));

// ---- drawing the state -------------------------------------------------------------------------------------------------
function render(s) {
  state = s;
  showError(s.error);

  const lic = $("license");
  if (s.license) { lic.textContent = `License ${s.license.id} · ${s.license.licensee}${s.license.expires ? " · until " + s.license.expires : ""}`; lic.className = "chip ok"; }
  else { lic.textContent = "No license found"; lic.className = "chip bad"; }

  const m = s.measurement;
  $("dataInfo").textContent = m ? `${m.name}: ${m.wavelengths.length} wavelengths (${fmt(m.wavelengths[0])}–${fmt(m.wavelengths[m.wavelengths.length - 1])} nm), angle${m.angles.length > 1 ? "s" : ""} ${m.angles.map(a => fmt(a) + "°").join(", ")}` : "No measurement open.";
  const angleSel = $("angleSel");
  const angles = m ? m.angles : [];
  if (angleSel.options.length !== angles.length) angleSel.innerHTML = angles.map((a, i) => `<option value="${i}">${fmt(a)}°</option>`).join("");

  $("rmse").textContent = s.rmse == null ? "–" : s.rmse.toFixed(3);
  $("digits").value = String(s.digits);
  $("diagram").innerHTML = s.svg || "";
  $("text").textContent = s.text || "";

  renderLayers(s.model);
  renderFit(s);
  drawChart();
}

function renderLayers(model) {
  const box = $("layers"), where = $("where");
  if (!model) { box.innerHTML = ""; $("globals").innerHTML = ""; return; }

  // where a new layer goes
  const films = model.layers.filter(l => !l.isSubstrate && !l.isRoughness).length;
  const keep = where.value;
  where.innerHTML = `<option value="top">on top</option>` +
    Array.from({ length: films }, (_, i) => `<option value="${i + 1}">as layer ${i + 1}</option>`).join("") +
    `<option value="back">on the back</option>`;
  if ([...where.options].some(o => o.value === keep)) where.value = keep;

  const all = [...model.layers, ...model.backside];
  box.innerHTML = all.map(l => {
    const sub = l.isSubstrate ? "Substrate" : l.isRoughness ? "Roughness" : l.isBackside ? `Back ${-l.number}` : `Layer ${l.number}`;
    const thick = l.isSubstrate ? "" :
      `<span class="param${l.fitThickness ? " fit" : ""}">d <input type="number" step="any" value="${fmt(l.thickness)}" data-key="${esc(l.thicknessKey)}"> nm
         <input type="checkbox" title="fit" ${l.fitThickness ? "checked" : ""} data-fit="${esc(l.thicknessKey)}"></span>`;
    const grade = (l.isSubstrate || l.isRoughness || l.isBackside) ? "" :
      `<button class="small" data-grade="${l.number}" title="${l.isGraded ? "Make uniform" : "Grade the index with depth (5%)"}">${l.isGraded ? "ungrade" : "grade"}</button>`;
    const remove = l.isSubstrate ? "" : `<button class="x" title="Remove" data-remove="${l.number}">×</button>`;
    const params = l.parameters.map(p =>
      `<span class="param${p.fit ? " fit" : ""}" title="${esc(p.key)}${p.unit ? " (" + esc(p.unit) + ")" : ""}">${esc(p.name)}
         <input type="number" step="any" value="${fmt(p.value)}" data-key="${esc(p.key)}">
         <input type="checkbox" title="fit" ${p.fit ? "checked" : ""} data-fit="${esc(p.key)}"></span>`).join("");
    return `<div class="layer"><div class="layer-head">
        <span class="stripe" style="background:${esc(l.color)}"></span>
        <span class="layer-title" data-rename="${l.number}" title="Double-click to rename"><span class="sub">${sub} ·</span>${esc(l.name)}
          <span class="dim small">${esc(l.materialKind)}</span></span>
        ${thick} ${grade} ${remove}</div>
        ${params ? `<div class="params">${params}</div>` : ""}</div>`;
  }).join("");

  $("globals").innerHTML = model.globals.length === 0 ? "" :
    `<div class="layer"><div class="sub dim small">Model-wide</div><div class="params">` + model.globals.map(p =>
      `<span class="param${p.fit ? " fit" : ""}" title="${esc(p.key)}">${esc(p.name)}
         <input type="number" step="any" value="${fmt(p.value)}" data-key="${esc(p.key)}">
         <input type="checkbox" title="fit" ${p.fit ? "checked" : ""} data-fit="${esc(p.key)}"></span>`).join("") + `</div></div>`;

  $("roughOn").checked = model.hasRoughness;
  document.querySelectorAll("[data-option]").forEach(cb => cb.checked = !!model.options[cb.dataset.option]);
}

function renderFit(s) {
  const t = $("fitTable");
  if (s.ai) $("fitInfo").textContent = `AI fit: ${s.ai.structure}, ${s.ai.thickness} on ${s.ai.substrate}, RMSE ${s.ai.rmse.toFixed(3)} (${s.ai.seconds.toFixed(1)} s)` +
    (s.ai.metalSubstrateSuspected ? " Check the substrate: it may be a metal." : "") +
    (s.ai.otherPossibleSubstrate ? ` The substrate could also be ${s.ai.otherPossibleSubstrate}: choose it and run the AI fit again.` : "");
  else if (s.fit) $("fitInfo").textContent = `Last fit: RMSE ${s.fit.rmse.toFixed(3)} in ${s.fit.seconds.toFixed(2)} s`;
  else $("fitInfo").textContent = s.model && s.measurement ? "Tick the parameters to fit, then Fit." : "";
  t.innerHTML = !s.fit ? "" : `<tr><th>Parameter</th><th>Value</th><th>± error (90%)</th></tr>` +
    s.fit.parameters.map(p => `<tr><td>${esc(p.key)}</td><td>${fmt(p.value)}</td><td>${fmt(p.error)}</td></tr>`).join("");
}

// ---- N, C, S plot ------------------------------------------------------------------------------------------------------
async function drawChart() {
  const box = $("chart");
  if (!state || !state.measurement || !state.model) { box.innerHTML = ""; return; }
  const d = await call("GET", `/api/curves?angle=${$("angleSel").value || 0}`);
  if (!d.wavelengths) { box.innerHTML = d.error ? `<div class="dim small">${esc(d.error)}</div>` : ""; return; }
  const W = 600, H = 300, L = 46, R = 12, T = 12, B = 34;
  const wl = d.wavelengths, series = ["n", "c", "s"];   // N, C, S (JSON names are lower case)
  const vals = series.flatMap(k => [...d.measured[k], ...d.model[k]]).filter(isFinite);
  let lo = Math.min(...vals), hi = Math.max(...vals);
  const pad = (hi - lo) * 0.08 || 0.1; lo -= pad; hi += pad;
  const x0 = Math.min(...wl), x1 = Math.max(...wl);
  const X = w => L + (w - x0) / (x1 - x0 || 1) * (W - L - R);
  const Y = v => T + (hi - v) / (hi - lo) * (H - T - B);
  const color = { n: "var(--n)", c: "var(--c)", s: "var(--s)" };
  let g = "";
  for (let i = 0; i <= 4; i++) {
    const v = lo + (hi - lo) * i / 4, y = Y(v);
    g += `<line x1="${L}" x2="${W - R}" y1="${y}" y2="${y}" stroke="#333"/><text x="${L - 6}" y="${y + 4}" text-anchor="end" fill="#9b9b9b" font-size="11">${v.toFixed(2)}</text>`;
  }
  for (const w of wl) g += `<text x="${X(w)}" y="${H - 14}" text-anchor="middle" fill="#9b9b9b" font-size="11">${Math.round(w)}</text>`;
  g += `<text x="${(L + W - R) / 2}" y="${H - 1}" text-anchor="middle" fill="#9b9b9b" font-size="11">wavelength (nm) · ${fmt(d.angle)}°</text>`;
  for (const k of series) {
    g += `<polyline fill="none" stroke="${color[k]}" stroke-width="2" points="${wl.map((w, i) => `${X(w)},${Y(d.model[k][i])}`).join(" ")}"/>`;
    g += wl.map((w, i) => `<circle cx="${X(w)}" cy="${Y(d.measured[k][i])}" r="4" fill="none" stroke="${color[k]}" stroke-width="1.8"/>`).join("");
  }
  box.innerHTML = `<svg viewBox="0 0 ${W} ${H}">${g}</svg>`;
}

// ---- the add-layer form ------------------------------------------------------------------------------------------------
const kindFields = {
  library: `<label class="lbl span2">Material<input id="f_library" list="libList" placeholder="e.g. SiO2 (Thermal - Herzinger)"></label>`,
  cauchy: num("a", "A", 1.46) + num("b", "B", 0.003) + num("c", "C", 0) + num("kAmp", "kAmp", 0),
  cauchyfs: num("n633", "n633", 1.45) + num("nSlope", "nSlope", 0.01) + num("k633", "k633", 0),
  tl: num("einf", "ε∞", 1) + num("amp", "Amp", 100) + num("en", "En (eV)", 3.5) + num("br", "Br (eV)", 1) + num("eg", "Eg (eV)", 1.1),
  gaussian: num("einf", "ε∞", 2) + num("amp", "Amp", 1) + num("en", "En (eV)", 4) + num("br", "Br (eV)", 0.5),
  drude: num("einf", "ε∞", 1) + num("ep", "Ep (eV)", 9) + num("br", "Br (eV)", 0.1),
  ema: `<label class="lbl span2">Material 1<input id="f_library" list="libList" placeholder="host, e.g. SiO2"></label>
        <label class="lbl span2">Material 2 (empty = void)<input id="f_library2" list="libList" placeholder="void"></label>` + num("percent", "% material 2", 20),
};
function num(id, label, v) { return `<label class="lbl">${label}<input id="f_${id}" type="number" step="any" value="${v}"></label>`; }

function showKindFields() {
  const k = $("kind").value;
  $("kindFields").innerHTML = `<div class="grid2">${kindFields[k]}</div>`;
}

function layerSpec() {
  const v = id => { const e = $("f_" + id); return e ? (e.type === "number" ? (e.value === "" ? null : Number(e.value)) : e.value) : null; };
  const where = $("where").value;
  return {
    kind: $("kind").value, library: v("library"), library2: v("library2"),
    a: v("a"), b: v("b"), c: v("c"), kAmp: v("kAmp"), n633: v("n633"), nSlope: v("nSlope"), k633: v("k633"),
    einf: v("einf"), amp: v("amp"), en: v("en"), br: v("br"), eg: v("eg"), ep: v("ep"), percent: v("percent"),
    thickness: Number($("thickness").value), fit: $("fitThickness").checked, name: $("layerName").value,
    position: /^\d+$/.test(where) ? Number(where) : null, backside: where === "back",
  };
}

// ---- events ------------------------------------------------------------------------------------------------------------
function wire() {
  $("kind").onchange = showKindFields;
  $("addLayer").onclick = () => act("/api/layer/add", layerSpec());
  $("newModel").onclick = () => act("/api/model/new", { substrate: $("substrate").value });
  $("usePrebuilt").onclick = () => act("/api/model/new", { prebuilt: $("prebuiltSel").value });
  $("openExample").onclick = () => act("/api/measurement/open", { path: $("exampleSel").value });
  $("openFileBtn").onclick = () => $("dataFile").click();
  $("dataFile").onchange = e => { const f = e.target.files[0]; if (f) act(`/api/measurement/upload?name=${encodeURIComponent(f.name)}`, f); e.target.value = ""; };
  $("openModelBtn").onclick = () => $("modelFile").click();
  $("modelFile").onchange = e => { const f = e.target.files[0]; if (f) act(`/api/model/upload?name=${encodeURIComponent(f.name)}`, f); e.target.value = ""; };
  $("aiFit").onclick = () => act("/api/ai", { substrate: $("aiSubstrate").value }, "AI fit running…");
  $("fit").onclick = () => act("/api/fit", { iterations: Number($("iters").value) || 100 }, "Fitting…");
  $("digits").onchange = () => act("/api/digits", { digits: Number($("digits").value) });
  $("angleSel").onchange = drawChart;
  $("roughOn").onchange = e => act("/api/roughness", { on: e.target.checked, thickness: Number($("roughD").value) });
  document.querySelectorAll("[data-option]").forEach(cb => cb.onchange = () => act("/api/option", { name: cb.dataset.option, on: cb.checked }));

  // layer editor (delegated)
  document.addEventListener("change", e => {
    const t = e.target;
    if (t.dataset.key && t.type === "number") act("/api/param", { key: t.dataset.key, value: Number(t.value) });
    else if (t.dataset.fit) act("/api/param", { key: t.dataset.fit, fit: t.checked });
  });
  document.addEventListener("click", e => {
    const t = e.target.closest("[data-remove],[data-grade]");
    if (!t) return;
    if (t.dataset.remove) act("/api/layer/remove", { number: Number(t.dataset.remove) });
    else {
      const layer = [...state.model.layers].find(l => l.number === Number(t.dataset.grade));
      act("/api/layer/grade", { number: Number(t.dataset.grade), percent: layer && layer.isGraded ? null : 5 });
    }
  });
  document.addEventListener("dblclick", e => {
    const t = e.target.closest("[data-rename]");
    if (!t) return;
    const name = prompt("Layer name", t.textContent.split("·")[1]?.trim().split(/\s{2,}/)[0] || "");
    if (name) act("/api/layer/rename", { number: Number(t.dataset.rename), name });
  });
}

async function start() {
  wire();
  showKindFields();
  const [info, lib, ex] = await Promise.all([call("GET", "/api/info"), call("GET", "/api/library"), call("GET", "/api/examples")]);
  $("version").textContent = `SDK ${info.sdk}`;
  $("prebuiltSel").innerHTML = info.prebuilt.map(n => `<option>${esc(n)}</option>`).join("");
  $("aiSubstrate").innerHTML = info.aiSubstrates.map(n => `<option>${esc(n)}</option>`).join("");
  $("libList").innerHTML = lib.map(m => `<option value="${esc(m.name)}">${esc(m.category)}</option>`).join("");
  $("exampleSel").innerHTML = ex.length ? ex.map(e => `<option value="${esc(e.path)}">${esc(e.name)}</option>`).join("") : `<option value="">(no example files found)</option>`;
  render(await call("GET", "/api/state"));
}
start();
