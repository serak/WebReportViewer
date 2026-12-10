// <rpt-viewer> - embeds a Crystal Report in a page.
//
//   <script type="module" src="/rpt-viewer/assets/rpt-viewer.js"></script>
//   <rpt-viewer report="Sales/Monthly" parameters='{"Year": 2024}' style="height: 80vh"></rpt-viewer>
//
// The server renders the report to PDF; this component prompts for parameters, draws the pages
// with PDF.js, and offers paging, zoom, search, print and export.

const ASSETS = new URL('./', import.meta.url);
const DEFAULT_ENDPOINT = new URL('../', import.meta.url);
const CSS_UNITS = 96 / 72; // PDF points to CSS pixels
const ZOOM_STEPS = [25, 50, 75, 100, 125, 150, 200, 300, 400];
const MAX_CANVAS_PIXELS = 16_777_216;
const PAGE_GAP = 12; // matches the gap and padding of .pages

const LABELS = {
  parameters: 'Parameters',
  refresh: 'Refresh data',
  firstPage: 'First page',
  previousPage: 'Previous page',
  nextPage: 'Next page',
  lastPage: 'Last page',
  page: 'Page',
  of: 'of',
  zoomIn: 'Zoom in',
  zoomOut: 'Zoom out',
  zoom: 'Zoom',
  pageWidth: 'Page width',
  wholePage: 'Whole page',
  search: 'Find in report',
  searchPrevious: 'Previous match',
  searchNext: 'Next match',
  noMatches: 'No matches',
  print: 'Print',
  export: 'Export',
  asPrinted: 'Show pages as printed',
  viewReport: 'View report',
  loading: 'Loading report…',
  rendering: 'Running report…',
  exporting: 'Exporting…',
  retry: 'Try again',
  changeParameters: 'Change parameters',
  close: 'Close',
  details: 'Details',
  required: 'This value is required.',
  from: 'From',
  to: 'To',
  onePerLine: 'One value per line',
  noReport: 'No report selected.',
  missingParameters: 'Enter the report parameters to continue.',
  yes: 'Yes',
  no: 'No',
};

const ICONS = {
  parameters: 'M2 4h12M4 8h8M6 12h4',
  refresh: 'M13.5 8a5.5 5.5 0 1 1-1.6-3.9M13.5 2.5v3h-3',
  first: 'M4 3v10M12 3 6.5 8l5.5 5',
  previous: 'M10.5 3 5 8l5.5 5',
  next: 'M5.5 3 11 8l-5.5 5',
  last: 'M12 3v10M4 3l5.5 5L4 13',
  zoomOut: 'M4 8h8',
  zoomIn: 'M4 8h8M8 4v8',
  up: 'M3.5 10 8 5.5l4.5 4.5',
  down: 'M3.5 6 8 10.5 12.5 6',
  print: 'M4.5 6V2.5h7V6M4.5 11.5h-2V6h11v5.5h-2M4.5 9.5h7v4h-7z',
  export: 'M8 2.5v8M4.5 7.5 8 11l3.5-3.5M3 13.5h10',
  search: 'M7 12a5 5 0 1 0 0-10 5 5 0 0 0 0 10zM14 14l-3.5-3.5',
  contrast: 'M8 2.5a5.5 5.5 0 1 0 0 11 5.5 5.5 0 0 0 0-11zM8 2.5v11M8 5h4.2M8 8h5.5M8 11h4.2',
};

const icon = (name) =>
  `<svg viewBox="0 0 16 16" width="16" height="16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="${ICONS[name]}"/></svg>`;

const STYLE = `
:host {
  --rpt-accent: #2563eb;
  --rpt-surface: #ffffff;
  --rpt-surface-alt: #f1f3f9;
  --rpt-border: #e3e6ef;
  --rpt-text: #161a26;
  --rpt-muted: #6a7187;
  --rpt-canvas: #e7eaf2;
  --rpt-danger: #dc2f45;
  --rpt-radius: 8px;
  --rpt-font: 13px/1.45 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
  display: block;
  height: 640px;
  min-height: 200px;
  color: var(--rpt-text);
  font: var(--rpt-font);
  border: 1px solid var(--rpt-border);
  border-radius: var(--rpt-radius);
  box-sizing: border-box;
  overflow: hidden;
}
:host([hidden]) { display: none; }
* { box-sizing: border-box; }
[hidden] { display: none !important; }
.root {
  --soft: color-mix(in srgb, var(--rpt-accent) 14%, transparent);
  --inner: max(calc(var(--rpt-radius) - 3px), 2px);
  display: flex; flex-direction: column; height: 100%; background: var(--rpt-surface);
  container-type: inline-size;
}
button, select, input, textarea { font: inherit; color: inherit; }
:is(button, select, input, textarea, .viewport):focus-visible { outline: 2px solid var(--rpt-accent); outline-offset: 2px; }

/* Toolbar: segmented groups of controls on one row. */
.toolbar {
  display: flex; align-items: center; gap: 8px; padding: 8px 10px;
  background: var(--rpt-surface); border-bottom: 1px solid var(--rpt-border);
}
.group {
  display: flex; align-items: center; gap: 2px; flex: none; height: 34px; padding: 2px;
  background: var(--rpt-surface-alt); border: 1px solid var(--rpt-border); border-radius: var(--rpt-radius);
}
.group.plain { padding: 0; gap: 6px; background: none; border: 0; }
.spacer { flex: 1 1 auto; }
.tool {
  display: inline-flex; align-items: center; justify-content: center; gap: 6px;
  height: 28px; min-width: 28px; padding: 0 6px;
  border: 0; border-radius: var(--inner); background: none; color: var(--rpt-muted);
  font-weight: 550; white-space: nowrap; cursor: pointer;
}
.tool > span { color: var(--rpt-text); }
.tool:hover:not(:disabled) { background: var(--rpt-surface); color: var(--rpt-text); }
.tool:disabled { opacity: .35; cursor: default; }
.tool[aria-pressed="true"] { background: var(--rpt-surface); color: var(--rpt-accent); box-shadow: 0 1px 2px rgb(16 24 40 / .08); }
.tool[aria-pressed="true"] > span { color: var(--rpt-accent); }
.plain .tool {
  height: 34px; padding: 0 12px; background: var(--rpt-surface); border: 1px solid var(--rpt-border); border-radius: var(--rpt-radius);
}
.plain .tool:hover:not(:disabled) { background: var(--rpt-surface-alt); }
.toolbar input, .toolbar select {
  height: 28px; padding: 0 8px; border: 1px solid transparent; border-radius: var(--inner);
  background: var(--rpt-surface); outline-offset: 0;
}
.toolbar select { cursor: pointer; }
.page-input { width: 48px; text-align: center; -moz-appearance: textfield; }
.page-input::-webkit-inner-spin-button, .page-input::-webkit-outer-spin-button { -webkit-appearance: none; margin: 0; }
.page-count { padding: 0 6px 0 2px; color: var(--rpt-muted); white-space: nowrap; font-variant-numeric: tabular-nums; }
.search { flex: 0 1 auto; min-width: 0; }
.search-box { display: flex; align-items: center; gap: 6px; min-width: 0; padding-left: 8px; color: var(--rpt-muted); }
.toolbar .search-input { width: 160px; min-width: 60px; padding: 0 4px; background: none; border: 0; color: var(--rpt-text); }
.toolbar .search-input:focus-visible { outline: 0; }
.search:focus-within { border-color: var(--rpt-accent); box-shadow: 0 0 0 3px var(--soft); }
.search-status { color: var(--rpt-muted); padding: 0 6px; white-space: nowrap; font-size: 12px; }
.search-status:empty { display: none; }

/* Narrow viewers: labels go first, then search, then zoom, so the toolbar keeps one row. */
@container (max-width: 860px) { .tool > [data-label] { display: none; } .plain .tool { padding: 0 8px; } }
@container (max-width: 680px) { .search { display: none; } }
@container (max-width: 500px) { .zoom { display: none; } .toolbar { gap: 6px; padding: 6px; } }

.menu-wrap { position: relative; }
.menu {
  position: absolute; right: 0; top: 100%; z-index: 20; min-width: 210px; margin-top: 6px; padding: 6px;
  background: var(--rpt-surface); border: 1px solid var(--rpt-border); border-radius: calc(var(--rpt-radius) + 2px);
  box-shadow: 0 1px 2px rgb(16 24 40 / .06), 0 12px 32px rgb(16 24 40 / .16);
}
.menu button {
  display: block; width: 100%; padding: 8px 10px; text-align: left; border: 0; border-radius: var(--inner); background: none; cursor: pointer;
}
.menu button:hover, .menu button:focus-visible { background: var(--soft); color: var(--rpt-accent); outline: 0; }

/* Parameters */
.body { position: relative; display: flex; flex: 1 1 auto; min-height: 0; }
.params {
  flex: 0 0 280px; max-width: 45%; overflow: auto; padding: 16px;
  background: var(--rpt-surface); border-right: 1px solid var(--rpt-border);
}
.params h2 { margin: 0 0 4px; font-size: 15px; font-weight: 650; letter-spacing: -0.01em; }
.params-note { margin: 0 0 14px; color: var(--rpt-muted); }
.fields { margin-top: 12px; }
.field { margin-bottom: 14px; }
.field label, .field .label { display: block; margin-bottom: 5px; font-weight: 600; }
.field .req { color: var(--rpt-danger); }
.field input:not([type="checkbox"]), .field select, .field textarea {
  width: 100%; min-height: 34px; padding: 6px 10px;
  border: 1px solid var(--rpt-border); border-radius: var(--rpt-radius); background: var(--rpt-surface-alt);
}
.field :is(input, select, textarea):focus-visible { outline: 0; border-color: var(--rpt-accent); box-shadow: 0 0 0 3px var(--soft); }
.field [aria-invalid="true"] { border-color: var(--rpt-danger); }
.field input[type="checkbox"] { accent-color: var(--rpt-accent); }
.field textarea { min-height: 72px; resize: vertical; }
.field select[multiple] { min-height: 104px; }
.field .hint { margin-top: 4px; color: var(--rpt-muted); font-size: 12px; }
.field .error { margin-top: 4px; color: var(--rpt-danger); font-size: 12px; }
.range { display: grid; grid-template-columns: auto 1fr; gap: 6px 8px; align-items: center; }
.range span { color: var(--rpt-muted); }
.primary {
  height: 34px; padding: 0 16px; border: 0; border-radius: var(--rpt-radius);
  background: var(--rpt-accent); color: #fff; font-weight: 600; cursor: pointer;
}
.params .primary { width: 100%; margin-top: 4px; }
.primary:hover:not(:disabled) { filter: brightness(1.08); }
.primary:disabled { opacity: .5; cursor: default; }

/* Pages */
.viewport { position: relative; flex: 1 1 auto; min-width: 0; overflow: auto; background: var(--rpt-canvas); }
.pages { display: flex; flex-direction: column; align-items: center; gap: 16px; padding: 16px; width: max-content; min-width: 100%; }
.page { position: relative; flex: none; background: #fff; border-radius: 2px; box-shadow: 0 1px 2px rgb(16 24 40 / .10), 0 6px 20px rgb(16 24 40 / .10); overflow: hidden; }
.page canvas { position: absolute; inset: 0; width: 100%; height: 100%; display: block; }

/* Dark pages (page-theme="dark", or "auto" when the OS is dark): only the on-screen drawing is
   inverted, keeping hues; print and export use the PDF as it is. */
.as-printed-toggle { display: none !important; }
:host([page-theme="dark"]) .as-printed-toggle { display: inline-flex !important; }
:host([page-theme="dark"]) .root:not(.as-printed) .page { background: var(--rpt-page-dark, #1a1a1a); }
:host([page-theme="dark"]) .root:not(.as-printed) .page canvas { filter: var(--rpt-page-filter, invert(.9) hue-rotate(180deg)); }
@media (prefers-color-scheme: dark) {
  :host([page-theme="auto"]) .as-printed-toggle { display: inline-flex !important; }
  :host([page-theme="auto"]) .root:not(.as-printed) .page { background: var(--rpt-page-dark, #1a1a1a); }
  :host([page-theme="auto"]) .root:not(.as-printed) .page canvas { filter: var(--rpt-page-filter, invert(.9) hue-rotate(180deg)); }
}

.textLayer {
  position: absolute; inset: 0; overflow: clip; line-height: 1; text-align: initial; opacity: 1;
  text-size-adjust: none; forced-color-adjust: none; transform-origin: 0 0; z-index: 1;
  --min-font-size: 1;
  --text-scale-factor: calc(var(--total-scale-factor) * var(--min-font-size));
  --min-font-size-inv: calc(1 / var(--min-font-size));
}
.textLayer :is(span, br) { color: transparent; position: absolute; white-space: pre; cursor: text; transform-origin: 0% 0%; }
.textLayer > :not(.markedContent), .textLayer .markedContent span:not(.markedContent) {
  --font-height: 0; --scale-x: 1; --rotate: 0deg;
  font-size: calc(var(--text-scale-factor) * var(--font-height));
  transform: rotate(var(--rotate)) scaleX(var(--scale-x)) scale(var(--min-font-size-inv));
}
.textLayer .markedContent { display: contents; }
.textLayer ::selection { background: rgb(37 99 235 / .3); color: transparent; }
.textLayer mark { position: static; margin: -1px; padding: 1px; border-radius: 2px; background: rgb(250 204 21 / .5); color: transparent; }
.textLayer .endOfContent { display: block; position: absolute; inset: 100% 0 0; z-index: 0; cursor: default; user-select: none; }

/* Messages */
.overlay {
  position: absolute; inset: 0; z-index: 10; display: flex; align-items: center; justify-content: center; padding: 24px;
  background: color-mix(in srgb, var(--rpt-canvas) 85%, transparent);
}
.message {
  max-width: 520px; padding: 22px 26px; text-align: center;
  background: var(--rpt-surface); border: 1px solid var(--rpt-border); border-radius: calc(var(--rpt-radius) + 2px);
  box-shadow: 0 1px 2px rgb(16 24 40 / .06), 0 12px 32px rgb(16 24 40 / .12);
}
.message.error { border-color: color-mix(in srgb, var(--rpt-danger) 50%, var(--rpt-border)); }
.message.error > p:first-of-type { color: var(--rpt-danger); font-weight: 600; }
.message p { margin: 0 0 12px; }
.message .actions { display: flex; flex-wrap: wrap; gap: 8px; justify-content: center; }
.secondary {
  height: 34px; padding: 0 16px; border: 1px solid var(--rpt-border); border-radius: var(--rpt-radius);
  background: var(--rpt-surface); font-weight: 600; cursor: pointer;
}
.secondary:hover { background: var(--rpt-surface-alt); }
.message details { margin: 0 0 12px; text-align: left; color: var(--rpt-muted); }
.message pre { max-height: 180px; overflow: auto; margin: 6px 0 0; padding: 10px; white-space: pre-wrap; word-break: break-word; font-size: 12px; background: var(--rpt-surface-alt); border-radius: var(--inner); }
.spinner {
  width: 26px; height: 26px; margin: 0 auto 12px; border: 3px solid var(--rpt-border); border-top-color: var(--rpt-accent); border-radius: 50%;
  animation: spin .8s linear infinite;
}
@keyframes spin { to { transform: rotate(360deg); } }
@media (prefers-reduced-motion: reduce) { .spinner { animation-duration: 3s; } }

.toast {
  position: absolute; left: 50%; bottom: 16px; z-index: 30; transform: translateX(-50%); max-width: 80%;
  padding: 8px 14px; border-radius: var(--rpt-radius); background: var(--rpt-text); color: var(--rpt-surface);
  font-weight: 550; box-shadow: 0 4px 14px rgb(0 0 0 / .25);
}
.toast.error { background: var(--rpt-danger); color: #fff; }
.print-frame { position: absolute; width: 0; height: 0; border: 0; visibility: hidden; }
`;

const TEMPLATE = document.createElement('template');
TEMPLATE.innerHTML = `
<style>${STYLE}</style>
<div class="root">
  <div class="toolbar" part="toolbar" role="toolbar">
    <div class="group">
      <button class="tool" data-action="parameters" aria-pressed="false" hidden>${icon('parameters')}<span data-label="parameters"></span></button>
      <button class="tool" data-action="refresh">${icon('refresh')}</button>
    </div>
    <div class="group">
      <button class="tool" data-action="first">${icon('first')}</button>
      <button class="tool" data-action="previous">${icon('previous')}</button>
      <input class="page-input" type="number" min="1" step="1" inputmode="numeric">
      <span class="page-count"></span>
      <button class="tool" data-action="next">${icon('next')}</button>
      <button class="tool" data-action="last">${icon('last')}</button>
    </div>
    <div class="group zoom">
      <button class="tool" data-action="zoomOut">${icon('zoomOut')}</button>
      <select class="zoom-select"></select>
      <button class="tool" data-action="zoomIn">${icon('zoomIn')}</button>
      <button class="tool as-printed-toggle" data-action="asPrinted" aria-pressed="false">${icon('contrast')}</button>
    </div>
    <div class="group search" role="search">
      <label class="search-box">${icon('search')}<input class="search-input" type="search"></label>
      <span class="search-status" aria-live="polite"></span>
      <button class="tool" data-action="searchPrevious">${icon('up')}</button>
      <button class="tool" data-action="searchNext">${icon('down')}</button>
    </div>
    <div class="spacer"></div>
    <div class="group plain">
      <button class="tool" data-action="print">${icon('print')}<span data-label="print"></span></button>
      <div class="menu-wrap">
        <button class="tool" data-action="export" aria-haspopup="menu" aria-expanded="false">${icon('export')}<span data-label="export"></span></button>
        <div class="menu" role="menu" hidden></div>
      </div>
    </div>
  </div>
  <div class="body">
    <form class="params" part="parameters" hidden novalidate>
      <h2 data-label="parameters"></h2>
      <p class="params-note" hidden></p>
      <div class="fields"></div>
      <button class="primary" type="submit" data-label="viewReport"></button>
    </form>
    <div class="viewport" part="viewport" tabindex="0"><div class="pages"></div></div>
    <div class="overlay" hidden><div class="message" role="status"></div></div>
    <div class="toast" role="status" hidden></div>
  </div>
</div>`;

let pdfjsPromise;
function loadPdfJs() {
  pdfjsPromise ??= import(new URL('pdfjs/pdf.min.mjs', ASSETS).href).then((lib) => {
    lib.GlobalWorkerOptions.workerSrc = new URL('pdfjs/pdf.worker.min.mjs', ASSETS).href;
    return lib;
  });
  return pdfjsPromise;
}

class RptError extends Error {
  constructor(code, message, detail) {
    super(message);
    this.code = code;
    this.detail = detail;
  }

  static async fromResponse(response) {
    try {
      const body = await response.json();
      if (body && body.code) return new RptError(body.code, body.message || response.statusText, body.detail);
    } catch {
      // Not one of our JSON errors: fall through to a generic message.
    }
    const code = response.status === 401 || response.status === 403 ? 'forbidden' : 'http_' + response.status;
    return new RptError(code, `The server answered ${response.status} ${response.statusText}.`.trim());
  }
}

const el = (tag, props = {}, ...children) => {
  const node = Object.assign(document.createElement(tag), props);
  node.append(...children);
  return node;
};

const isBlank = (value) => value === undefined || value === null || value === '' || (Array.isArray(value) && value.length === 0);

class RptViewer extends HTMLElement {
  static observedAttributes = ['report', 'endpoint', 'parameters', 'zoom'];

  /** Extra request headers (an object, or a function returning one), e.g. an Authorization header. */
  headers = null;

  #root;
  #ui = {};
  #labels = { ...LABELS };
  #parameters = null;
  #generation = 0;
  #loadQueued = false;
  #info = null;
  #fields = [];
  #formValues = null;
  #documentId = null;
  #fileName = 'report.pdf';
  #pdf = null;
  #pdfTask = null;
  #pages = [];
  #pageSize = { width: 612, height: 792 };
  #zoom = 'page-width';
  #scale = 1;
  #current = 1;
  #observer = null;
  #resizer = null;
  #scrollFrame = 0;
  #toastTimer = 0;
  #search = { query: '', text: new Map() };
  #busy = false;

  constructor() {
    super();
    this.#root = this.attachShadow({ mode: 'open' });
    this.#root.append(TEMPLATE.content.cloneNode(true));
    const $ = (selector) => this.#root.querySelector(selector);
    this.#ui = {
      toolbar: $('.toolbar'), params: $('.params'), fields: $('.fields'), note: $('.params-note'),
      viewport: $('.viewport'), pages: $('.pages'), overlay: $('.overlay'), message: $('.message'), toast: $('.toast'),
      pageInput: $('.page-input'), pageCount: $('.page-count'), zoomSelect: $('.zoom-select'),
      searchInput: $('.search-input'), searchStatus: $('.search-status'), menu: $('.menu'),
    };
    this.#applyLabels();
    this.#bind();
  }

  // ---- public API -------------------------------------------------------------------------

  /** Parameter values by name. Scalars, arrays (multiple values) or { from, to } ranges. */
  get parameters() { return this.#parameters; }
  set parameters(value) {
    this.#parameters = value && typeof value === 'object' ? value : null;
    this.#queueLoad();
  }

  /** Overrides for the built-in English texts. */
  get labels() { return this.#labels; }
  set labels(value) {
    this.#labels = { ...LABELS, ...value };
    this.#applyLabels();
  }

  get pageCount() { return this.#pdf ? this.#pdf.numPages : 0; }
  get page() { return this.#current; }
  set page(value) { this.goToPage(value); }

  get zoom() { return this.#zoom; }
  set zoom(value) { this.#setZoom(value); }

  /** How pages look on screen: "light" (as printed), "dark", or "auto" (follow the OS). */
  get pageTheme() { return this.getAttribute('page-theme') ?? 'light'; }
  set pageTheme(value) {
    if (value && value !== 'light') this.setAttribute('page-theme', value);
    else this.removeAttribute('page-theme');
  }

  goToPage(number) {
    const page = this.#pages[Math.min(Math.max(1, Math.round(Number(number)) || 1), this.#pages.length) - 1];
    if (!page) return;
    this.#ui.viewport.scrollTop = page.element.offsetTop - PAGE_GAP;
    // Set now rather than on the scroll event, which arrives a frame later (or much later in a
    // background tab): paging and resizing must never act on a stale page number.
    this.#setCurrent(page.number);
  }

  /** Runs the report again. Pass { data: true } to discard saved data and query the database. */
  refresh({ data = true } = {}) { return this.#render({ refresh: data }); }

  async print() {
    if (!this.#pdf) return;
    try {
      const blob = new Blob([await this.#pdf.getData()], { type: 'application/pdf' });
      this.#root.querySelector('.print-frame')?.remove();
      const frame = el('iframe', { className: 'print-frame', title: this.#labels.print });
      const url = URL.createObjectURL(blob);
      frame.addEventListener('load', () => {
        try {
          frame.contentWindow.focus();
          frame.contentWindow.print();
        } catch {
          window.open(url, '_blank');
        }
      });
      frame.src = url;
      this.#root.querySelector('.body').append(frame);
    } catch (error) {
      this.#toast(error.message, true);
    }
  }

  /** Downloads the report in another format, e.g. "xlsx". */
  async export(format) {
    if (!this.#documentId || this.#busy) return;
    this.#setBusy(true);
    this.#toast(this.#labels.exporting, false, 0);
    try {
      let response;
      try {
        response = await this.#fetch(`documents/${this.#documentId}/export/${encodeURIComponent(format)}`);
      } catch (error) {
        // The server forgot the rendered document (it expires when idle): run it again, once.
        if (error.code !== 'report_not_found') throw error;
        await this.#render({ keepView: true });
        response = await this.#fetch(`documents/${this.#documentId}/export/${encodeURIComponent(format)}`);
      }
      const blob = await response.blob();
      const name = fileNameFrom(response) || this.#fileName.replace(/\.pdf$/i, '') + '.' + format;
      const url = URL.createObjectURL(blob);
      const link = el('a', { href: url, download: name });
      link.click();
      setTimeout(() => URL.revokeObjectURL(url), 60_000);
      this.#hideToast();
    } catch (error) {
      this.#toast(error.message, true);
      this.#emit('rpt-error', { code: error.code || 'error', message: error.message });
    } finally {
      this.#setBusy(false);
    }
  }

  // ---- lifecycle --------------------------------------------------------------------------

  connectedCallback() {
    this.#observer = new IntersectionObserver((entries) => this.#onIntersect(entries), {
      root: this.#ui.viewport, rootMargin: '100% 0px',
    });
    for (const page of this.#pages) this.#observer.observe(page.element);
    this.#resizer = new ResizeObserver(() => this.#layout());
    this.#resizer.observe(this.#ui.viewport);
    document.addEventListener('pointerdown', this.#onOutsidePointer);
    this.#queueLoad();
  }

  disconnectedCallback() {
    this.#generation++;
    document.removeEventListener('pointerdown', this.#onOutsidePointer);
    this.#observer?.disconnect();
    this.#resizer?.disconnect();
    this.#closeDocument();
  }

  attributeChangedCallback(name, oldValue, value) {
    if (oldValue === value) return;
    if (name === 'zoom') this.#setZoom(value);
    else if (name === 'parameters') {
      try {
        this.#parameters = value ? JSON.parse(value) : null;
      } catch {
        console.warn('<rpt-viewer> ignored a "parameters" attribute that is not valid JSON.');
        this.#parameters = null;
      }
      this.#queueLoad();
    } else this.#queueLoad();
  }

  // ---- loading ----------------------------------------------------------------------------

  get #base() {
    const endpoint = this.getAttribute('endpoint');
    if (!endpoint) return DEFAULT_ENDPOINT;
    return new URL(endpoint.endsWith('/') ? endpoint : endpoint + '/', document.baseURI);
  }

  async #extraHeaders() {
    const extra = typeof this.headers === 'function' ? await this.headers() : this.headers;
    return extra || {};
  }

  async #fetch(path, init = {}) {
    const headers = new Headers(init.headers);
    for (const [key, value] of Object.entries(await this.#extraHeaders())) headers.set(key, value);
    let response;
    try {
      response = await fetch(new URL(path, this.#base), { credentials: 'same-origin', ...init, headers });
    } catch (error) {
      throw new RptError('network', 'The report server could not be reached.', String(error));
    }
    if (!response.ok) throw await RptError.fromResponse(response);
    return response;
  }

  #queueLoad() {
    if (this.#loadQueued || !this.isConnected) return;
    this.#loadQueued = true;
    queueMicrotask(() => {
      this.#loadQueued = false;
      if (this.isConnected) this.#load();
    });
  }

  async #load() {
    const generation = ++this.#generation;
    this.#closeDocument();
    this.#info = null;
    this.#formValues = null;
    this.#fields = [];
    this.#ui.fields.replaceChildren();
    this.#showParams(false);
    this.#updateToolbar();

    const report = this.getAttribute('report');
    if (!report) {
      this.#showMessage(this.#labels.noReport);
      return;
    }

    this.#showMessage(this.#labels.loading, { spinner: true });
    try {
      const response = await this.#fetch('info?report=' + encodeURIComponent(report));
      const info = await response.json();
      if (generation !== this.#generation) return;
      this.#info = info;
      this.#buildForm();
      this.#buildExportMenu();
      this.#updateToolbar();

      const missing = this.#fields.filter((f) => f.required && !f.parameter.hasCurrentValue && isBlank(this.#suppliedValue(f.parameter)));
      if (missing.length) {
        this.#hideMessage();
        this.#showParams(true, this.#labels.missingParameters);
        missing[0].focus();
        return;
      }
      await this.#render();
    } catch (error) {
      if (generation === this.#generation) this.#fail(error);
    }
  }

  async #render({ refresh = false, keepView = false } = {}) {
    const report = this.getAttribute('report');
    if (!report || !this.#info) return;
    const generation = ++this.#generation;
    const position = keepView ? this.#current : 1;

    this.#showMessage(this.#labels.rendering, { spinner: true });
    this.#setBusy(true);
    try {
      const body = { report, parameters: this.#requestValues(), refresh };
      const response = await this.#fetch('render', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
      });
      const result = await response.json();
      if (generation !== this.#generation) return;

      const pdfjs = await loadPdfJs();
      const task = pdfjs.getDocument({
        url: new URL(`documents/${result.documentId}/pdf`, this.#base).href,
        httpHeaders: await this.#extraHeaders(),
      });
      const pdf = await task.promise;
      if (generation !== this.#generation) {
        task.destroy();
        return;
      }

      this.#closeDocument();
      this.#pdfTask = task;
      this.#pdf = pdf;
      this.#documentId = result.documentId;
      this.#fileName = result.fileName || 'report.pdf';
      await this.#buildPages();
      if (generation !== this.#generation) return;

      this.#hideMessage();
      this.#updateToolbar();
      this.goToPage(position);
      this.#emit('rpt-load', { report, pageCount: pdf.numPages });
    } catch (error) {
      if (generation !== this.#generation) return;
      if (error.code === 'missing_parameters' && this.#fields.length) {
        this.#hideMessage();
        this.#showParams(true, error.message);
        this.#emit('rpt-error', { code: error.code, message: error.message });
      } else {
        this.#fail(error);
      }
    } finally {
      if (generation === this.#generation) this.#setBusy(false);
    }
  }

  #closeDocument() {
    for (const page of this.#pages) {
      page.renderTask?.cancel();
      this.#observer?.unobserve(page.element);
    }
    this.#pages = [];
    this.#ui.pages.replaceChildren();
    this.#pdfTask?.destroy();
    this.#pdfTask = null;
    this.#pdf = null;
    this.#documentId = null;
    this.#current = 1;
    this.#search.text.clear();
    this.#ui.searchStatus.textContent = '';
  }

  #fail(error) {
    const pdfError = error && !(error instanceof RptError);
    const code = error.code || 'error';
    const message = pdfError ? 'The report could not be displayed.' : error.message;
    const detail = pdfError ? String(error.message || error) : error.detail;
    // A failed run must not trap the user: let them change the parameters (or just close the box)
    // instead of only retrying the same values.
    const dismiss = this.#fields.length
      ? { label: this.#labels.changeParameters, run: () => { this.#hideMessage(); this.#showParams(true, message); } }
      : { label: this.#labels.close, run: () => this.#hideMessage() };
    this.#showMessage(message, { error: true, detail, retry: () => (this.#info ? this.#render() : this.#load()), dismiss });
    this.#emit('rpt-error', { code, message });
  }

  // ---- parameters -------------------------------------------------------------------------

  #suppliedValue(parameter) {
    const supplied = this.#parameters || {};
    const wanted = [parameter.key.toLowerCase(), parameter.name.toLowerCase()];
    for (const [key, value] of Object.entries(supplied)) {
      if (wanted.includes(key.toLowerCase())) return value;
    }
    return undefined;
  }

  /** What to send: everything in the form once the user used it, else only the supplied values. */
  #requestValues() {
    if (this.#formValues) return this.#formValues;
    const values = {};
    for (const [key, value] of Object.entries(this.#parameters || {})) {
      if (value !== undefined) values[key] = value;
    }
    return values;
  }

  #buildForm() {
    this.#fields = this.#info.parameters.map((parameter) => createField(parameter, this.#labels, this.#initialValue(parameter)));
    this.#ui.fields.replaceChildren(...this.#fields.map((f) => f.element));
  }

  #initialValue(parameter) {
    const supplied = this.#suppliedValue(parameter);
    if (supplied !== undefined) return supplied;
    if (!parameter.hasCurrentValue || !parameter.currentValues.length) return undefined;
    const values = parameter.currentValues.map((v) => (v.isRange ? { from: v.from, to: v.to } : v.value));
    return parameter.multiple ? values : values[0];
  }

  #submitForm() {
    const values = {};
    let firstInvalid = null;
    for (const field of this.#fields) {
      const value = field.read();
      const invalid = field.required && isBlank(value);
      field.setError(invalid ? this.#labels.required : '');
      if (invalid) firstInvalid ??= field;
      if (!isBlank(value)) values[field.parameter.key] = value;
    }
    if (firstInvalid) {
      firstInvalid.focus();
      return;
    }

    // Values supplied by the page for parameters that are not prompted stay in effect.
    for (const [key, value] of Object.entries(this.#parameters || {})) {
      const prompted = this.#fields.some((f) => [f.parameter.key.toLowerCase(), f.parameter.name.toLowerCase()].includes(key.toLowerCase()));
      if (!prompted && value !== undefined) values[key] = value;
    }

    this.#formValues = values;
    this.#ui.note.hidden = true;
    this.#render();
  }

  #showParams(show, note = '') {
    this.#ui.params.hidden = !show;
    this.#ui.note.textContent = note;
    this.#ui.note.hidden = !note;
    this.#action('parameters').setAttribute('aria-pressed', String(show));
    requestAnimationFrame(() => this.#layout());
  }

  // ---- pages ------------------------------------------------------------------------------

  async #buildPages() {
    const first = await this.#pdf.getPage(1);
    const viewport = first.getViewport({ scale: 1 });
    this.#pageSize = { width: viewport.width, height: viewport.height };
    this.#scale = this.#computeScale();

    this.#pages = [];
    const elements = [];
    for (let number = 1; number <= this.#pdf.numPages; number++) {
      const element = el('div', { className: 'page' });
      element.dataset.page = String(number);
      const page = {
        number, element, proxy: number === 1 ? first : null, size: { ...this.#pageSize },
        visible: false, renderedScale: 0, renderingScale: 0, renderTask: null,
      };
      this.#sizePage(page);
      this.#pages.push(page);
      elements.push(element);
    }
    this.#ui.pages.replaceChildren(...elements);
    for (const page of this.#pages) this.#observer?.observe(page.element);
  }

  #computeScale() {
    const viewport = this.#ui.viewport;
    const { width, height } = this.#pageSize;
    const availableWidth = Math.max(100, viewport.clientWidth - 24);
    if (this.#zoom === 'page-width') return availableWidth / width;
    if (this.#zoom === 'page-fit') return Math.min(availableWidth / width, Math.max(100, viewport.clientHeight - 24) / height);
    return (Number(this.#zoom) / 100) * CSS_UNITS;
  }

  #sizePage(page) {
    page.element.style.width = Math.floor(page.size.width * this.#scale) + 'px';
    page.element.style.height = Math.floor(page.size.height * this.#scale) + 'px';
    page.element.style.setProperty('--total-scale-factor', String(this.#scale));
    page.element.style.setProperty('--scale-factor', String(this.#scale));
  }

  #layout() {
    if (!this.#pdf) return;
    const scale = this.#computeScale();
    if (Math.abs(scale - this.#scale) < 0.001) return;

    // Keep the reader where they are: remember how far into which page the view is scrolled,
    // measured from the live layout, and restore that after the pages change size.
    const viewport = this.#ui.viewport;
    const anchor = this.#pages[this.#mostVisiblePage() - 1];
    const offset = anchor ? (viewport.scrollTop - anchor.element.offsetTop) / anchor.element.offsetHeight : 0;

    this.#scale = scale;
    for (const page of this.#pages) this.#sizePage(page);
    if (anchor) viewport.scrollTop = anchor.element.offsetTop + offset * anchor.element.offsetHeight;
    for (const page of this.#pages) if (page.visible) this.#renderPage(page);
    this.#updateToolbar();
  }

  /** The page that shows the largest share of itself; the first one when several are fully visible. */
  #mostVisiblePage() {
    const viewport = this.#ui.viewport;
    const top = viewport.scrollTop;
    const bottom = top + viewport.clientHeight;
    let best = this.#current;
    let bestShare = 0;
    for (const page of this.#pages) {
      const pageTop = page.element.offsetTop;
      const height = page.element.offsetHeight;
      if (pageTop + height <= top) continue;
      if (pageTop >= bottom) break;
      const share = (Math.min(bottom, pageTop + height) - Math.max(top, pageTop)) / height;
      if (share > bestShare + 0.001) {
        best = page.number;
        bestShare = share;
      }
    }
    return best;
  }

  #setCurrent(number) {
    if (number === this.#current) return;
    this.#current = number;
    this.#updateToolbar();
    this.#emit('rpt-page', { page: number, pageCount: this.#pages.length });
  }

  #setZoom(value) {
    const zoom = value === 'page-fit' || value === 'page-width' ? value : Number(value);
    if (typeof zoom === 'number' && !(zoom >= 10 && zoom <= 1000)) return;
    this.#zoom = zoom;
    this.#layout();
    this.#updateToolbar();
  }

  #stepZoom(direction) {
    const current = Math.round((this.#scale / CSS_UNITS) * 100);
    const next = direction > 0 ? ZOOM_STEPS.find((z) => z > current + 1) : [...ZOOM_STEPS].reverse().find((z) => z < current - 1);
    if (next) this.#setZoom(next);
  }

  #onIntersect(entries) {
    for (const entry of entries) {
      const page = this.#pages[Number(entry.target.dataset.page) - 1];
      if (!page || page.element !== entry.target) continue;
      page.visible = entry.isIntersecting;
      if (page.visible) this.#renderPage(page);
      else this.#releasePage(page);
    }
  }

  /** Frees the bitmap of a page that scrolled far away, so long reports do not exhaust memory. */
  #releasePage(page) {
    page.renderTask?.cancel();
    page.renderTask = null;
    page.renderedScale = 0;
    page.element.replaceChildren();
  }

  async #renderPage(page) {
    const scale = this.#scale;
    const pdf = this.#pdf;
    if (!pdf || page.renderedScale === scale || page.renderingScale === scale) return;
    page.renderingScale = scale;
    page.renderTask?.cancel();

    try {
      const pdfjs = await loadPdfJs();
      page.proxy ??= await pdf.getPage(page.number);
      if (pdf !== this.#pdf) return;

      const natural = page.proxy.getViewport({ scale: 1 });
      if (natural.width !== page.size.width || natural.height !== page.size.height) {
        page.size = { width: natural.width, height: natural.height };
        this.#sizePage(page);
      }

      const viewport = page.proxy.getViewport({ scale });
      let ratio = window.devicePixelRatio || 1;
      const pixels = viewport.width * viewport.height * ratio * ratio;
      if (pixels > MAX_CANVAS_PIXELS) ratio *= Math.sqrt(MAX_CANVAS_PIXELS / pixels);

      const canvas = el('canvas');
      canvas.width = Math.floor(viewport.width * ratio);
      canvas.height = Math.floor(viewport.height * ratio);
      const task = page.proxy.render({
        canvas, viewport, transform: ratio === 1 ? undefined : [ratio, 0, 0, ratio, 0, 0],
      });
      page.renderTask = task;
      await task.promise;
      if (pdf !== this.#pdf || scale !== this.#scale || !page.visible) return;

      const textLayer = el('div', { className: 'textLayer' });
      page.element.replaceChildren(canvas, textLayer);
      page.renderedScale = scale;

      const text = new pdfjs.TextLayer({ textContentSource: page.proxy.streamTextContent(), container: textLayer, viewport });
      await text.render();
      textLayer.append(el('div', { className: 'endOfContent' }));
      if (this.#search.query) highlight(textLayer, this.#search.query);
    } catch (error) {
      if (error?.name !== 'RenderingCancelledException' && error?.name !== 'AbortException') {
        console.error(`<rpt-viewer> could not draw page ${page.number}.`, error);
      }
    } finally {
      if (page.renderingScale === scale) page.renderingScale = 0;
    }
  }

  #onScroll() {
    if (this.#scrollFrame) return;
    this.#scrollFrame = requestAnimationFrame(() => {
      this.#scrollFrame = 0;
      if (this.#pages.length) this.#setCurrent(this.#mostVisiblePage());
    });
  }

  // ---- search -----------------------------------------------------------------------------

  async #pageText(number) {
    const cache = this.#search.text;
    if (!cache.has(number)) {
      const page = await this.#pdf.getPage(number);
      const content = await page.getTextContent();
      const items = content.items.map((item) => item.str);
      cache.set(number, (items.join('') + '\n' + items.join(' ')).toLowerCase());
    }
    return cache.get(number);
  }

  async #find(direction) {
    const query = this.#ui.searchInput.value.trim().toLowerCase();
    const previous = this.#search.query;
    this.#search.query = query;
    for (const page of this.#pages) {
      const layer = page.element.querySelector('.textLayer');
      if (layer) highlight(layer, query);
    }
    this.#ui.searchStatus.textContent = '';
    if (!query || !this.#pdf) return;

    const pdf = this.#pdf;
    const count = pdf.numPages;
    // A new query starts on the page in view; repeating it moves on to the next page that matches.
    const start = query === previous ? this.#current + direction : this.#current;
    for (let i = 0; i < count; i++) {
      const number = ((((start - 1 + i * direction) % count) + count) % count) + 1;
      const text = await this.#pageText(number);
      if (pdf !== this.#pdf) return;
      if (text.includes(query)) {
        this.goToPage(number);
        this.#ui.searchStatus.textContent = `${this.#labels.page} ${number}`;
        return;
      }
    }
    this.#ui.searchStatus.textContent = this.#labels.noMatches;
  }

  // ---- chrome -----------------------------------------------------------------------------

  #action(name) { return this.#root.querySelector(`[data-action="${name}"]`); }

  #applyLabels() {
    const L = this.#labels;
    for (const node of this.#root.querySelectorAll('[data-label]')) node.textContent = L[node.dataset.label];
    const titles = {
      parameters: L.parameters, refresh: L.refresh, first: L.firstPage, previous: L.previousPage, next: L.nextPage, last: L.lastPage,
      zoomOut: L.zoomOut, zoomIn: L.zoomIn, asPrinted: L.asPrinted, searchPrevious: L.searchPrevious, searchNext: L.searchNext, print: L.print, export: L.export,
    };
    for (const [name, title] of Object.entries(titles)) {
      const button = this.#action(name);
      button.title = title;
      button.setAttribute('aria-label', title);
    }
    this.#ui.pageInput.setAttribute('aria-label', L.page);
    this.#ui.zoomSelect.setAttribute('aria-label', L.zoom);
    this.#ui.searchInput.placeholder = L.search;
    this.#ui.searchInput.setAttribute('aria-label', L.search);
    this.#ui.zoomSelect.replaceChildren(
      el('option', { value: 'page-width', textContent: L.pageWidth }),
      el('option', { value: 'page-fit', textContent: L.wholePage }),
      ...ZOOM_STEPS.map((z) => el('option', { value: String(z), textContent: z + '%' })),
      el('option', { value: 'custom', hidden: true }),
    );
    this.#updateToolbar();
  }

  #bind() {
    const ui = this.#ui;
    ui.toolbar.addEventListener('click', (event) => {
      const button = event.target.closest('[data-action]');
      if (!button || button.disabled) return;
      switch (button.dataset.action) {
        case 'parameters': this.#showParams(ui.params.hidden); break;
        case 'refresh': this.refresh(); break;
        case 'first': this.goToPage(1); break;
        case 'previous': this.goToPage(this.#current - 1); break;
        case 'next': this.goToPage(this.#current + 1); break;
        case 'last': this.goToPage(this.#pages.length); break;
        case 'zoomOut': this.#stepZoom(-1); break;
        case 'zoomIn': this.#stepZoom(1); break;
        case 'asPrinted': {
          const printed = this.#root.querySelector('.root').classList.toggle('as-printed');
          button.setAttribute('aria-pressed', String(printed));
          break;
        }
        case 'searchPrevious': this.#find(-1); break;
        case 'searchNext': this.#find(1); break;
        case 'print': this.print(); break;
        case 'export': this.#toggleMenu(); break;
      }
    });
    ui.menu.addEventListener('click', (event) => {
      const item = event.target.closest('[data-format]');
      if (!item) return;
      this.#toggleMenu(false);
      this.export(item.dataset.format);
    });
    this.#root.addEventListener('keydown', (event) => {
      if (event.key === 'Escape' && !ui.menu.hidden) {
        this.#toggleMenu(false);
        this.#action('export').focus();
      }
    });
    ui.pageInput.addEventListener('change', () => {
      this.goToPage(ui.pageInput.value);
      ui.pageInput.value = String(this.#current);
    });
    ui.zoomSelect.addEventListener('change', () => this.#setZoom(ui.zoomSelect.value));
    ui.searchInput.addEventListener('keydown', (event) => {
      if (event.key === 'Enter') this.#find(event.shiftKey ? -1 : 1);
    });
    ui.searchInput.addEventListener('search', () => {
      if (!ui.searchInput.value) this.#find(1);
    });
    ui.viewport.addEventListener('scroll', () => this.#onScroll(), { passive: true });
    ui.params.addEventListener('submit', (event) => {
      event.preventDefault();
      this.#submitForm();
    });
  }

  #onOutsidePointer = (event) => {
    const menu = this.#ui.menu;
    if (!menu.hidden && !event.composedPath().includes(menu.parentElement)) this.#toggleMenu(false);
  };

  #toggleMenu(open = this.#ui.menu.hidden) {
    this.#ui.menu.hidden = !open;
    this.#action('export').setAttribute('aria-expanded', String(open));
    if (open) this.#ui.menu.querySelector('button')?.focus();
  }

  #buildExportMenu() {
    const formats = this.#info?.exportFormats || [];
    this.#ui.menu.replaceChildren(
      ...formats.map((format) => {
        const item = el('button', { type: 'button', textContent: format.label });
        item.dataset.format = format.key;
        item.setAttribute('role', 'menuitem');
        return item;
      }),
    );
  }

  #setBusy(busy) {
    this.#busy = busy;
    this.#updateToolbar();
  }

  #updateToolbar() {
    const ui = this.#ui;
    const loaded = !!this.#pdf;
    const count = this.#pages.length;
    const set = (name, enabled) => { this.#action(name).disabled = !enabled; };

    this.#action('parameters').hidden = !this.#fields.length;
    set('refresh', !!this.#info && !this.#busy);
    set('first', loaded && this.#current > 1);
    set('previous', loaded && this.#current > 1);
    set('next', loaded && this.#current < count);
    set('last', loaded && this.#current < count);
    set('zoomOut', loaded);
    set('zoomIn', loaded);
    set('searchPrevious', loaded);
    set('searchNext', loaded);
    set('print', loaded);
    set('export', loaded && !this.#busy && (this.#info?.exportFormats || []).length > 0);
    ui.pageInput.disabled = ui.zoomSelect.disabled = ui.searchInput.disabled = !loaded;
    ui.pageInput.max = String(count || 1);
    if (this.#root.activeElement !== ui.pageInput) ui.pageInput.value = loaded ? String(this.#current) : '';
    ui.pageCount.textContent = loaded ? `${this.#labels.of} ${count}` : '';

    const custom = ui.zoomSelect.querySelector('[value="custom"]');
    if (typeof this.#zoom === 'number' && !ZOOM_STEPS.includes(this.#zoom)) {
      custom.textContent = this.#zoom + '%';
      ui.zoomSelect.value = 'custom';
    } else {
      ui.zoomSelect.value = String(this.#zoom);
    }
    const submit = ui.params.querySelector('.primary');
    submit.disabled = this.#busy;
  }

  #showMessage(text, { spinner = false, error = false, detail = '', retry = null, dismiss = null } = {}) {
    const box = this.#ui.message;
    box.className = 'message' + (error ? ' error' : '');
    box.setAttribute('role', error ? 'alert' : 'status');
    const nodes = [];
    if (spinner) nodes.push(el('div', { className: 'spinner' }));
    nodes.push(el('p', { textContent: text }));
    if (detail) nodes.push(el('details', {}, el('summary', { textContent: this.#labels.details }), el('pre', { textContent: detail })));
    const actions = [];
    if (dismiss) {
      const button = el('button', { className: 'secondary', type: 'button', textContent: dismiss.label });
      button.addEventListener('click', dismiss.run);
      actions.push(button);
    }
    if (retry) {
      const button = el('button', { className: 'primary', type: 'button', textContent: this.#labels.retry });
      button.addEventListener('click', retry);
      actions.push(button);
    }
    if (actions.length) nodes.push(el('div', { className: 'actions' }, ...actions));
    box.replaceChildren(...nodes);
    this.#ui.overlay.hidden = false;
  }

  #hideMessage() { this.#ui.overlay.hidden = true; }

  #toast(text, error = false, duration = 6000) {
    clearTimeout(this.#toastTimer);
    const toast = this.#ui.toast;
    toast.textContent = text;
    toast.className = 'toast' + (error ? ' error' : '');
    toast.hidden = false;
    if (duration) this.#toastTimer = setTimeout(() => this.#hideToast(), duration);
  }

  #hideToast() {
    clearTimeout(this.#toastTimer);
    this.#ui.toast.hidden = true;
  }

  #emit(name, detail) {
    this.dispatchEvent(new CustomEvent(name, { detail, bubbles: true, composed: true }));
  }
}

// ---- parameter fields ---------------------------------------------------------------------

const INPUT_TYPES = { number: 'number', currency: 'number', date: 'date', datetime: 'datetime-local', time: 'time' };
let fieldSequence = 0;

/** Builds the form control for one report parameter. */
function createField(parameter, labels, initial) {
  const id = 'rpt-field-' + ++fieldSequence;
  const required = !parameter.optional && !parameter.nullable;
  const numeric = parameter.type === 'number' || parameter.type === 'currency';
  const pickList = parameter.defaultValues.filter((v) => !v.isRange);
  const rangeOnly = parameter.allowRange && !parameter.allowDiscrete;
  const error = el('div', { className: 'error', hidden: true });

  const parse = (text) => {
    if (text === '' || text === null || text === undefined) return undefined;
    if (numeric) {
      const number = Number(text);
      return Number.isNaN(number) ? undefined : number;
    }
    if (parameter.type === 'boolean') return text === true || text === 'true';
    return String(text);
  };
  const format = (value) => {
    if (value === undefined || value === null) return '';
    if (parameter.type === 'datetime') return String(value).slice(0, 19);
    return String(value);
  };
  const input = (value) => {
    if (parameter.type === 'boolean') {
      const select = el('select', {},
        el('option', { value: '', textContent: '' }),
        el('option', { value: 'true', textContent: labels.yes }),
        el('option', { value: 'false', textContent: labels.no }));
      select.value = value === undefined || value === null ? '' : String(value === true || value === 'true');
      return select;
    }
    const control = el('input', { type: INPUT_TYPES[parameter.type] || 'text' });
    if (numeric) control.step = 'any';
    if (parameter.type === 'datetime' || parameter.type === 'time') control.step = '1';
    control.value = format(value);
    return control;
  };

  let control;
  let read;
  let focusTarget;
  let hint = '';

  if (rangeOnly) {
    const range = initial && typeof initial === 'object' && !Array.isArray(initial) ? initial : {};
    const from = input(range.from);
    const to = input(range.to);
    from.id = id;
    from.setAttribute('aria-label', labels.from);
    to.setAttribute('aria-label', labels.to);
    control = el('div', { className: 'range' }, el('span', { textContent: labels.from }), from, el('span', { textContent: labels.to }), to);
    focusTarget = from;
    read = () => {
      const value = { from: parse(from.value), to: parse(to.value) };
      return value.from === undefined && value.to === undefined ? undefined : { from: value.from ?? null, to: value.to ?? null };
    };
  } else if (pickList.length && (!parameter.allowCustomValues || parameter.multiple)) {
    const selected = new Set((Array.isArray(initial) ? initial : [initial]).filter((v) => v !== undefined && v !== null).map(String));
    control = el('select', { id, multiple: parameter.multiple });
    if (!parameter.multiple) control.append(el('option', { value: '', textContent: '' }));
    for (const item of pickList) {
      const value = String(item.value);
      const text = item.description ? `${value} - ${item.description}` : value;
      control.append(el('option', { value, textContent: text, selected: selected.has(value) }));
    }
    focusTarget = control;
    read = () => {
      const values = [...control.selectedOptions].map((o) => parse(o.value)).filter((v) => v !== undefined);
      return parameter.multiple ? values : values[0];
    };
  } else if (parameter.multiple) {
    control = el('textarea', { id, rows: 4 });
    control.value = (Array.isArray(initial) ? initial : isBlank(initial) ? [] : [initial]).map(format).join('\n');
    hint = labels.onePerLine;
    focusTarget = control;
    read = () => control.value.split(/\r?\n/).map((line) => parse(line.trim())).filter((v) => v !== undefined);
  } else {
    control = input(Array.isArray(initial) ? initial[0] : initial);
    control.id = id;
    if (pickList.length && parameter.type !== 'boolean') {
      const list = el('datalist', { id: id + '-list' });
      for (const item of pickList) list.append(el('option', { value: String(item.value), label: item.description || '' }));
      control.setAttribute('list', list.id);
      control = el('div', {}, control, list);
    }
    focusTarget = control.matches('input, select') ? control : control.querySelector('input');
    read = () => parse(focusTarget.value);
  }

  const title = parameter.prompt || parameter.name;
  const label = el('label', { htmlFor: id }, title);
  if (required) label.append(' ', el('span', { className: 'req', textContent: '*', title: labels.required }));
  if (parameter.subreport) label.append(' ', el('span', { className: 'hint', textContent: `(${parameter.subreport})` }));

  const element = el('div', { className: 'field' }, label, control);
  if (hint) element.append(el('div', { className: 'hint', textContent: hint }));
  element.append(error);

  return {
    parameter,
    element,
    required,
    read,
    focus: () => focusTarget.focus(),
    setError: (text) => {
      error.textContent = text;
      error.hidden = !text;
      focusTarget.setAttribute('aria-invalid', String(!!text));
    },
  };
}

// ---- helpers ------------------------------------------------------------------------------

/** Marks every occurrence of the query inside a text layer; an empty query clears the marks. */
function highlight(layer, query) {
  for (const mark of layer.querySelectorAll('mark')) {
    const parent = mark.parentNode;
    parent.replaceChild(document.createTextNode(mark.textContent), mark);
    parent.normalize();
  }
  if (!query) return;

  for (const span of layer.querySelectorAll('span')) {
    if (span.childElementCount || !span.textContent) continue;
    const text = span.textContent;
    const lower = text.toLowerCase();
    let index = lower.indexOf(query);
    if (index < 0) continue;

    const nodes = [];
    let position = 0;
    while (index >= 0) {
      if (index > position) nodes.push(text.slice(position, index));
      nodes.push(el('mark', { textContent: text.slice(index, index + query.length) }));
      position = index + query.length;
      index = lower.indexOf(query, position);
    }
    if (position < text.length) nodes.push(text.slice(position));
    span.replaceChildren(...nodes);
  }
}

function fileNameFrom(response) {
  const header = response.headers.get('Content-Disposition') || '';
  const star = /filename\*=UTF-8''([^;]+)/i.exec(header);
  if (star) {
    try {
      return decodeURIComponent(star[1]);
    } catch {
      return null;
    }
  }
  const plain = /filename="?([^";]+)"?/i.exec(header);
  return plain ? plain[1] : null;
}

if (!customElements.get('rpt-viewer')) customElements.define('rpt-viewer', RptViewer);

export { RptViewer };
