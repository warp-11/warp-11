#!/usr/bin/env python3
"""The Forth pages as one self-contained page, for a viewer that shows a single
document and cannot follow a link from one file to another.

    dotnet fsi site/build.fsx
    python3 site/artifact.py <directory>

Reads the pages `build.fsx` wrote under `site/out/forth/` and writes
`index.html`, which loads each page's body in place by its name in the hash
(`#instructions`), beside the stylesheet, `diagrams.js` and the pages' images.
Nothing here is authored: the pages are `docs/forth/*.md`, as on the site.
"""

import os
import re
import shutil
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
BUILT = os.path.join(HERE, "out")
SITE = "https://warp11.org/"


def body_of(page: str) -> str:
    return re.search(r"<main>\n(.*?)\n  </main>", page, re.S).group(1)


def main(target: str) -> None:
    forth = os.path.join(BUILT, "forth")
    names = sorted(name[:-5] for name in os.listdir(forth) if name.endswith(".html"))
    index = open(os.path.join(forth, "index.html")).read()

    # The order and the titles are the site's own navigation.
    listed = re.findall(r'<li><a href="\.\./forth/([a-z-]*)"[^>]*>([^<]+)</a></li>', index.split("<h3>Forth</h3>")[1].split("</ul>")[0])
    order = [(name or "index", title) for name, title in listed]
    assert sorted(name for name, _ in order) == names, (order, names)

    os.makedirs(os.path.join(target, "pages"), exist_ok=True)
    os.makedirs(os.path.join(target, "images"), exist_ok=True)

    for name in names:
        body = body_of(open(os.path.join(forth, name + ".html")).read())

        def link(match: re.Match) -> str:
            path, fragment = match.group(1), match.group(2) or ""
            # A page of this section is linked as `../forth/<name>`.
            there = path[len("../forth/"):] if path.startswith("../forth/") else None
            if path == "":
                page = name
            elif there == "":
                page = "index"
            elif there in names:
                page = there
            elif re.match(r"[a-z]+:", path):
                return match.group(0)
            else:
                # Another part of the site: there is none here.
                return f'href="{SITE}{os.path.normpath(os.path.join("forth", path))}{fragment}"'
            return f'href="#{page}" data-page="{page}" data-anchor="{fragment[1:]}"'

        body = re.sub(r'href="([^"#]*)(#[^"]*)?"', link, body)
        body = body.replace('src="../images/', 'src="images/')

        for image in re.findall(r'src="images/([^"]+)"', body):
            shutil.copy(os.path.join(BUILT, "images", image), os.path.join(target, "images", image))

        open(os.path.join(target, "pages", name + ".html"), "w").write(body)

    for asset in ("style.css", "diagrams.js"):
        shutil.copy(os.path.join(BUILT, asset), os.path.join(target, asset))

    links = "\n".join(f'<a href="#{name}" data-page="{name}">{title}</a>' for name, title in order)

    open(os.path.join(target, "index.html"), "w").write(f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Warp 11 Forth</title>
<meta name="claude:search" content="The documentation of Warp 11 Forth: Forth cores in FPGA fabric that run threads and pass messages. A reader moves between pages on getting started, the core, instructions, threads, messages, memories, the debug port and benchmarks against NetLogo. Each page has diagrams, bit layouts and tables under one navigation bar.">
<link rel="stylesheet" href="style.css">
<style>
  .pages {{ display: flex; flex-wrap: wrap; gap: 0.2rem 0.4rem; max-width: 1100px; margin: 0 auto; padding: 1rem 1.5rem 0.8rem; border-bottom: 1px solid var(--rule); }}
  .pages a {{ padding: 0.25rem 0.6rem; border-radius: 6px; color: var(--muted); text-decoration: none; font-size: 0.9rem; }}
  .pages a.here {{ background: var(--accent-soft); color: var(--accent); font-weight: 600; }}
  main.single {{ max-width: 1100px; margin: 0 auto; padding: 1.2rem 1.5rem 4rem; }}
</style>
<script src="diagrams.js"></script>
</head>
<body>
<nav class="pages">
{links}
</nav>
<main class="single"></main>
<script>
(function () {{
  var main = document.querySelector("main");
  var known = {[name for name, _ in order]!r};
  function show(page, anchor) {{
    if (known.indexOf(page) < 0) page = "index";
    fetch("pages/" + page + ".html").then(function (answer) {{ return answer.text(); }}).then(function (body) {{
      main.innerHTML = body;
      window.warp11Diagrams(main);
      document.querySelectorAll(".pages a").forEach(function (a) {{ a.classList.toggle("here", a.dataset.page === page); }});
      var at = anchor && document.getElementById(anchor);
      if (at) at.scrollIntoView(); else window.scrollTo(0, 0);
    }});
  }}
  var wanted = "";
  document.addEventListener("click", function (event) {{
    var a = event.target.closest("a[data-page]");
    if (!a) return;
    wanted = a.dataset.anchor || "";
    if (location.hash === "#" + a.dataset.page) {{ event.preventDefault(); show(a.dataset.page, wanted); }}
  }});
  addEventListener("hashchange", function () {{ show(location.hash.slice(1), wanted); wanted = ""; }});
  show(location.hash.slice(1) || "index", "");
}})();
</script>
</body>
</html>
""")

    print(f"{len(names)} pages -> {target}")


if __name__ == "__main__":
    main(sys.argv[1])
