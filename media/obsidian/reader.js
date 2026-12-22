// Obsidian editor webview chrome: header buttons, link clicks inside rendered pieces (callouts,
// embeds), hover previews and Mermaid. The editor itself is dist/obsidian/editor.js.
(function () {
  'use strict';
  const vscode = acquireVsCodeApi();
  const script = document.currentScript;
  const nonce = script.nonce || script.getAttribute('nonce');
  const mermaidSrc = script.dataset.mermaid;
  const back = document.getElementById('nav-back');
  const forward = document.getElementById('nav-forward');
  const source = document.getElementById('source');
  const post = (msg) => vscode.postMessage(msg);
  const getState = () => vscode.getState() || {};
  const setState = (patch) => vscode.setState(Object.assign({}, getState(), patch));

  const svg = (d) =>
    `<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" class="svg-icon">${d}</svg>`;
  back.innerHTML = svg('<path d="m12 19-7-7 7-7"/><path d="M19 12H5"/>');
  forward.innerHTML = svg('<path d="M5 12h14"/><path d="m12 5 7 7-7 7"/>');
  source.innerHTML = svg('<path d="m18 16 4-4-4-4"/><path d="m6 8-4 4 4 4"/><path d="m14.5 4-5 16"/>');
  back.addEventListener('click', () => post({ type: 'back' }));
  forward.addEventListener('click', () => post({ type: 'forward' }));
  source.addEventListener('click', () => post({ type: 'source' }));

  window.addEventListener('message', (event) => {
    const msg = event.data;
    switch (msg.type) {
      case 'init':
        setHeader(msg);
        return applySettings(msg.settings);
      case 'settings':
        return applySettings(msg.settings);
      case 'nav':
        back.disabled = !msg.canBack;
        forward.disabled = !msg.canForward;
        return;
      case 'hover':
        return showHover(msg.id, msg.html);
    }
  });

  function setHeader(msg) {
    document.getElementById('title').textContent = msg.title;
    document.getElementById('breadcrumb').textContent = msg.folder ? msg.folder + ' / ' : '';
    document.title = msg.title;
  }
  let lineWidth = 700;
  function applySettings(s) {
    s = s || {};
    document.body.classList.toggle('is-readable-line-width', s.readableLineLength !== false);
    if (s.fontSize) document.body.style.setProperty('--font-text-size', s.fontSize + 'px');
    if (s.lineWidth && !dragging) {
      lineWidth = s.lineWidth;
      document.body.style.setProperty('--file-line-width', lineWidth + 'px');
    }
  }

  // ---- Page width: drag either edge of the page (it stays centred); double-click to reset ------
  let dragging = false;
  const sizer = document.querySelector('.markdown-source-sizer');
  for (const side of ['left', 'right']) {
    const handle = document.createElement('div');
    handle.className = 'page-width-handle is-' + side;
    handle.title = 'Drag to change the page width, double-click to reset';
    sizer.appendChild(handle);
    handle.addEventListener('mousedown', (e) => {
      if (e.button !== 0) return;
      e.preventDefault();
      dragging = true;
      document.body.classList.add('is-resizing-page');
      const startX = e.clientX;
      const start = sizer.getBoundingClientRect().width;
      const max = Math.max(400, document.documentElement.clientWidth - 64);
      const label = document.createElement('div');
      label.className = 'page-width-label';
      document.body.appendChild(label);
      const move = (ev) => {
        const dx = (ev.clientX - startX) * (side === 'right' ? 2 : -2);
        lineWidth = Math.round(Math.min(max, Math.max(400, start + dx)));
        document.body.style.setProperty('--file-line-width', lineWidth + 'px');
        label.textContent = lineWidth + ' px';
      };
      const up = () => {
        window.removeEventListener('mousemove', move);
        window.removeEventListener('mouseup', up);
        label.remove();
        dragging = false;
        document.body.classList.remove('is-resizing-page');
        post({ type: 'setWidth', width: lineWidth });
      };
      move(e);
      window.addEventListener('mousemove', move);
      window.addEventListener('mouseup', up);
    });
    handle.addEventListener('dblclick', () => post({ type: 'setWidth', width: null }));
  }

  /** Copy buttons on code blocks and Mermaid diagrams, for HTML the extension rendered. */
  function decorate(root) {
    root.querySelectorAll('pre > code').forEach((code) => {
      const pre = code.parentElement;
      if (pre.querySelector('.copy-code-button')) return;
      const btn = document.createElement('button');
      btn.className = 'copy-code-button';
      btn.textContent = 'Copy';
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        navigator.clipboard.writeText(code.innerText).then(() => {
          btn.textContent = 'Copied!';
          setTimeout(() => (btn.textContent = 'Copy'), 1200);
        });
      });
      pre.appendChild(btn);
    });
    const diagrams = root.querySelectorAll('pre.mermaid:not([data-processed])');
    if (diagrams.length) renderMermaid(diagrams);
  }

  // ---- Mermaid (loaded only when a note has a diagram) ---------------------------------------
  let mermaidLoading;
  function loadMermaid() {
    if (!mermaidLoading) {
      mermaidLoading = new Promise((resolve, reject) => {
        const s = document.createElement('script');
        s.src = mermaidSrc;
        s.nonce = nonce;
        s.onload = () => resolve(window.mermaid);
        s.onerror = reject;
        document.head.appendChild(s);
      });
    }
    return mermaidLoading;
  }
  /** Diagrams coloured by the VS Code theme (Mermaid's "base" theme takes explicit colours). */
  function mermaidConfig() {
    const dark = document.body.classList.contains('vscode-dark') || document.body.classList.contains('vscode-high-contrast');
    const cs = getComputedStyle(document.body);
    const v = (name) => cs.getPropertyValue(name).trim();
    const fg = v('--vscode-editor-foreground');
    const bg = v('--vscode-editor-background');
    const node = v('--vscode-editorWidget-background') || v('--vscode-textCodeBlock-background');
    const border = v('--vscode-focusBorder') || v('--vscode-editorWidget-border');
    const line = v('--vscode-descriptionForeground') || fg;
    const base = { startOnLoad: false, securityLevel: 'strict', fontFamily: v('--vscode-font-family') || 'sans-serif' };
    // Mermaid derives shades from these, so they must be plain colours it can parse.
    if (![fg, bg, node, border, line].every((c) => /^(#[0-9a-f]{3,8}|rgba?\()/i.test(c))) {
      return { ...base, theme: dark ? 'dark' : 'default' };
    }
    return {
      ...base,
      theme: 'base',
      themeVariables: {
        darkMode: dark,
        background: bg,
        primaryColor: node,
        primaryTextColor: fg,
        primaryBorderColor: border,
        secondaryColor: v('--vscode-textCodeBlock-background') || node,
        tertiaryColor: bg,
        lineColor: line,
        textColor: fg,
        noteBkgColor: v('--vscode-editorHoverWidget-background') || node,
        noteTextColor: fg,
        noteBorderColor: border,
        fontSize: '14px',
      },
    };
  }

  function renderMermaid(nodes) {
    loadMermaid()
      .then((mermaid) => {
        mermaid.initialize(mermaidConfig());
        return mermaid.run({ nodes: Array.from(nodes), suppressErrors: true });
      })
      .catch((e) => console.error('[RT4VSC] mermaid failed', e));
  }

  // ---- Clicks on links inside rendered pieces (the editor handles its own text) ----------------
  const inEditorText = (el) => el.closest && el.closest('.cm-content') && !el.closest('.lp-widget');
  document.addEventListener('click', (e) => {
    const target = e.target;
    if (inEditorText(target)) return;
    const a = target.closest && target.closest('a');
    if (!a) return;
    const newTab = e.metaKey || e.ctrlKey || e.button === 1;
    if (a.classList.contains('internal-link') || a.classList.contains('markdown-embed-link')) {
      e.preventDefault();
      hideHover(true);
      post({ type: 'open', file: a.dataset.file, href: a.dataset.href, sub: a.dataset.sub, newTab });
      return;
    }
    if (a.classList.contains('tag')) {
      e.preventDefault();
      post({ type: 'tag', tag: a.dataset.tag });
      return;
    }
    const href = a.getAttribute('href') || '';
    if (href.startsWith('#')) {
      e.preventDefault();
      return;
    }
    if (/^[a-z][a-z0-9+.-]*:/i.test(href)) {
      e.preventDefault();
      post({ type: 'external', href });
    }
  });
  document.addEventListener('auxclick', (e) => {
    if (e.button !== 1) return;
    const a = e.target.closest && e.target.closest('a.internal-link');
    if (!a || inEditorText(a)) return;
    e.preventDefault();
    post({ type: 'open', file: a.dataset.file, href: a.dataset.href, sub: a.dataset.sub, newTab: true });
  });
  // Mouse back/forward buttons.
  window.addEventListener('mouseup', (e) => {
    if (e.button === 3) post({ type: 'back' });
    if (e.button === 4) post({ type: 'forward' });
  });

  // ---- Hover previews -----------------------------------------------------------------------
  let hoverId = 0;
  let hoverTimer;
  let hideTimer;
  let popover;
  let hoverAnchor;

  document.addEventListener('mouseover', (e) => {
    const a = e.target.closest && e.target.closest('.internal-link[data-file]');
    if (popover && popover.contains(e.target)) {
      clearTimeout(hideTimer);
    }
    if (!a || a === hoverAnchor) return;
    clearTimeout(hoverTimer);
    hoverTimer = setTimeout(() => {
      if (!/\.md$/i.test(a.dataset.file)) return;
      hoverAnchor = a;
      hoverId++;
      post({ type: 'hover', id: hoverId, file: a.dataset.file, sub: a.dataset.sub });
    }, 300);
  });
  document.addEventListener('mouseout', (e) => {
    const a = e.target.closest && e.target.closest('.internal-link[data-file]');
    const leavingPopover = popover && popover.contains(e.target) && !popover.contains(e.relatedTarget);
    if (a && !(popover && popover.contains(e.relatedTarget))) {
      clearTimeout(hoverTimer);
      scheduleHide();
    } else if (leavingPopover) {
      scheduleHide();
    }
  });
  document.addEventListener('keydown', () => hideHover(true));

  function scheduleHide() {
    clearTimeout(hideTimer);
    hideTimer = setTimeout(() => hideHover(), 300);
  }
  function hideHover(now) {
    clearTimeout(hideTimer);
    if (now) clearTimeout(hoverTimer);
    if (popover) popover.remove();
    popover = undefined;
    hoverAnchor = undefined;
  }

  function showHover(id, html) {
    if (id !== hoverId || !hoverAnchor || !html) return;
    const anchor = hoverAnchor;
    if (popover) popover.remove();
    popover = document.createElement('div');
    popover.className = 'popover hover-popover';
    popover.innerHTML = `<div class="markdown-embed is-loaded"><div class="markdown-embed-content markdown-rendered markdown-preview-view"><div class="markdown-preview-sizer">${html}</div></div></div>`;
    document.body.appendChild(popover);
    decorate(popover);
    const r = anchor.getBoundingClientRect();
    const w = popover.offsetWidth;
    const h = popover.offsetHeight;
    const left = Math.min(Math.max(8, r.left), window.innerWidth - w - 8);
    let top = r.bottom + 6;
    if (top + h > window.innerHeight - 8 && r.top - h - 6 > 8) top = r.top - h - 6;
    popover.style.left = left + 'px';
    popover.style.top = Math.max(8, top) + 'px';
    popover.addEventListener('mouseenter', () => clearTimeout(hideTimer));
    popover.addEventListener('mouseleave', scheduleHide);
  }
  window.addEventListener('scroll', () => hideHover(true), { passive: true });

  // Shared with the editor (editor.js), which posts 'ready' once it's listening too.
  window.RT = { post, decorate, getState, setState };
})();
