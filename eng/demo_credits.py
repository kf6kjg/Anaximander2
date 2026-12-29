"""The credits file a publisher hands to the map demo, and the page made from it (ADR 0089).

The renderer never reads this file and never learns where content came from: whoever publishes a render supplies the list beside the map folder,
and the static export (`demo.py --export DIR --credits FILE`) and the local launcher (`demo.py --credits FILE`) publish it. The file is checked
whole before anything is written or served; a file that is not exactly the shape below is refused, never repaired.

The file is a JSON list of entries, each an object with exactly these keys:

    title       the work's title (required)
    author      who made it (required)
    authorUrl   the author's page (optional, https only)
    sourceUrl   where the work was downloaded from (required, https only)
    licence     the licence's name, for example "CC BY 4.0" (required)
    licenceUrl  the licence's text (required, https only)
    changes     what was changed, as CC BY asks (optional)
"""

import html
import json
from pathlib import Path
import unicodedata
from urllib.parse import urlsplit

REQUIRED = ("title", "author", "sourceUrl", "licence", "licenceUrl")
OPTIONAL = ("authorUrl", "changes")
FIELDS = ("title", "author", "authorUrl", "sourceUrl", "licence", "licenceUrl", "changes")  # the order an entry is written in
URL_FIELDS = frozenset({"authorUrl", "sourceUrl", "licenceUrl"})
MAX_FILE_BYTES = 4 * 1024 * 1024
MAX_ENTRIES = 10000
MAX_TEXT = 1000
MAX_URL = 2048


class CreditsError(ValueError):
    """The credits file is not the documented shape; the message names the entry and the field."""


def invisible(c):
    """Control, format (bidirectional overrides, zero-width marks), surrogate, private-use and unassigned characters, and the line and paragraph
    separators: text that can reorder or hide what a credit says is refused, not shown."""
    return unicodedata.category(c)[0] == "C" or unicodedata.category(c) in ("Zl", "Zp")


def _no_duplicates(pairs):
    keys = [key for key, _ in pairs]
    if len(keys) != len(set(keys)):
        raise CreditsError("Credits file: an object repeats a key.")
    return dict(pairs)


def check_url(value, where):
    """An absolute `https:` URL with a host and no credentials, whitespace, control or format characters; anything else is refused."""
    if len(value) > MAX_URL or any(c.isspace() or invisible(c) or c == "\\" for c in value):
        raise CreditsError(f"{where} is not a plain URL.")
    try:
        parts = urlsplit(value)
        host = parts.hostname
        port = parts.port  # raises for a malformed port
    except ValueError:
        raise CreditsError(f"{where} is not a valid URL.") from None
    if parts.scheme != "https" or not value.startswith("https://"):
        raise CreditsError(f"{where} must be an https: URL.")
    if not host or parts.username is not None or parts.password is not None or port == 0:
        raise CreditsError(f"{where} must name a host and carry no user name or password.")
    return value


def parse_credits(raw):
    """The checked entries of a credits file's bytes: a list of dicts in FIELDS order, optional fields only when given. Raises CreditsError."""
    if len(raw) > MAX_FILE_BYTES:
        raise CreditsError("Credits file is too large.")
    try:
        data = json.loads(raw.decode("utf-8"), object_pairs_hook=_no_duplicates)
    except CreditsError:
        raise
    except (UnicodeError, ValueError):
        raise CreditsError("Credits file is not UTF-8 JSON.") from None
    if not isinstance(data, list) or not data:
        raise CreditsError("Credits file must be a JSON list of one or more entries.")
    if len(data) > MAX_ENTRIES:
        raise CreditsError(f"Credits file has more than {MAX_ENTRIES} entries.")
    entries = []
    for number, entry in enumerate(data, 1):
        where = f"Credits entry {number}"
        if not isinstance(entry, dict):
            raise CreditsError(f"{where} is not an object.")
        unknown = sorted(set(entry) - set(FIELDS))
        if unknown:
            raise CreditsError(f"{where} has unknown fields: {', '.join(unknown)}.")
        missing = [field for field in REQUIRED if field not in entry]
        if missing:
            raise CreditsError(f"{where} is missing {', '.join(missing)}.")
        checked = {}
        for field in FIELDS:
            if field not in entry:
                continue
            value = entry[field]
            if not isinstance(value, str) or not value.strip():
                raise CreditsError(f"{where}: {field} must be non-empty text.")
            value = value.strip()
            if field in URL_FIELDS:
                check_url(value, f"{where}: {field}")
            elif len(value) > MAX_TEXT or any(invisible(c) for c in value):
                raise CreditsError(f"{where}: {field} is too long or holds control, format or invisible characters.")
            checked[field] = value
        entries.append(checked)
    return entries


def load_credits(path):
    """Read and check a credits file (a regular file, not a link). Raises CreditsError or OSError."""
    path = Path(path)
    if path.is_symlink() or not path.is_file():
        raise CreditsError("Credits file must be a regular file.")
    with path.open("rb") as stream:
        return parse_credits(stream.read(MAX_FILE_BYTES + 1))


def credits_json(entries):
    """The file as checked: the parsed entries written again, so nothing the check did not read is published."""
    return (json.dumps(entries, indent=2, ensure_ascii=True) + "\n").encode()


# The page's own policy: it runs no script and loads only the shared style sheet. `frame-ancestors` is ignored in a <meta> policy, so it is left out.
CREDITS_POLICY = "default-src 'self'; script-src 'none'; style-src 'self'; img-src 'self' data:; connect-src 'none'; base-uri 'none'; form-action 'none'"


def _link(url, text):
    return f'<a href="{html.escape(url, quote=True)}" rel="noopener noreferrer">{html.escape(text)}</a>'


def credits_html(entries, static_site):
    """The credits page. `static_site`: link the viewers by their exported file names (classic.html, 3d.html) rather than the launcher's routes."""
    paths = (("map.html", "classic.html", "3d.html") if static_site else ("/", "/classic", "/3d"))
    items = []
    for entry in entries:
        author = _link(entry["authorUrl"], entry["author"]) if "authorUrl" in entry else html.escape(entry["author"])
        parts = [f'<cite>{html.escape(entry["title"])}</cite> by {author}',
                 f'{_link(entry["sourceUrl"], "Source")} · License: {_link(entry["licenceUrl"], entry["licence"])}']
        if "changes" in entry:
            parts.append(f'Changes: {html.escape(entry["changes"])}')
        items.append("    <li>" + "<br>".join(parts) + "</li>")
    nav = "".join(f'<a href="{path}">{name}</a>' for path, name in zip(paths, ("Leaflet", "Classic World Map", "3D")))
    return f"""<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta http-equiv="Content-Security-Policy" content="{CREDITS_POLICY}">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <meta name="referrer" content="no-referrer">
  <title>Anaximander · Credits</title>
  <link rel="icon" href="data:,">
  <link rel="stylesheet" href="style.css">
</head>
<body class="credits-page">
  <header>
    <a class="brand" href="{"./" if static_site else "/"}" aria-label="Anaximander map explorer"><span class="brand-icon" aria-hidden="true">a</span><span>Anaximander<small>MAP EXPLORER</small></span></a>
    <nav aria-label="Demo viewers" id="viewer-links">{nav}</nav>
  </header>
  <main>
    <article class="credits">
    <h1>Credits</h1>
    <p class="intro">The map shows these works, used under the licenses named. The list is supplied by whoever published this render.</p>
    <ul class="credit-list">
{chr(10).join(items)}
    </ul>
    </article>
  </main>
</body>
</html>
""".encode()
