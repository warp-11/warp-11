// Draws three kinds of fenced block from their text, so that a diagram is
// changed by editing the markdown and still reads as text on GitHub:
//
//   ```seq    actors: a=Thread | b=Mailbox machine
//             [cycle 0] a -> b : label        solid
//             b --> a : label                 dashed
//             a -> a : label                  to itself
//             note a : text      note a..b : text
//             == a divider ==
//   ```bits   title: A thread's name          (optional)
//             31:27 | node | which node the message is for
//             26:10 | - | not used            highest bits first
//   ```flow   Name :: what it is -> Name :: what it is     a row a line
(function () {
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
  function rowsOf(source) {
    return source.split("\n").map(function (s) { return s.trim(); }).filter(Boolean);
  }

  function drawSequence(source) {
    var actors = [], steps = [];
    rowsOf(source).forEach(function (line) {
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
    var frame = html("div", "diagram seq-frame");
    frame.appendChild(svg);
    return frame;
  }

  function drawBits(source) {
    var title = "";
    var rows = rowsOf(source).filter(function (line) {
      var match = line.match(/^title:\s*(.*)$/);
      if (match) title = match[1];
      return !match;
    }).map(function (line) {
      var parts = line.split("|").map(function (s) { return s.trim(); });
      var range = parts[0].split(":").map(Number);
      var high = range[0], low = range.length > 1 ? range[1] : range[0];
      return { range: parts[0], bits: high - low + 1, name: parts[1], what: parts.slice(2).join(" | ") };
    });
    var box = html("div", "diagram bits");
    if (title) box.appendChild(html("h4", "", title));
    var strip = html("div", "strip");
    rows.forEach(function (row) {
      var cell = html("div", "cell" + (row.name === "-" ? " unused" : ""));
      cell.style.flexGrow = String(Math.max(1, Math.sqrt(row.bits)));
      cell.appendChild(html("span", "range", row.range));
      cell.appendChild(html("span", "name", row.name === "-" ? "not used" : row.name));
      cell.appendChild(html("span", "size", row.bits + (row.bits === 1 ? " bit" : " bits")));
      strip.appendChild(cell);
    });
    var scroll = html("div", "strip-scroll");
    scroll.appendChild(strip);
    box.appendChild(scroll);
    var table = html("table");
    table.innerHTML = "<thead><tr><th>Bits</th><th>Field</th><th style='text-align:right'>Width</th><th>What it holds</th></tr></thead>";
    var body = html("tbody");
    rows.forEach(function (row) {
      if (row.name === "-") return;
      var tr = html("tr");
      tr.appendChild(html("td", "mono", row.range));
      tr.appendChild(html("td", "", row.name));
      var width = html("td", "", String(row.bits));
      width.style.textAlign = "right";
      tr.appendChild(width);
      tr.appendChild(html("td", "", row.what));
      body.appendChild(tr);
    });
    table.appendChild(body);
    box.appendChild(table);
    return box;
  }

  function drawFlow(source) {
    var box = html("div", "diagram flow");
    rowsOf(source).forEach(function (line) {
      var row = html("div", "row");
      line.split("->").forEach(function (part, index) {
        if (index > 0) row.appendChild(html("span", "to", "→"));
        var pair = part.split("::");
        var step = html("div", "step");
        step.appendChild(html("b", "", pair[0].trim()));
        if (pair[1]) step.appendChild(html("span", "", pair.slice(1).join("::").trim()));
        row.appendChild(step);
      });
      box.appendChild(row);
    });
    return box;
  }

  var drawers = { seq: drawSequence, bits: drawBits, flow: drawFlow };

  function render(root) {
    Object.keys(drawers).forEach(function (kind) {
      root.querySelectorAll("pre > code.language-" + kind).forEach(function (code) {
        code.parentNode.replaceWith(drawers[kind](code.textContent));
      });
    });
  }

  window.warp11Diagrams = render;
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", function () { render(document); });
  else render(document);
})();
