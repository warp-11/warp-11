# Warp 11 Forth architecture pages

The permanent description of how the Forth cores, threads, messages and
hardware units work, one page a subsystem. Open `index.html` in a browser.

- `index.html` is the overview. Opened from disk, every page stands
  alone; served over HTTP, the overview loads the other pages in place.
- `docs.css` and `docs.js` are shared. `docs.js` draws three text
  formats, so a diagram is changed by editing text:
  - `<pre class="seq">`: `actors: a=Name | b=Name`, then `[gutter] a -> b : label`,
    `a --> b : label` (dashed), `a -> a : label`, `note a : text`,
    `note a..b : text`, `== divider ==`.
  - `<pre class="bits" data-title="...">`: `31:27 | field | meaning`,
    highest bits first, `-` as the field for bits not used.
  - `<pre class="flow">`: `Name :: what it is -> Name :: what it is`, a row a line.
- A new page is a file here and a line in `PAGES` at the top of `docs.js`.

The rule: a change to the source that alters what a page says changes
the page in the same piece of work. Measured numbers carry their date
and build.
