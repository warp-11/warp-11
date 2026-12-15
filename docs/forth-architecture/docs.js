// Shared by every page of the Warp 11 Forth architecture set.
// Draws <pre class="seq">, <pre class="bits"> and <pre class="flow"> from
// their text, builds the page list, and on the index loads the other pages
// in place so the set works as one published page.
(function () {
  var PAGES = [
    ["index", "Overview"],
    ["program", "A run, end to end"],
    ["core", "The core's turn"],
    ["instructions", "Instructions"],
    ["threads", "Threads and scheduling"],
    ["sending", "Sending"],
    ["mail", "Receiving and mailboxes"],
    ["away", "Threads put away"],
    ["abm", "Agent models: how fast"],
    ["network", "The message network"],
    ["lanes", "Lanes and the farm"],
    ["memory", "Memories and registers"],
    ["debug", "Host and debug port"]
  ];
  var SVG = "http://www.w3.org/2000/svg";

  function el(name, attrs, text) {
    var node = document.createElementNS(SVG, name);
    for (var key in attrs || {}) node.setAttribute(key, attrs[key]);
    if (text != null) node.textContent = text;
    return node;
  }
  function html(name, cls, text) {
    var node = document.createElement(name);
    if (cls) node.className = cls;
    if (text != null) node.textContent = text;
    return node;
  }
  function wrapText(text, chars) {
    var words = String(text).split(/\s+/), lines = [], line = "";
    words.forEach(function (word) {
      if (line && (line + " " + word).length > chars) { lines.push(line); line = word; }
      else line = line ? line + " " + word : word;
    });
    if (line) lines.push(line);
    return lines.length ? lines : [""];
  }
  function lines(parent, x, y, rows, cls, anchor) {
    var text = el("text", { x: x, y: y, class: cls, "text-anchor": anchor || "middle" });
    rows.forEach(function (row, at) {
      text.appendChild(el("tspan", { x: x, dy: at === 0 ? 0 : 14 }, row));
    });
    parent.appendChild(text);
  }

  // ---- sequence diagrams ------------------------------------------------
  // actors: a=Thread | b=Mailbox machine
  // [cycle 0] a -> b : label        solid
  // b --> a : label                 dashed
  // a -> a : label                  to itself
  // note a : text      note a..b : text
  // == a divider ==
  function drawSequence(pre) {
    var source = pre.textContent.split("\n").map(function (s) { return s.trim(); }).filter(Boolean);
    var actors = [], steps = [];
    source.forEach(function (line) {
      var gutter = "";
      var tagged = line.match(/^\[([^\]]*)\]\s*(.*)$/);
      if (tagged) { gutter = tagged[1]; line = tagged[2]; }
      var match;
      if ((match = line.match(/^actors:\s*(.*)$/))) {
        match[1].split("|").forEach(function (part) {
          var pair = part.trim().split("=");
          actors.push({ id: pair[0].trim(), name: (pair[1] || pair[0]).trim() });
        });
      } else if ((match = line.match(/^==\s*(.*?)\s*==$/))) {
        steps.push({ kind: "divider", text: match[1] });
      } else if ((match = line.match(/^note\s+(\S+?)(?:\.\.(\S+))?\s*:\s*(.*)$/))) {
        steps.push({ kind: "note", from: match[1], to: match[2] || match[1], text: match[3], gutter: gutter });
      } else if ((match = line.match(/^(\S+)\s*(-->|->)\s*(\S+)\s*:\s*(.*)$/))) {
        steps.push({ kind: "arrow", from: match[1], to: match[3], dashed: match[2] === "-->", text: match[4], gutter: gutter });
      }
    });
    var at = {};
    actors.forEach(function (actor, index) { at[actor.id] = index; });
    var gutterWidth = steps.some(function (s) { return s.gutter; }) ? 78 : 12;
    var column = actors.length > 5 ? 150 : 176;
    var lastId = actors.length ? actors[actors.length - 1].id : "";
    var loopsAtEdge = steps.some(function (s) { return s.kind === "arrow" && s.from === s.to && s.from === lastId; });
    var width = gutterWidth + column * actors.length + (loopsAtEdge ? 110 : 12);
    var xOf = function (id) { return gutterWidth + column * at[id] + column / 2; };
    var svg = el("svg", { class: "seq", role: "img" });
    var y = 14, headHeight = 0;
    actors.forEach(function (actor) {
      headHeight = Math.max(headHeight, wrapText(actor.name, 18).length * 14 + 14);
    });
    var body = el("g");
    var top = y + headHeight;
    y = top + 22;
    steps.forEach(function (step) {
      if (step.kind === "divider") {
        body.appendChild(el("line", { x1: 6, x2: width - 6, y1: y + 6, y2: y + 6, class: "divider" }));
        body.appendChild(el("text", { x: gutterWidth + 4, y: y + 1, class: "dividertext" }, step.text));
        y += 30;
        return;
      }
      if (at[step.from] == null || at[step.to] == null) return;
      if (step.kind === "note") {
        var left = Math.min(xOf(step.from), xOf(step.to)) - column / 2 + 10;
        var right = Math.max(xOf(step.from), xOf(step.to)) + column / 2 - 10;
        var rows = wrapText(step.text, Math.floor((right - left - 14) / 6.1));
        var height = rows.length * 14 + 10;
        body.appendChild(el("rect", { x: left, y: y - 12, width: right - left, height: height, rx: 5, class: "notebox" }));
        lines(body, (left + right) / 2, y + 2, rows, "notetext");
        if (step.gutter) body.appendChild(el("text", { x: 6, y: y + 2, class: "gutter" }, step.gutter));
        y += height + 12;
        return;
      }
      var from = xOf(step.from), to = xOf(step.to);
      var cls = "arrow" + (step.dashed ? " dashed" : "");
      if (step.from === step.to) {
        var labelRows = wrapText(step.text, step.from === lastId ? 30 : Math.floor((column - 50) / 6.1) + 6);
        lines(body, from + 34, y, labelRows, "label", "start");
        var loopY = y + (labelRows.length - 1) * 14 + 6;
        body.appendChild(el("path", { d: "M" + from + " " + (y - 8) + " h26 v" + (loopY - y + 14) + " h-20", class: cls }));
        body.appendChild(el("path", { d: "M" + (from + 1) + " " + (loopY + 6) + " l8 -4 v8 z", class: "head" }));
        if (step.gutter) body.appendChild(el("text", { x: 6, y: y, class: "gutter" }, step.gutter));
        y = loopY + 26;
        return;
      }
      var span = Math.abs(to - from);
      var textRows = wrapText(step.text, Math.max(14, Math.floor((span - 16) / 6.1)));
      lines(body, (from + to) / 2, y, textRows, "label");
      var lineY = y + (textRows.length - 1) * 14 + 7;
      var direction = to > from ? 1 : -1;
      body.appendChild(el("line", { x1: from, x2: to - direction * 7, y1: lineY, y2: lineY, class: cls }));
      body.appendChild(el("path", { d: "M" + to + " " + lineY + " l" + (-direction * 9) + " -4.5 v9 z", class: "head" }));
      if (step.gutter) body.appendChild(el("text", { x: 6, y: lineY + 3, class: "gutter" }, step.gutter));
      y = lineY + 26;
    });
    var bottom = y;
    actors.forEach(function (actor) {
      var x = xOf(actor.id);
      svg.appendChild(el("line", { x1: x, x2: x, y1: top, y2: bottom, class: "life" }));
    });
    actors.forEach(function (actor) {
      var x = xOf(actor.id);
      var group = el("g", { class: "actor" });
      group.appendChild(el("rect", { x: x - column / 2 + 8, y: 14, width: column - 16, height: headHeight, rx: 6 }));
      var rows = wrapText(actor.name, 18);
      lines(group, x, 14 + (headHeight - rows.length * 14) / 2 + 11, rows, "");
      svg.appendChild(group);
    });
    svg.appendChild(body);
    svg.setAttribute("viewBox", "0 0 " + width + " " + (bottom + 8));
    svg.setAttribute("width", width);
    svg.style.maxWidth = "none";
    place(pre, svg, "frame");
  }

  // ---- bit layouts ------------------------------------------------------
  // <pre class="bits" data-title="A thread's name">
  // 31:27 | node | which node the message is for
  // 26:10 | - | not used
  function drawBits(pre) {
    var rows = pre.textContent.split("\n").map(function (s) { return s.trim(); }).filter(Boolean).map(function (line) {
      var parts = line.split("|").map(function (s) { return s.trim(); });
      var range = parts[0].split(":").map(Number);
      var high = range[0], low = range.length > 1 ? range[1] : range[0];
      return { range: parts[0], bits: high - low + 1, name: parts[1], what: parts[2] || "" };
    });
    var box = html("div", "bits");
    if (pre.dataset.title) box.appendChild(html("h4", "", pre.dataset.title));
    var scroll = html("div", "scroll");
    var strip = html("div", "strip");
    rows.forEach(function (row) {
      var cell = html("div", "cell" + (row.name === "-" ? " unused" : ""));
      cell.style.flexGrow = String(Math.max(1, Math.sqrt(row.bits)));
      cell.appendChild(html("span", "range", row.range));
      cell.appendChild(html("span", "name", row.name === "-" ? "not used" : row.name));
      cell.appendChild(html("span", "size", row.bits + (row.bits === 1 ? " bit" : " bits")));
      strip.appendChild(cell);
    });
    scroll.appendChild(strip);
    box.appendChild(scroll);
    var table = html("table");
    table.innerHTML = "<tr><th>Bits</th><th>Field</th><th class='n'>Width</th><th>What it holds</th></tr>";
    rows.forEach(function (row) {
      if (row.name === "-") return;
      var tr = html("tr");
      tr.appendChild(html("td", "mono", row.range));
      tr.appendChild(html("td", "", row.name));
      tr.appendChild(html("td", "n", String(row.bits)));
      tr.appendChild(html("td", "", row.what));
      table.appendChild(tr);
    });
    var tableScroll = html("div", "scroll");
    tableScroll.appendChild(table);
    box.appendChild(tableScroll);
    pre.replaceWith(box);
  }

  // ---- flows ------------------------------------------------------------
  // one row a line: Name :: what it is -> Name :: what it is
  function drawFlow(pre) {
    var box = html("div", "flow");
    pre.textContent.split("\n").map(function (s) { return s.trim(); }).filter(Boolean).forEach(function (line) {
      var row = html("div", "row");
      line.split("->").forEach(function (part, index) {
        if (index > 0) row.appendChild(html("span", "to", "→"));
        var pair = part.split("::");
        var step = html("div", "step");
        step.appendChild(html("b", "", pair[0].trim()));
        if (pair[1]) step.appendChild(html("span", "", pair[1].trim()));
        row.appendChild(step);
      });
      box.appendChild(row);
    });
    pre.replaceWith(box);
  }

  function place(pre, svg, cls) {
    var frame = html("div", cls);
    frame.appendChild(svg);
    if (pre.dataset.label) svg.setAttribute("aria-label", pre.dataset.label);
    pre.replaceWith(frame);
  }

  function render(root) {
    root.querySelectorAll("pre.seq").forEach(drawSequence);
    root.querySelectorAll("pre.bits").forEach(drawBits);
    root.querySelectorAll("pre.flow").forEach(drawFlow);
  }

  // ---- the page list, and the index as a shell --------------------------
  var main = document.querySelector("main");
  if (!main) return;
  var shell = main.dataset.page === "index" && location.protocol !== "file:";
  var home = main.innerHTML;
  var wrap = html("div", "wrap");
  var nav = html("nav", "pages");
  main.parentNode.insertBefore(wrap, main);
  wrap.appendChild(nav);
  wrap.appendChild(main);

  function linkFor(name) { return shell ? "#" + name : name + ".html"; }
  function drawNav(current) {
    nav.innerHTML = "";
    PAGES.forEach(function (page) {
      var a = html("a", page[0] === current ? "here" : "", page[1]);
      a.href = linkFor(page[0]);
      nav.appendChild(a);
    });
  }
  function known(name) { return PAGES.some(function (page) { return page[0] === name; }); }

  function show(name, anchor) {
    if (!known(name)) name = "index";
    var done = function () {
      drawNav(name);
      render(main);
      var target = anchor && document.getElementById(anchor);
      if (target) target.scrollIntoView();
      else window.scrollTo(0, 0);
    };
    if (name === "index") { main.innerHTML = home; done(); return; }
    fetch(name + ".html").then(function (response) {
      if (!response.ok) throw new Error(String(response.status));
      return response.text();
    }).then(function (text) {
      var parsed = new DOMParser().parseFromString(text, "text/html");
      var inner = parsed.querySelector("main");
      main.innerHTML = inner ? inner.innerHTML : text;
      done();
    }).catch(function () {
      main.innerHTML = "<h1>Page not found</h1><p>No page called " + name + " is published with this set.</p>";
      drawNav("");
    });
  }

  if (shell) {
    var pending = null;
    document.addEventListener("click", function (event) {
      var a = event.target.closest && event.target.closest("a[href]");
      if (!a) return;
      var match = a.getAttribute("href").match(/^([a-z]+)\.html(?:#([\w-]+))?$/);
      if (!match || !known(match[1])) return;
      event.preventDefault();
      pending = match[2] || null;
      if (location.hash === "#" + match[1]) show(match[1], pending);
      else location.hash = match[1];
    });
    window.addEventListener("hashchange", function () {
      var anchor = pending;
      pending = null;
      show(location.hash.slice(1) || "index", anchor);
    });
    show(location.hash.slice(1) || "index");
  } else {
    drawNav(main.dataset.page);
    render(main);
  }
})();
