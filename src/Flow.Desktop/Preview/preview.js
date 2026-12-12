(() => {
  const viewport = document.querySelector("#viewport");
  const graph = document.querySelector("#graph");
  const feedback = document.querySelector("#feedback");
  const menu = document.querySelector("#node-menu");
  const clearMark = menu.querySelector('[data-action="clear"]');
  const scroller = document.querySelector("#vertical-scroll");
  const search = document.querySelector("#preview-search");
  const query = search.querySelector("input");
  const matchCount = search.querySelector("output");
  let matches = [], matchIndex = -1, expectedScroll = 0;
  const host = window.chrome?.webview;
  const palettes = {
    dark: { background: "#101521", lineColor: "#b7bfd7", edgeLabelBackground: "#222a3b", textColor: "#e7e9f7", nodeTextColor: "#e7e9f7" },
    light: { background: "#f7f8fc", lineColor: "#43516b", edgeLabelBackground: "#ecf0fa", textColor: "#232b43", nodeTextColor: "#232b43" }
  };

  let width = 0, height = 0, x = 0, y = 0, scale = 1;
  let generation = 0, version = 0, drag, suppressClick;
  let menuNode, fittedRevision, readOnly;
  const mermaidTimeoutMs = 5000;
  let mermaidPending;
  const originalStyles = new WeakMap();
  const annotationNodes = new Map();
  let appliedMarks = new Set(), appliedGray = new Set();
  let explicitMarks = new Set(), grayRoots = new Set();
  const send = (type, value) => host?.postMessage({ type, value, version });
  const sendZoom = () => send("zoom", Number((scale * 100).toPrecision(3)));

  function apply() {
    graph.style.transform = `translate(${x}px, ${y}px) scale(${scale})`;
    syncScroll();
    send("viewport", { X: x, Y: y, Scale: scale });
  }

  function syncScroll() {
    const contentHeight = Math.ceil(height * scale + 36);
    scroller.hidden = !height || contentHeight <= viewport.clientHeight;
    if (scroller.hidden) return;
    scroller.firstElementChild.style.height = contentHeight + "px";
    scroller.scrollTop = 18 - y;
    expectedScroll = scroller.scrollTop;
  }

  scroller.addEventListener("scroll", () => {
    if (scroller.hidden || scroller.scrollTop === expectedScroll) return;
    send("viewport-interaction", null);
    y = 18 - scroller.scrollTop;
    apply();
  });
  new ResizeObserver(syncScroll).observe(viewport);
  function fit() {
    if (!width || !height) return;
    scale = Math.min(1, Math.max(.000001, (viewport.clientWidth - 52) / width),
      Math.max(.000001, (viewport.clientHeight - 58) / height));
    x = Math.max(18, (viewport.clientWidth - width * scale) / 2);
    y = Math.max(18, (viewport.clientHeight - height * scale) / 2);
    apply();
    sendZoom();
  }
  function zoom(factor, anchorX = viewport.clientWidth / 2, anchorY = viewport.clientHeight / 2) {
    if (!width) return;
    const next = Math.max(.000001, Math.min(3, scale * factor));
    x = anchorX - (anchorX - x) * next / scale;
    y = anchorY - (anchorY - y) * next / scale;
    scale = next;
    apply();
    sendZoom();
  }

  function waitForMermaid(renderPromise, { text, theme, diagramRevision }) {
    // Replaying view state can re-send the same graph while Mermaid is still busy.
    // Share its original deadline; only actual settlement frees Mermaid's slot.
    const settled = renderPromise.finally(() => { mermaidPending = undefined; });
    let timer;
    const deadline = new Promise(resolve => { timer = setTimeout(() => resolve(null), mermaidTimeoutMs); });
    const result = Promise.race([settled, deadline]).finally(() => clearTimeout(timer));
    mermaidPending = { text, theme, diagramRevision, result };
    return result;
  }

  async function render(message, request) {
    if (request !== generation) return;
    version = message.version;
    readOnly = message.readOnly === true;
    closeMenu();
    if (fittedRevision !== message.diagramRevision) closeSearch();
    document.body.dataset.theme = message.theme;
    graph.replaceChildren();
    clearAnnotationState();
    width = height = 0;
    syncScroll();
    feedback.textContent = "図を描画しています…";
    try {
      const { nodes, edges } = message;
      if (!Array.isArray(nodes) || !Array.isArray(edges)) throw new TypeError("Invalid preview graph.");
      let fromMermaid = false;
      if (message.text) {
        try {
          let pending = mermaidPending;
          if (!pending) {
            window.flowMermaid.initialize({
              startOnLoad: false, securityLevel: "strict", theme: "base",
              maxTextSize: 400000, maxEdges: 1400, htmlLabels: false,
              themeVariables: { ...palettes[message.theme], fontFamily: "Segoe UI, sans-serif", fontSize: "15px" },
              flowchart: { htmlLabels: false, useMaxWidth: false, curve: "basis", nodeSpacing: 35, rankSpacing: 38 }
            });
            waitForMermaid(window.flowMermaid.render("diagram" + request, message.text), message);
            pending = mermaidPending;
          }
          const result = pending.text === message.text && pending.theme === message.theme
            && pending.diagramRevision === message.diagramRevision ? await pending.result : null;
          if (request !== generation) return;
          if (result) {
            graph.innerHTML = result.svg;
            fromMermaid = graph.querySelector(".node") !== null;
          }
        } catch {
          if (request !== generation) return;
        }
      }
      if (!fromMermaid)
        graph.replaceChildren(window.renderLargeDiagram(nodes, edges));
      const svgNode = graph.firstElementChild;
      const labels = new Map(fromMermaid ? nodes.map(node => [node.id, node.label]) : []);
      if (fromMermaid) {
        const textNodes = document.createTreeWalker(svgNode, NodeFilter.SHOW_TEXT);
        while (textNodes.nextNode()) {
          const label = textNodes.currentNode;
          if (label.parentElement.closest("text"))
            label.data = label.data.replace(/&#([0-9]{1,3});/g, (_, value) => String.fromCharCode(Number(value)));
        }
      }
      width = svgNode.viewBox.baseVal.width;
      height = svgNode.viewBox.baseVal.height;
      svgNode.style.width = width + "px";
      svgNode.style.height = height + "px";
      const labelShapes = [];
      for (const node of svgNode.querySelectorAll(".node")) {
        const id = node.dataset.flowId ?? /^diagram\d+-flowchart-([a-z0-9_]+)-\d+$/.exec(node.id)?.[1];
        if (!id) continue;
        node.dataset.flowId = id;
        annotationNodes.set(id, node);
        node.setAttribute("tabindex", "0");
        node.setAttribute("role", "button");
        if (labels.has(id)) {
          // Use the source label as text, including when an entity is split across tspans.
          const text = node.querySelector("text");
          const label = labels.get(id);
          const normalized = value => value.replace(/\s+/g, "");
          if (text && (normalized(text.textContent) !== normalized(label)
            || (/ {2,}/.test(label) && text.textContent.replace(/\u00a0/g, " ") !== label))) {
            const firstLine = text.querySelector("tspan");
            if (firstLine) {
              firstLine.textContent = label;
              text.replaceChildren(firstLine);
            } else {
              text.textContent = label;
            }
          }
          node.setAttribute("aria-label", label);
        }
        const shape = node.querySelector(":scope > rect, :scope > polygon, :scope > path, :scope > circle");
        const text = node.querySelector("text");
        if (shape && text) labelShapes.push({ shape, text, ratio: node.classList.contains("flow_condition") ? .68 : .85 });
      }
      // Read the whole diagram's geometry before changing any textLength attributes.
      // Interleaving those reads and writes forces Chromium to lay out the SVG again for every long label.
      const fits = [];
      for (const { shape, text, ratio } of labelShapes) {
        const availableWidth = shape.getBoundingClientRect().width * ratio;
        const textWidth = text.getBoundingClientRect().width;
        if (textWidth > availableWidth && availableWidth > 0)
          fits.push({ text, length: text.getComputedTextLength() * availableWidth / textWidth });
      }
      for (const { text, length } of fits) {
        text.setAttribute("textLength", String(length));
        text.setAttribute("lengthAdjust", "spacingAndGlyphs");
      }
      feedback.textContent = "";
      if (message.preserveViewport && fittedRevision === message.diagramRevision) {
        apply();
        sendZoom();
      } else if (message.viewport && message.expectedLayout !== undefined
                 && message.expectedLayout !== (fromMermaid ? "mermaid" : "large")) {
        fit();
        if (message.restoredSelection) selectNode(message.restoredSelection, true);
      } else if (message.viewport) {
        ({ X: x, Y: y, Scale: scale } = message.viewport);
        apply();
        sendZoom();
      } else if (!fromMermaid) {
        scale = .8;
        x = viewport.clientWidth / 2 - width * scale / 2;
        y = 10;
        apply();
        const start = graph.querySelector(".flow_start");
        if (start) {
          const area = viewport.getBoundingClientRect();
          const bounds = start.getBoundingClientRect();
          x += area.left + area.width / 2 - (bounds.left + bounds.width / 2);
          apply();
        }
        sendZoom();
      } else {
        fit();
      }
      fittedRevision = message.diagramRevision;
      if (!search.hidden) updateSearch();
      send("rendered", fromMermaid ? "mermaid" : "large");
    } catch {
      if (request !== generation) return;
      graph.replaceChildren();
      clearAnnotationState();
      feedback.textContent = "Mermaid プレビューを描画できません。ノード一覧または Mermaid 出力を利用できます。";
      send("error", null);
    }
  }

  function receive(message) {
    if (message.type === "render") {
      const request = ++generation;
      queueMicrotask(() => render(message, request));
    } else if (message.type === "theme" && message.version === version
      && graph.firstElementChild?.classList.contains("large-diagram")) {
      closeMenu();
      document.body.dataset.theme = message.theme;
      if (!search.hidden) {
        matchIndex = -1;
        updateMatchCount();
      }
    } else if (message.type === "fit") {
      fit();
    } else if (message.type === "zoom") {
      zoom(message.factor);
    } else if (message.type === "select") {
      selectNode(message.id, message.center);
    } else if (message.type === "search") {
      openSearch();
    } else if (message.type === "restore-search" && message.version === version
      && typeof message.query === "string" && message.query.length <= 4096 && width && height) {
      query.value = message.query;
      search.hidden = false;
      updateSearch();
    } else if (message.type === "annotations") {
      applyAnnotations(message);
    }
  }

  function clearAnnotationState() {
    annotationNodes.clear();
    appliedMarks.clear();
    appliedGray.clear();
    explicitMarks.clear();
    grayRoots.clear();
  }

  function applyAnnotations({ marked, gray, explicitMarks: marksByUser = marked, grayRoots: graysByUser = gray }) {
    const marks = new Set(marked.filter(id => annotationNodes.has(id)));
    const grayed = new Set(gray.filter(id => annotationNodes.has(id)));
    for (const id of appliedMarks)
      if (!marks.has(id)) updateMark(annotationNodes.get(id), false);
    for (const id of marks)
      if (!appliedMarks.has(id)) updateMark(annotationNodes.get(id), true);
    for (const id of appliedGray)
      if (!grayed.has(id)) annotationNodes.get(id).classList.remove("grayed");
    for (const id of grayed)
      if (!appliedGray.has(id)) annotationNodes.get(id).classList.add("grayed");
    appliedMarks = marks;
    appliedGray = grayed;
    explicitMarks = new Set(marksByUser);
    grayRoots = new Set(graysByUser);
    if (menuNode) updateClearAction();
  }

  function updateMark(node, marked) {
    node.classList.toggle("marked", marked);
    const shapes = node.querySelectorAll(
      ":scope > :is(rect, polygon, path, circle):not(.selection-ring), :scope > .label-container > :is(rect, polygon, path, circle)");
    for (const shape of shapes) {
      if (marked) {
        const properties = ["fill", "stroke", "stroke-width"];
        originalStyles.set(shape, properties.map(name => [name, shape.style.getPropertyValue(name), shape.style.getPropertyPriority(name)]));
        shape.style.setProperty("fill", "var(--mark-fill)", "important");
        shape.style.setProperty("stroke", "var(--mark-stroke)", "important");
        shape.style.setProperty("stroke-width", "4px", "important");
      } else {
        for (const [name, value, priority] of originalStyles.get(shape) ?? []) {
          if (value) shape.style.setProperty(name, value, priority);
          else shape.style.removeProperty(name);
        }
        originalStyles.delete(shape);
      }
    }
  }

  function selectNode(id, center) {
    const previous = graph.querySelector(".selected");
    previous?.classList.remove("selected");
    previous?.querySelector(":scope > .selection-ring")?.remove();
    const node = graph.querySelector(`[data-flow-id="${CSS.escape(id)}"]`);
    if (!node) return;
    node.classList.add("selected");
    const shape = node.querySelector(":scope > rect, :scope > polygon, :scope > path, :scope > circle");
    if (shape) {
      const ring = shape.cloneNode(false);
      ring.removeAttribute("id");
      ring.removeAttribute("style");
      ring.setAttribute("class", "selection-ring");
      ring.setAttribute("aria-hidden", "true");
      node.append(ring);
    }
    if (center) {
      const bounds = node.getBoundingClientRect();
      const area = viewport.getBoundingClientRect();
      // A fitted overview of a very large method may render text subpixel.
      const targetScale = Math.max(scale, .5);
      x = area.width / 2 - (bounds.left - area.left + bounds.width / 2 - x) / scale * targetScale;
      y = area.height / 2 - (bounds.top - area.top + bounds.height / 2 - y) / scale * targetScale;
      scale = targetScale;
      apply();
      sendZoom();
    }
  }

  function openSearch() {
    closeMenu();
    search.hidden = false;
    updateSearch();
    query.focus();
    query.select();
  }

  function closeSearch() {
    search.hidden = true;
    query.value = "";
    matchIndex = -1;
    matches = [];
    graph.querySelectorAll(".search-match").forEach(node => node.classList.remove("search-match"));
  }

  function updateSearch(move = false) {
    const selected = graph.querySelector(".selected")?.dataset.flowId;
    const term = query.value.trim().toLowerCase();
    matches = [];
    for (const node of graph.querySelectorAll("[data-flow-id]")) {
      const label = node.getAttribute("aria-label") ?? node.querySelector("text")?.textContent ?? "";
      const matched = term.length > 0 && label.toLowerCase().includes(term);
      node.classList.toggle("search-match", matched);
      if (matched) matches.push(node.dataset.flowId);
    }
    matchIndex = move ? -1 : matches.indexOf(selected);
    if (move && matches.length)
      stepSearch(1);
    else
      updateMatchCount();
  }

  function updateMatchCount() {
    matchCount.value = matchIndex >= 0 ? `${matchIndex + 1} / ${matches.length}` : `${matches.length} 件`;
    search.querySelectorAll("[data-step], [type=submit]").forEach(button => button.disabled = !matches.length);
  }

  function stepSearch(delta) {
    if (!matches.length) return;
    const previous = matchIndex < 0 && delta < 0 ? 0 : matchIndex;
    matchIndex = (previous + delta + matches.length) % matches.length;
    const id = matches[matchIndex];
    selectNode(id, true);
    send("node", id);
    updateMatchCount();
  }

  query.addEventListener("input", () => {
    send("search-query", query.value);
    updateSearch(true);
  });
  search.addEventListener("submit", event => {
    event.preventDefault();
    stepSearch(1);
  });
  search.querySelector("[data-step]").addEventListener("click", () => stepSearch(-1));
  search.querySelector("[data-close]").addEventListener("click", () => {
    closeSearch();
    send("search-query", "");
    viewport.focus({ preventScroll: true });
  });
  window.addEventListener("keydown", event => {
    if (event.ctrlKey && !event.altKey && !event.metaKey && event.key.toLowerCase() === "f") {
      event.preventDefault();
      openSearch();
    } else if (event.altKey && !event.ctrlKey && event.key === "ArrowLeft") {
      event.preventDefault();
      send("back", null);
    } else if (event.key === "Escape" && !search.hidden && menu.hidden) {
      event.preventDefault();
      closeSearch();
      send("search-query", "");
      viewport.focus({ preventScroll: true });
    } else if (event.key === "Enter" && event.shiftKey && event.target === query) {
      event.preventDefault();
      stepSearch(-1);
    }
  });

  function closeMenu() {
    menu.hidden = true;
    menuNode = undefined;
  }

  function updateClearAction() {
    clearMark.disabled = appliedMarks.has(menuNode) && !explicitMarks.has(menuNode) && !grayRoots.has(menuNode);
    clearMark.title = clearMark.disabled ? "自動で付いたマークです。マークした先のノードで解除できます。" : "";
  }

  graph.addEventListener("click", event => {
    const node = event.target.closest("[data-flow-id]");
    if (!node || suppressClick) return;
    selectNode(node.dataset.flowId);
    send("node", node.dataset.flowId);
  });
  graph.addEventListener("keydown", event => {
    const node = event.target.closest("[data-flow-id]");
    if (!node || (event.key !== "Enter" && event.key !== " ")) return;
    event.preventDefault();
    selectNode(node.dataset.flowId);
    send("node", node.dataset.flowId);
  });
  viewport.addEventListener("contextmenu", event => {
    if (readOnly) return;
    event.preventDefault();
    const node = event.target.closest("[data-flow-id]");
    if (!node) { closeMenu(); return; }
    menuNode = node.dataset.flowId;
    updateClearAction();
    menu.hidden = false;
    menu.style.left = Math.max(0, Math.min(event.clientX, viewport.clientWidth - menu.offsetWidth)) + "px";
    menu.style.top = Math.max(0, Math.min(event.clientY, viewport.clientHeight - menu.offsetHeight)) + "px";
    menu.querySelector("button").focus();
  });
  menu.addEventListener("click", event => {
    const action = event.target.closest("[data-action]")?.dataset.action;
    if (!action || !menuNode) return;
    send("annotate", { id: menuNode, action });
    closeMenu();
  });
  viewport.addEventListener("keydown", event => {
    if (event.key === "Escape" && !menu.hidden) {
      event.preventDefault();
      event.stopPropagation();
      closeMenu();
    }
  });

  viewport.addEventListener("wheel", event => {
    if (scroller.contains(event.target) || search.contains(event.target) || menu.contains(event.target)) return;
    event.preventDefault();
    send("viewport-interaction", null);
    zoom(event.deltaY < 0 ? 1.13 : 1 / 1.13, event.clientX, event.clientY);
  }, { passive: false });
  viewport.addEventListener("pointerdown", event => {
    if (event.button !== 0 || menu.contains(event.target) || scroller.contains(event.target) || search.contains(event.target)) return;
    closeMenu();
    if (!event.target.closest("[data-flow-id]")) viewport.focus({ preventScroll: true });
    drag = { id: event.pointerId, startX: event.clientX, startY: event.clientY, x, y };
    suppressClick = false;
  });
  viewport.addEventListener("pointermove", event => {
    if (!drag || drag.id !== event.pointerId) return;
    const dx = event.clientX - drag.startX, dy = event.clientY - drag.startY;
    if (!suppressClick && Math.hypot(dx, dy) < 5) return;
    if (!suppressClick) {
      send("viewport-interaction", null);
      viewport.setPointerCapture(event.pointerId);
      graph.classList.add("dragging");
    }
    suppressClick = true;
    x = drag.x + dx;
    y = drag.y + dy;
    apply();
  });
  for (const type of ["pointerup", "pointercancel", "lostpointercapture"]) {
    viewport.addEventListener(type, () => { drag = undefined; graph.classList.remove("dragging"); });
  }
  host?.addEventListener("message", event => receive(event.data));
  send(typeof window.flowMermaid?.render === "function" ? "ready" : "startup-error", null);
})();
