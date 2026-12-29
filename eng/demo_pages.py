"""The front page and update pages of a published snapshot (ADR 0104), written from a publisher's own folder of text and pictures.

The folder given to `demo.py --export SITE --pages FOLDER` holds `front.toml`, one `update-MAJOR.MINOR.PATCH.toml` for each update that has a page, and
`pictures/*.jpg`. The text is text: it is escaped, never read as HTML. A page is:

    title = "..."            the page's heading
    lead = "..."             one or two sentences under it
    date = "YYYY-MM-DD"      an update's date (updates only, required there)
    [hero]                   a picture, below; it fills the first screen
    [[section]]
    title = "..."
    text = "..."             paragraphs, separated by an empty line
    pictures = [{...}]       up to four pictures, or
    compare = {...}          two pictures of one view with a slider between them
    [[notes]]                an update's list of changes
    title = "..."
    items = ["...", "..."]
    [[faq]]                  questions people ask, on any page
    question = "..."
    answer = "..."           paragraphs, separated by an empty line

A section's text, an answer and an item of the notes can hold links, written `[words](address)`. The address is an https: URL, or a page of the site:
`3d.html`, `map.html`, `credits.html`, `./#faq` or an update's, such as `update-3.1.0.html`.

A picture has `file` (its name in pictures/), `alt`, and optionally `caption` and `at`, the place it shows: the fragment of the 3D page's address, so
the caption links to that very view (`at2d` for the 2D map). A comparison has `before` and `after`, each a file, with `before_label` and `after_label`,
and the same `alt`, `caption`, `at` and `at2d`. Its two pictures must have the same size. With `before_below` and `after_below`, two more files, and
`above_label` and `below_label`, the slider also moves up and down: the first two pictures show above it and these below.

Everything is checked whole before anything is written, and a folder that is not this shape is refused. The export publishes the checked text as
`pages.json`, from which the publisher makes the pages again and compares them (eng/demo_publish.py).
"""

import datetime
import html
import json
from pathlib import Path
import re
import tomllib

from demo_credits import check_url, CreditsError, invisible

UPDATE = re.compile(r"update-([0-9]{1,4})\.([0-9]{1,4})\.([0-9]{1,4})\Z")
PICTURE = re.compile(r"[a-z0-9][a-z0-9\-]{0,80}\.jpg\Z")
PLACE = re.compile(r"[a-z]{1,12}=-?[0-9]+(?:\.[0-9]+)?(?:&[a-z]{1,12}=-?[0-9]+(?:\.[0-9]+)?){2,7}\Z")
LINK = re.compile(r"\[([^\[\]\n]+)\]\(([^()\s]+)\)")
OWN_PAGES = frozenset({"3d.html", "map.html", "credits.html", "./#faq"})
MAX_TEXT, MAX_LINE, MAX_FILE, MAX_PICTURE = 4000, 400, 256 * 1024, 4 * 1024 * 1024
SIDE = range(400, 4097)
SECTIONS, PICTURES, NOTES, QUESTIONS = 40, 4, 200, 40
PAGE_KEYS = frozenset({"title", "lead", "date", "hero", "section", "notes", "faq"})
PAIR, FOUR = ("before", "after"), ("before", "after", "before_below", "after_below")
SHOWN = ("alt", "caption", "at", "at2d")


class PagesError(ValueError):
    """The pages folder is not the documented shape; the message names the page and the field."""


def refuse(message):
    raise PagesError(message)


def _text(value, where, limit=MAX_LINE, lines=False):
    if not isinstance(value, str) or not value.strip():
        refuse(f"{where} must be non-empty text.")
    value = value.strip()
    if len(value) > limit or any(invisible(c) and not (lines and c == "\n") for c in value):
        refuse(f"{where} is too long or holds control, format or invisible characters.")
    return value


def _linked(value, where, limit=MAX_LINE, lines=False):
    """Text that can hold links, each checked; `check_pages` checks that the update a link names has a page."""
    value = _text(value, where, limit, lines)
    if "](" in LINK.sub("", value):
        refuse(f"{where} has a link that is not [words](address).")
    for _, address in LINK.findall(value):
        if address not in OWN_PAGES and not (address.endswith(".html") and UPDATE.fullmatch(address[:-5])):
            try:
                check_url(address, f"{where}: a link")
            except CreditsError as error:
                refuse(str(error))
    return value


def _table(value, where, allowed, required):
    if not isinstance(value, dict):
        refuse(f"{where} is not a table.")
    if unknown := sorted(set(value) - set(allowed)):
        refuse(f"{where} has unknown fields: {', '.join(unknown)}.")
    if missing := sorted(set(required) - set(value)):
        refuse(f"{where} is missing {', '.join(missing)}.")
    return value


def _list(value, where, most):
    if not isinstance(value, list) or not 1 <= len(value) <= most:
        refuse(f"{where} must be a list of 1 to {most}.")
    return value


def _file(value, where):
    if not isinstance(value, str) or not PICTURE.fullmatch(value):
        refuse(f"{where} must be a picture's name: lower-case letters, digits and hyphens, ending in .jpg.")
    return value


def _shown(value, where):
    """The fields a picture and a comparison share."""
    result = {"alt": _text(value["alt"], f"{where}: alt")}
    if "caption" in value:
        result["caption"] = _text(value["caption"], f"{where}: caption")
    for key in ("at", "at2d"):
        if key in value:
            if not isinstance(value[key], str) or not PLACE.fullmatch(value[key]):
                refuse(f"{where}: {key} must be the part of a map address after the '#', with numbers only.")
            result[key] = value[key]
    if "at" in result and "at2d" in result:
        refuse(f"{where} has both at and at2d.")
    return result


def _picture(value, where):
    _table(value, where, ("file", *SHOWN), ("file", "alt"))
    return {"file": _file(value["file"], f"{where}: file"), **_shown(value, where)}


def _compare(value, where):
    below = ("before_below", "after_below", "above_label", "below_label")
    four = isinstance(value, dict) and any(key in value for key in below)
    needed = ("before", "after", "before_label", "after_label", "alt", *(below if four else ()))
    _table(value, where, (*needed, *SHOWN), needed)
    return {**{key: _file(value[key], f"{where}: {key}") for key in (FOUR if four else PAIR)},
            **{key: _text(value[key], f"{where}: {key}", 40) for key in ("before_label", "after_label", *(below[2:] if four else ()))}, **_shown(value, where)}


def _page(value, name):
    update = name != "front"
    _table(value, name, PAGE_KEYS if update else PAGE_KEYS - {"date", "notes"}, {"title", "lead", "hero"} | ({"date"} if update else set()))
    page = {"title": _text(value["title"], f"{name}: title", 100), "lead": _text(value["lead"], f"{name}: lead")}
    if update:
        date = value["date"].isoformat() if isinstance(value["date"], datetime.date) else value["date"]
        try:
            if datetime.date.fromisoformat(date).isoformat() != date:
                raise ValueError
        except (TypeError, ValueError):
            refuse(f"{name}: date must be YYYY-MM-DD.")
        page["date"] = date
    page["hero"] = _picture(value["hero"], f"{name}: hero")
    page["section"] = []
    for number, section in enumerate(_list(value["section"], f"{name}: section", SECTIONS) if value.get("section", []) != [] else [], 1):
        where = f"{name}: section {number}"
        _table(section, where, ("title", "text", "pictures", "compare"), ("title",))
        if "pictures" in section and "compare" in section:
            refuse(f"{where} has both pictures and compare.")
        checked = {"title": _text(section["title"], f"{where}: title", 100)}
        if "text" in section:
            checked["text"] = _linked(section["text"], f"{where}: text", MAX_TEXT, lines=True)
        if "pictures" in section:
            checked["pictures"] = [_picture(p, f"{where}: picture {n}") for n, p in enumerate(_list(section["pictures"], f"{where}: pictures", PICTURES), 1)]
        if "compare" in section:
            checked["compare"] = _compare(section["compare"], f"{where}: compare")
        page["section"].append(checked)
    if "notes" in value:
        page["notes"] = [{"title": _text(_table(n, f"{name}: notes {i}", ("title", "items"), ("title", "items"))["title"], f"{name}: notes {i}: title", 100),
                          "items": [_linked(item, f"{name}: notes {i}: item") for item in _list(n["items"], f"{name}: notes {i}: items", NOTES)]}
                         for i, n in enumerate(_list(value["notes"], f"{name}: notes", SECTIONS), 1)]
    if "faq" in value:
        page["faq"] = [{"question": _text(_table(q, f"{name}: faq {i}", ("question", "answer"), ("question", "answer"))["question"], f"{name}: faq {i}: question", 200),
                        "answer": _linked(q["answer"], f"{name}: faq {i}: answer", MAX_TEXT, lines=True)} for i, q in enumerate(_list(value["faq"], f"{name}: faq", QUESTIONS), 1)]
    return page


def check_pages(value):
    """The checked pages, {name: page}: the front page and any updates, newest first. Raises PagesError."""
    if not isinstance(value, dict) or "front" not in value:
        refuse("The pages folder has no front.toml.")
    updates = sorted((name for name in value if name != "front"), key=version, reverse=True)
    pages = {name: _page(value[name], name) for name in ("front", *updates)}
    for name, page in pages.items():
        texts = [section.get("text", "") for section in page["section"]] + [each["answer"] for each in page.get("faq", ())]
        for _, address in LINK.findall("\n".join(texts + [item for group in page.get("notes", ()) for item in group["items"]])):
            if address.startswith("update-") and address[:-5] not in pages or address == "./#faq" and "faq" not in pages["front"]:
                refuse(f"{name} links to {address}, which is not there.")
    return pages


def version(name):
    match = UPDATE.fullmatch(name)
    if not match:
        refuse(f"{name[:80]!r} is not a page's name: front, or update-MAJOR.MINOR.PATCH.")
    return tuple(int(part) for part in match.groups())


def picture_files(pages):
    """The names of the pictures the pages show."""
    files = set()
    for page in pages.values():
        files.add(page["hero"]["file"])
        for section in page["section"]:
            files.update(picture["file"] for picture in section.get("pictures", ()))
            files.update(section["compare"][key] for key in FOUR if key in section.get("compare", ()))
    return files


def jpeg_size(data, name):
    """(width, height) of a JPEG picture that carries nothing but the picture: a comment, or EXIF, XMP or a color profile (where a viewer or a camera may
    write who and where), refuses it. Raises PagesError."""
    if len(data) > MAX_PICTURE:
        refuse(f"{name} is larger than {MAX_PICTURE:,} bytes.")
    size, at = None, 2
    if data[:2] != b"\xff\xd8":
        refuse(f"{name} is not a JPEG picture.")
    while at + 4 <= len(data) and data[at] == 0xFF:
        marker, length = data[at + 1], int.from_bytes(data[at + 2:at + 4], "big")
        if marker == 0xFE or 0xE1 <= marker <= 0xEF and marker != 0xEE:
            refuse(f"{name} carries metadata (EXIF, XMP, a profile or a comment). Save it again without.")
        if 0xC0 <= marker <= 0xCF and marker not in (0xC4, 0xC8, 0xCC):
            size = int.from_bytes(data[at + 7:at + 9], "big"), int.from_bytes(data[at + 5:at + 7], "big")
        if marker == 0xDA:
            break
        at += 2 + length
    if not size or size[0] not in SIDE or size[1] not in SIDE:
        refuse(f"{name} is not a JPEG picture of {SIDE.start} to {SIDE.stop - 1} pixels a side.")
    return size


def check_pictures(pages, read):
    """{name: (width, height)} of the pages' pictures, read by `read(name)`; a comparison's two must match. Raises PagesError."""
    sizes = {name: jpeg_size(read(name), name) for name in sorted(picture_files(pages))}
    for name, page in pages.items():
        for section in page["section"]:
            shown = [section["compare"][key] for key in FOUR if key in section.get("compare", ())]
            if other := next((file for file in shown if sizes[file] != sizes[shown[0]]), None):
                refuse(f"{name}: {shown[0]} and {other} differ in size.")
    return sizes


def load_pages(folder):
    """(pages, {picture's name: bytes}) of a publisher's folder. Raises PagesError or OSError."""
    folder = Path(folder)
    if folder.is_symlink() or not folder.is_dir():
        refuse(f"{folder} is not a folder.")
    raw = {}
    for path in sorted(folder.glob("*.toml")):
        if path.is_symlink() or not path.is_file() or path.stat().st_size > MAX_FILE:
            refuse(f"{path.name} is not a regular file of at most {MAX_FILE:,} bytes.")
        try:
            raw[path.stem] = tomllib.loads(path.read_text("utf-8"))
        except (UnicodeError, tomllib.TOMLDecodeError) as error:
            refuse(f"{path.name} is not TOML: {error}")
    pages = check_pages(raw)
    pictures = {}
    for name in sorted(picture_files(pages)):
        path = folder / "pictures" / name
        if path.is_symlink() or not path.is_file():
            refuse(f"pictures/{name} is not there, or is not a regular file.")
        pictures[name] = path.read_bytes()
    check_pictures(pages, pictures.__getitem__)
    return pages, pictures


def pages_json(pages):
    """The pages as checked, in their order."""
    return (json.dumps(pages, indent=1, ensure_ascii=True) + "\n").encode()


def parse_pages(raw):
    """The pages of a published pages.json, checked again. Raises PagesError."""
    try:
        return check_pages(json.loads(raw))
    except (UnicodeError, ValueError) as error:
        if isinstance(error, PagesError):
            raise
        refuse("pages.json is not JSON.")


# The pages run one script, the slider's (pages.js), from this origin.
POLICY = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'none'; base-uri 'none'; form-action 'none'"
escape = html.escape


def _place(shown):
    page, at, label = ("3d.html", shown["at"], "View on the 3D map") if "at" in shown else ("map.html", shown["at2d"], "View on the 2D map") if "at2d" in shown else (None,) * 3
    return f'<a href="{page}#{escape(at)}">{label}</a>' if page else ""


def _caption(shown):
    words = [part for part in (f"<span>{escape(shown['caption'])}</span>" if "caption" in shown else "", _place(shown)) if part]
    return f"<figcaption>{' '.join(words)}</figcaption>" if words else ""


def _img(file, alt, sizes, lazy=True):
    width, height = sizes[file]
    return f'<img src="pictures/{file}" width="{width}" height="{height}" alt="{escape(alt)}"' + (' loading="lazy" decoding="async">' if lazy else ' fetchpriority="high">')


def _inline(text, credited):
    """Escaped text with its links. A snapshot without credits has no credits page: only the words are left of a link to it."""
    parts, end = [], 0
    for link in LINK.finditer(text):
        words, address = link.groups()
        away = ' rel="noopener noreferrer"' if address.startswith("https:") else ""
        parts += [escape(text[end:link.start()]), escape(words) if address == "credits.html" and not credited else f'<a href="{escape(address)}"{away}>{escape(words)}</a>']
        end = link.end()
    return "".join(parts) + escape(text[end:])


def _paragraphs(text, credited):
    return "".join(f"<p>{_inline(' '.join(part.split()), credited)}</p>" for part in re.split(r"\n\s*\n", text) if part.strip())


def _faq(page, credited):
    rows = "".join(f"<details><summary>{escape(each['question'])}</summary>{_paragraphs(each['answer'], credited)}</details>" for each in page.get("faq", ()))
    return f'<section class="faq" id="faq"><h2>Questions</h2>{rows}</section>' if rows else ""


def _slider(pair, sizes):
    """Two pictures with a cut between them, or four with a cut each way. pages.js moves the cuts."""
    left, right, four = pair["before_label"], pair["after_label"], "before_below" in pair
    above, below = (pair["above_label"], pair["below_label"]) if four else ("", "")
    picture = lambda key, *labels: _img(pair[key], f"{pair['alt']} {', '.join(label for label in labels if label)}.", sizes)
    label = lambda side, text: f'<span class="label {side}">{escape(text)}</span>'
    across = lambda one, other: f'<input type="range" min="0" max="100" step="0.1" value="50" aria-label="Slide between {escape(one)} and {escape(other)}"'
    return (f'<div class="pair{" four" if four else ""}">{picture("before", left, above)}<div class="after">{picture("after", right, above)}</div>'
            + (f'<div class="below">{picture("before_below", left, below)}</div><div class="after below">{picture("after_below", right, below)}</div>' if four else "")
            + label("left", left) + label("right", right) + (label("top", above) + label("bottom", below) if four else "")
            + f'{across(left, right)}>' + (f'{across(below, above)} class="up" aria-orientation="vertical"><span class="line level"></span>' if four else "")
            + '<span class="line"></span>' + ('<span class="knob"></span>' if four else "") + "</div>")


def _section(section, sizes, credited):
    text = _paragraphs(section.get("text", ""), credited)
    parts = [f'<div class="words"><h2>{escape(section["title"])}</h2>{text}</div>']
    if pictures := section.get("pictures"):
        parts.append(f'<div class="pictures n{len(pictures)}">' + "".join(f"<figure>{_img(p['file'], p['alt'], sizes)}{_caption(p)}</figure>" for p in pictures) + "</div>")
    if pair := section.get("compare"):
        parts.append(f'<figure class="compare">{_slider(pair, sizes)}{_caption(pair)}</figure>')
    return "<section>" + "".join(parts) + "</section>"


def _updates(pages, current):
    rows = "".join(f'<li><a href="{name}.html"><strong>{escape(page["title"])}</strong><time datetime="{page["date"]}">{page["date"]}</time><span>{escape(page["lead"])}</span></a></li>'
                   for name, page in pages.items() if name not in ("front", current))
    return f'<section class="updates" id="updates"><h2>{"Updates" if current == "front" else "Other updates"}</h2><ul>{rows}</ul></section>' if rows else ""


def page_html(name, pages, sizes, repository, credited):
    """One page's HTML."""
    page, front = pages[name], name == "front"
    release = "" if front else f'<a class="quiet" href="{escape(repository)}/releases/tag/v{".".join(map(str, version(name)))}" rel="noopener noreferrer">Release and downloads</a>'
    newest = next((other for other in pages if other != "front"), None)
    news = f'<a href="{"#updates" if front else "./#updates"}">Updates</a>' if newest else ""
    asked = f'<a href="{"" if front else "./"}#faq">FAQ</a>' if "faq" in pages["front"] else ""
    notes = "".join(f"<div><h3>{escape(group['title'])}</h3><ul>{''.join(f'<li>{_inline(item, credited)}</li>' for item in group['items'])}</ul></div>" for group in page.get("notes", ()))
    title = page["title"] if front else f"{page['title']} · {pages['front']['title']}"
    links = (f'<a href="3d.html">3D map</a><a href="map.html">2D map</a>{news}{asked}<a href="{escape(repository)}" rel="noopener noreferrer">Source</a>')
    hero = page["hero"]
    return f"""<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta http-equiv="Content-Security-Policy" content="{POLICY}">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <meta name="description" content="{escape(page['lead'])}">
  <title>{escape(title)}</title>
  <link rel="icon" href="data:,">
  <link rel="stylesheet" href="pages.css">
  <script type="module" src="pages.js"></script>
</head>
<body>
  <header class="{'front' if front else 'update'}">
    <nav aria-label="Site"><a class="name" href="./"><span class="mark" aria-hidden="true">a</span>{escape(pages['front']['title'])}</a>{links}</nav>
    <figure class="hero">{_img(hero['file'], hero['alt'], sizes, lazy=False)}{_caption(hero)}</figure>
    <div class="title"><h1>{escape(page['title'])}</h1>{'' if front else f'<time datetime="{page["date"]}">{page["date"]}</time>'}<p>{escape(page['lead'])}</p>
      <p class="actions"><a href="3d.html">Explore in 3D</a><a class="quiet" href="map.html">Open the 2D map</a>{release}</p></div>
  </header>
  <main>
{chr(10).join(_section(section, sizes, credited) for section in page['section'])}
{f'<section class="notes"><h2>Everything in this update</h2><div class="groups">{notes}</div></section>' if notes else ''}
{_faq(page, credited)}
{_updates(pages, name)}
  </main>
  <footer><p>{escape(pages['front']['title'])} is free software. <a href="{escape(repository)}" rel="noopener noreferrer">Get the source</a>{' · <a href="credits.html">Credits</a>' if credited else ''}</p></footer>
</body>
</html>
""".encode()


def pages_plan(pages, sizes, repository, credited):
    """{file name: bytes} of every page; the front page is index.html."""
    return {("index" if name == "front" else name) + ".html": page_html(name, pages, sizes, repository, credited) for name in pages}
