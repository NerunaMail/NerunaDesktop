"""
Browser tests for src/Client/Neruna.Desktop/Editor/editor.html in the engines behind the desktop WebView:
Chromium (= WebView2 on Windows) and WebKit (= macOS / Linux).

    docker run --rm -v "$PWD":/work -w /work mcr.microsoft.com/playwright/python:v1.55.0-noble \
        sh -c "pip install -q pytest pytest-playwright playwright==1.55.0 && pytest -q tests/editor"
"""
import pathlib
import pytest

EDITOR = pathlib.Path(__file__).resolve().parents[2] / "src/Client/Neruna.Desktop/Editor/editor.html"


@pytest.fixture(params=["chromium", "webkit"])
def page(request, playwright):
    browser = getattr(playwright, request.param).launch()
    page = browser.new_page()
    page.add_init_script("window.__nerunaMessages = []; window.__nerunaTestSink = m => window.__nerunaMessages.push(m);")
    page.goto(EDITOR.as_uri())
    page.evaluate("neruna.setContent('', 'Arial', 11, 'Nachricht schreiben')")
    yield page
    browser.close()


def last_state(page):
    page.wait_for_timeout(120)
    return page.evaluate("window.__nerunaMessages.filter(m => m.type === 'state').slice(-1)[0]")


def select_all(page):
    page.evaluate("""() => { const r = document.createRange(); r.selectNodeContents(document.getElementById('editor'));
                     const s = getSelection(); s.removeAllRanges(); s.addRange(r); }""")


def test_ready_and_default_font_is_exported(page):
    page.keyboard.type("Hallo Anna")
    html = page.evaluate("neruna.getHtml()")
    assert "font-family: Arial" in html and "font-size: 11pt" in html
    assert "Hallo Anna" in html
    assert page.evaluate("window.__nerunaMessages.some(m => m.type === 'ready')")


def test_bold_italic_underline_strikethrough(page):
    page.keyboard.type("Wichtig")
    select_all(page)
    for command in ["bold", "italic", "underline", "strikeThrough"]:
        page.evaluate(f"neruna.exec('{command}')")
    state = last_state(page)
    assert state["bold"] and state["italic"] and state["underline"] and state["strikethrough"]
    html = page.evaluate("neruna.getHtml()").lower()
    assert "bold" in html or "<b>" in html
    assert "italic" in html or "<i>" in html
    assert "underline" in html or "<u>" in html
    assert "line-through" in html or "<strike>" in html or "<s>" in html


def test_font_family_size_and_color_on_selection(page):
    page.keyboard.type("Text in Georgia")
    select_all(page)
    page.evaluate("neruna.font('Georgia')")
    page.evaluate("neruna.size(18)")
    page.evaluate("neruna.color('#c50f1f')")
    state = last_state(page)
    assert state["font"] == "Georgia"
    assert state["size"] == 18
    assert state["color"] == "#c50f1f"
    html = page.evaluate("neruna.getHtml()")
    assert "18pt" in html and "Georgia" in html
    assert "xx-large" not in html


def test_size_at_caret_applies_to_typed_text(page):
    page.keyboard.type("klein ")
    page.evaluate("neruna.size(24)")
    page.keyboard.type("GROSS")
    html = page.evaluate("neruna.getHtml()")
    assert "font-size: 24pt" in html and "GROSS" in html
    assert "​" not in html
    assert last_state(page)["size"] == 24


def test_lists_and_state(page):
    page.keyboard.type("Punkt")
    page.evaluate("neruna.exec('insertUnorderedList')")
    assert last_state(page)["bulletList"]
    assert "<ul" in page.evaluate("neruna.getHtml()")


def test_a_list_is_flush_with_the_text_before_it_and_in_the_sent_mail(page):
    page.keyboard.type("Vorher")
    page.keyboard.press("Enter")
    page.keyboard.type("Punkt")
    page.evaluate("neruna.exec('insertUnorderedList')")
    # The bullet starts where the text above starts (not 40px in, as browsers and mail programs do by themselves).
    left = page.evaluate("""() => { const e = document.getElementById('editor'); const ul = e.querySelector('ul');
                            return [e.firstElementChild.getBoundingClientRect().left, ul.getBoundingClientRect().left,
                                    parseFloat(getComputedStyle(ul).paddingLeft)]; }""")
    assert left[0] == left[1] and left[2] < 25
    html = page.evaluate("neruna.getHtml()")
    assert "padding-left: 1.3em" in html and "margin-left: 0" in html


def test_ctrl_enter_requests_send(page):
    page.keyboard.type("x")
    page.keyboard.press("Control+Enter")
    assert page.evaluate("window.__nerunaMessages.some(m => m.type === 'send')")


def test_quoted_html_keeps_formatting_and_cannot_run_scripts(page):
    page.evaluate("""neruna.setContent('<div><br></div><blockquote><b>Original</b><img src="x" onerror="window.__pwned=1"></blockquote>', 'Arial', 11, '')""")
    page.wait_for_timeout(200)
    assert page.evaluate("window.__pwned === undefined")
    assert "<b>Original</b>" in page.evaluate("neruna.getHtml()")


def test_empty_detection(page):
    assert page.evaluate("neruna.isEmpty()")
    page.keyboard.type("a")
    assert not page.evaluate("neruna.isEmpty()")


def test_signature_is_replaced_above_the_quote_not_in_it(page):
    page.evaluate("""neruna.setContent('<div><br></div><div><br></div><div id="neruna-signature"><b>Anna</b></div><div><br></div><div>Von: Lea</div><div>Zitat</div>', 'Arial', 11, '')""")
    page.keyboard.type("Hallo Lea")
    page.evaluate("neruna.setSignature('<i>Anna Muster</i><br>Example AG')")
    html = page.evaluate("neruna.getHtml()")
    assert "<i>Anna Muster</i><br>Example AG" in html
    assert "<b>Anna</b>" not in html
    assert html.index("Hallo Lea") < html.index("Anna Muster") < html.index("Zitat")

    page.evaluate("neruna.setSignature('')")
    html = page.evaluate("neruna.getHtml()")
    assert "Anna Muster" not in html and "Zitat" in html and "Hallo Lea" in html


def test_signature_container_is_created_when_missing(page):
    page.evaluate("neruna.setContent('<div>Text</div>', 'Arial', 11, '')")
    page.evaluate("neruna.setSignature('Gruss')")
    assert page.evaluate("document.querySelector('#neruna-signature').textContent") == "Gruss"


def test_insert_image(page):
    page.evaluate("neruna.setContent('', 'Arial', 11, '')")
    page.evaluate("neruna.insertImage('data:image/png;base64,iVBORw0KGgo=')")
    assert 'src="data:image/png;base64,iVBORw0KGgo="' in page.evaluate("neruna.getHtml()")


def test_body_html_has_no_font_wrapper(page):
    page.keyboard.type("Anna Muster")
    body = page.evaluate("neruna.getBodyHtml()")
    assert "Anna Muster" in body and "font-family" not in body


def test_a_new_paragraph_stands_apart_from_a_wrapped_line(page):
    # (Typing into the empty editor must already create a paragraph block, not loose text.)
    # A line long enough to wrap, Enter, then a second paragraph.
    page.evaluate("document.getElementById('editor').style.width = '300px'")
    page.click("#editor")
    page.keyboard.type("Diese Zeile ist so lang, dass sie im schmalen Editor automatisch umbricht und weiterläuft.")
    page.keyboard.press("Enter")
    page.keyboard.type("Zweiter Absatz")
    gaps = page.evaluate("""() => {
        const blocks = [...document.getElementById('editor').children];
        const r1 = document.createRange(); r1.selectNodeContents(blocks[0]);
        const lines = [...r1.getClientRects()];
        const tops = [...new Set(lines.map(l => Math.round(l.top)))].sort((a, b) => a - b);
        const lineStep = tops[1] - tops[0];
        const r2 = document.createRange(); r2.selectNodeContents(blocks[1]);
        const paragraphStep = Math.round(r2.getClientRects()[0].top) - tops[tops.length - 1];
        return { lineStep, paragraphStep };
    }""")
    assert gaps["paragraphStep"] > gaps["lineStep"] * 1.3, gaps

    # Recipients see the same spacing: it is in the exported HTML, on the paragraphs only.
    html = page.evaluate("neruna.getBodyHtml()")
    assert html.count("margin: 0px 0px 0.5em") == 2 or html.count("margin: 0 0 0.5em") == 2, html


def test_dark_theme_inverts_the_page_but_not_the_mail(page):
    page.click("#editor")
    page.keyboard.type("Hallo")
    page.evaluate("neruna.setDark(true)")
    assert "invert" in page.evaluate("getComputedStyle(document.documentElement).filter")
    html = page.evaluate("neruna.getHtml()")
    assert "color: #000000" in html and "invert" not in html
    page.evaluate("neruna.setDark(false)")
    assert page.evaluate("getComputedStyle(document.documentElement).filter") == "none"


def test_a_text_template_goes_to_the_last_caret_position(page):
    page.click("#editor")
    page.keyboard.type("Hallo Welt")
    for _ in range(4):
        page.keyboard.press("ArrowLeft")
    # Focus leaves the page (the template menu); the caret position is remembered.
    page.evaluate("document.activeElement.blur()")
    page.evaluate("neruna.insertHtml('<b>schöne </b>')")
    text = page.evaluate("document.getElementById('editor').textContent").replace("\u200b", "").replace("\xa0", " ")
    # Exactly between "Hallo " and "Welt" (trailing spaces of inserted HTML are the browser's business).
    assert text.startswith("Hallo schöne") and text.endswith("Welt"), text


def test_a_shortcut_with_two_colons_becomes_the_template(page):
    page.evaluate("neruna.setShortcuts({'TEL': '<table><tr><td>Name</td><td></td></tr></table>'})")
    page.click("#editor")
    page.keyboard.type("Notiz: tel::")
    html = page.evaluate("neruna.getBodyHtml()")
    assert "<table" in html and "tel::" not in html, html
    assert "Notiz:" in html
    # Unknown shortcuts and words without "::" stay as typed.
    page.keyboard.type(" xy:: tel:")
    assert "xy:: tel:" in page.evaluate("document.getElementById('editor').textContent")


FORM = ('<p>Anruf</p><table><tbody>'
        '<tr><td><p>Name</p></td><td><p><br></p></td></tr>'
        '<tr><td><p>Tel</p></td><td><p><br></p></td></tr></tbody></table>')


def test_a_template_with_a_form_is_filled_in_with_tab(page):
    page.click("#editor")
    page.evaluate(f"neruna.insertHtml('{FORM}')")
    # The caret lands in the first empty cell; Tab moves on (to the end of a filled cell), Tab in the last cell adds a row.
    page.keyboard.type("Anna Muster")
    page.keyboard.press("Tab")
    page.keyboard.type("x")
    page.keyboard.press("Shift+Tab")
    page.keyboard.press("Tab")
    page.keyboard.press("Tab")
    page.keyboard.type("044 123 45 67")
    page.keyboard.press("Tab")
    page.keyboard.type("Firma")
    rows = page.evaluate("[...document.querySelectorAll('#editor tr')].map(r => [...r.cells].map(c => c.textContent.trim()))")
    assert rows == [["Name", "Anna Muster"], ["Telx", "044 123 45 67"], ["Firma", ""]], rows


def test_focus_without_caret_starts_above_signature_and_quote(page):
    # A fresh reply: empty line, signature, quote – focus puts the caret at the very start.
    page.evaluate("""neruna.setContent('<div><br></div><div id="neruna-signature">Anna</div><blockquote>Original</blockquote>', 'Arial', 11, '')""")
    page.evaluate("document.activeElement && document.activeElement.blur(); getSelection().removeAllRanges()")
    page.evaluate("neruna.focus()")
    page.keyboard.type("Danke!")
    text = page.evaluate("document.getElementById('editor').innerText")
    assert text.lstrip().startswith("Danke!"), text
    assert text.index("Danke!") < text.index("Anna") < text.index("Original")


def test_a_picture_is_resized_by_its_grip_and_keeps_its_proportions(page):
    # A 400 × 200 picture, inserted like a logo.
    url = page.evaluate("""() => { const c = document.createElement('canvas'); c.width = 400; c.height = 200;
                         const g = c.getContext('2d'); g.fillStyle = '#0f6cbd'; g.fillRect(0, 0, 400, 200); return c.toDataURL('image/png'); }""")
    page.evaluate(f"neruna.insertImage({url!r})")
    page.wait_for_function("document.querySelector('#editor img') && document.querySelector('#editor img').complete")
    img = page.locator("#editor img")
    img.click()
    grip = page.locator("#neruna-image-grip")
    assert grip.is_visible()
    box = grip.bounding_box()
    x, y = box["x"] + box["width"] / 2, box["y"] + box["height"] / 2
    page.mouse.move(x, y)
    page.mouse.down()
    page.mouse.move(x - 100, y + 300, steps=5)  # vertical movement does not matter: proportions stay
    page.mouse.up()
    size = page.evaluate("() => { const i = document.querySelector('#editor img'); return [i.getAttribute('width'), i.getAttribute('height')]; }")
    assert size == ["300", "150"]
    assert page.locator("#neruna-image-size").inner_text() == "300 × 150 px"
    html = page.evaluate("neruna.getBodyHtml()")
    assert 'width="300"' in html and 'height="150"' in html
    assert "neruna-image" not in html  # frame and grip are never part of the mail
    assert page.evaluate("window.__nerunaMessages.some(m => m.type === 'changed')")

    # Clicking into the text hides the grip.
    page.locator("#editor").click(position={"x": 5, "y": 5})
    assert not grip.is_visible()


REPLY = ('<div><br></div><div id="neruna-signature"><div>Anna Muster</div></div>'
         '<div><br></div><div><br></div><div id="neruna-quote"><b>Von:</b> Marco</div><div><div>Bitte bis Freitag bestätigen.</div></div>')


def test_ai_reads_own_text_quote_and_selection(page):
    page.evaluate("html => neruna.setContent(html, 'Arial', 11, '')", '<div>Hallo Marco</div><div>Gern bestätige ich.</div>' + REPLY)
    texts = page.evaluate("JSON.parse(neruna.texts())")
    assert texts["own"] == "Hallo Marco\nGern bestätige ich."
    assert "Bitte bis Freitag" in texts["quote"] and "Anna Muster" not in texts["own"]
    assert texts["selection"] == ""
    page.evaluate("""() => { const t = document.querySelector('#editor div').firstChild; const r = document.createRange();
                     r.setStart(t, 6); r.setEnd(t, 11); const s = getSelection(); s.removeAllRanges(); s.addRange(r); }""")
    assert page.evaluate("JSON.parse(neruna.texts())")["selection"] == "Marco"


def test_ai_replaces_own_text_but_keeps_signature_and_quote_and_can_be_undone(page):
    page.evaluate("html => neruna.setContent(html, 'Arial', 11, '')", '<div>alter Text</div>' + REPLY)
    assert page.evaluate("neruna.replaceText('<div>Neuer Text</div><div><br></div>', false)") == "ok"
    html = page.evaluate("neruna.getBodyHtml()")
    assert "Neuer Text" in html and "alter Text" not in html
    assert html.index("Neuer Text") < html.index("Anna Muster") < html.index("Bitte bis Freitag")
    page.evaluate("document.execCommand('undo')")
    assert "alter Text" in page.evaluate("neruna.getBodyHtml()")


def test_ai_replaces_only_the_selection(page):
    page.evaluate("html => neruna.setContent(html, 'Arial', 11, '')", '<div>Hallo Marco, danke.</div>')
    assert page.evaluate("neruna.replaceText('Lea', true)") == "none"  # nothing marked
    page.evaluate("""() => { const t = document.querySelector('#editor div').firstChild; const r = document.createRange();
                     r.setStart(t, 6); r.setEnd(t, 11); const s = getSelection(); s.removeAllRanges(); s.addRange(r); }""")
    assert page.evaluate("neruna.replaceText('Lea', true)") == "ok"
    assert "Hallo Lea, danke." in page.evaluate("document.getElementById('editor').textContent")


def drop_file(page, ctrl=False):
    page.evaluate("""ctrl => {
        const dt = new DataTransfer();
        dt.items.add(new File(['Hallo'], 'offerte.txt', { type: 'text/plain' }));
        const editor = document.getElementById('editor');
        const box = editor.getBoundingClientRect();
        const options = { dataTransfer: dt, clientX: box.left + 5, clientY: box.top + 5, ctrlKey: ctrl, bubbles: true, cancelable: true };
        editor.dispatchEvent(new DragEvent('dragover', options));
        editor.dispatchEvent(new DragEvent('drop', options));
    }""", ctrl)


def test_dropped_files_go_to_the_app_and_are_never_opened(page):
    page.keyboard.type("Siehe Datei")
    drop_file(page, ctrl=True)
    drop = page.evaluate("window.__nerunaMessages.filter(m => m.type === 'filedrop').slice(-1)[0]")
    assert drop["ctrl"] is True and drop["count"] == 1
    assert page.evaluate("window.__nerunaMessages.some(m => m.type === 'dragging')")
    assert page.url.endswith("editor.html")


def test_link_is_inserted_where_the_files_were_dropped(page):
    page.keyboard.type("Ende")
    drop_file(page)
    page.evaluate("neruna.insertAtDrop('<a href=\"file:///C:/Projekte/offerte.txt\">C:\\\\Projekte\\\\offerte.txt</a>')")
    html = page.evaluate("neruna.getBodyHtml()")
    assert 'href="file:///C:/Projekte/offerte.txt"' in html
    assert html.index("offerte.txt") < html.index("Ende")


def test_dropped_files_without_path_are_read_for_attaching(page):
    drop_file(page)
    page.evaluate("neruna.readDroppedFiles(1000)")
    page.wait_for_timeout(200)
    data = page.evaluate("window.__nerunaMessages.filter(m => m.type === 'filedata').slice(-1)[0]")
    assert data["name"] == "offerte.txt" and data["data"].startswith("data:")


def caret_box(page):
    return page.evaluate("""() => { const c = document.getElementById('neruna-caret');
                     if (!c || getComputedStyle(c).display === 'none') return null;
                     const r = c.getBoundingClientRect(); return { left: r.left, top: r.top, height: r.height }; }""")


def test_linux_caret_is_drawn_where_the_text_goes(page):
    page.evaluate("neruna.drawCaret(true)")
    page.evaluate("neruna.focus()")
    assert page.evaluate("getComputedStyle(document.getElementById('editor')).caretColor") == "rgba(0, 0, 0, 0)"

    # An empty mail: the caret stands at the start of the first line.
    empty = caret_box(page)
    assert empty is not None and empty["height"] >= 10

    page.keyboard.type("Hallo Anna")
    after = caret_box(page)
    assert after["left"] > empty["left"] + 30 and abs(after["top"] - empty["top"]) < 4

    # A new (empty) line: further down, back at the left.
    page.keyboard.press("Enter")
    below = caret_box(page)
    assert below["top"] > after["top"] + 8 and below["left"] < after["left"]

    # Marked text shows as a selection, not with a caret; leaving the text hides it as well.
    select_all(page)
    page.wait_for_timeout(50)
    assert caret_box(page) is None
    page.keyboard.press("End")
    page.wait_for_timeout(50)
    assert caret_box(page) is not None
    page.evaluate("document.activeElement.blur()")
    page.wait_for_timeout(50)
    assert caret_box(page) is None


def test_linux_caret_stays_when_the_mouse_only_passes_over_the_text(page):
    page.evaluate("neruna.drawCaret(true)")
    page.evaluate("neruna.focus()")
    page.keyboard.type("Hallo Anna, wie geht es dir?")
    page.wait_for_timeout(50)
    at_end = caret_box(page)

    move_caret_to_start = """() => { const r = document.createRange(); r.setStart(document.getElementById('editor').firstChild.firstChild || document.getElementById('editor').firstChild, 0);
                              r.collapse(true); const s = getSelection(); s.removeAllRanges(); s.addRange(r); }"""
    # Hovering (no button) and the view moving the caret meanwhile: it goes back to where it was.
    page.evaluate("document.getElementById('editor').dispatchEvent(new MouseEvent('mousemove', { bubbles: true, buttons: 0 }))")
    page.evaluate(move_caret_to_start)
    page.wait_for_timeout(80)
    assert caret_box(page)["left"] == at_end["left"]

    # A click (button down) moves it.
    page.evaluate("document.getElementById('editor').dispatchEvent(new MouseEvent('mousedown', { bubbles: true, buttons: 1 }))")
    page.evaluate(move_caret_to_start)
    page.wait_for_timeout(80)
    assert caret_box(page)["left"] < at_end["left"] - 30


def links(page):
    return page.evaluate("Array.from(document.querySelectorAll('#editor a')).map(a => [a.getAttribute('href'), a.textContent])")


def test_a_typed_address_becomes_a_link_on_space_and_enter(page):
    page.keyboard.type("Siehe https://neruna.org/preise. Und ")
    page.keyboard.type("www.neruna.org")
    page.keyboard.press("Enter")
    page.keyboard.type("weiter")
    assert links(page) == [["https://neruna.org/preise", "https://neruna.org/preise"], ["https://www.neruna.org", "www.neruna.org"]]
    text = page.evaluate("document.getElementById('editor').innerText")
    assert "preise. Und" in text and "weiter" in text
    # The text typed after the link is not part of it.
    assert page.evaluate("Array.from(document.querySelectorAll('#editor a')).every(a => !a.textContent.includes('Und') && !a.textContent.includes('weiter'))")


def test_typing_on_does_not_link_ordinary_words(page):
    page.keyboard.type("Hallo Anna, bis bald. ")
    assert links(page) == []


def test_undo_takes_the_link_back(page):
    page.keyboard.type("https://neruna.org ")
    assert len(links(page)) == 1
    page.keyboard.press("Control+z" if page.context.browser.browser_type.name == "chromium" else "Meta+z")
    page.wait_for_timeout(50)
    # Chromium undoes the link (the text stays); WebKit's Ctrl/Meta mapping varies, so only Chromium is strict.
    if page.context.browser.browser_type.name == "chromium":
        assert links(page) == []
        assert page.evaluate("document.getElementById('editor').innerText").strip() == "https://neruna.org"


def paste_text(page, text):
    page.evaluate("""t => { const d = new DataTransfer(); d.setData('text/plain', t);
                    document.getElementById('editor').dispatchEvent(new ClipboardEvent('paste', { clipboardData: d, bubbles: true, cancelable: true })); }""", text)


def paste_files(page, files, uris=None, text=None):
    """files: [(name, mime type, content)] as the page sees a clipboard with files."""
    page.evaluate("""([files, uris, text]) => { const d = new DataTransfer();
                    files.forEach(([n, t, c]) => d.items.add(new File([c], n, { type: t })));
                    if (uris) d.setData('text/uri-list', uris);
                    if (text) d.setData('text/plain', text);
                    const e = new ClipboardEvent('paste', { clipboardData: d, bubbles: true, cancelable: true });
                    document.getElementById('editor').dispatchEvent(e); window.__pasteHandled = e.defaultPrevented; }""",
                  [files, uris, text])


def messages(page, kind):
    page.wait_for_timeout(150)
    return page.evaluate(f"window.__nerunaMessages.filter(m => m.type === '{kind}')")


def test_a_pasted_file_goes_to_the_app_and_its_content_comes_as_an_attachment(page):
    page.keyboard.type("Anbei: ")
    paste_files(page, [["offerte.pdf", "application/pdf", "%PDF-1.4"]])
    assert page.evaluate("window.__pasteHandled")
    paste = messages(page, "filepaste")[-1]
    assert paste["count"] == 1 and paste["uris"] == []
    # No path from the system clipboard: the app asks the page for the content.
    assert page.evaluate("neruna.usePastedFiles(1000000)") == "1"
    data = messages(page, "filedata")
    assert data and data[-1]["name"] == "offerte.pdf" and data[-1]["data"].startswith("data:application/pdf")
    assert "offerte" not in page.evaluate("neruna.getHtml()")


def test_copied_files_with_paths_are_handed_over_as_uris(page):
    paste_files(page, [], uris="file:///home/anna/Offerte.pdf\r\nfile:///home/anna/Plan.png", text="/home/anna/Offerte.pdf")
    assert messages(page, "filepaste")[-1]["uris"] == ["file:///home/anna/Offerte.pdf", "file:///home/anna/Plan.png"]
    assert "Offerte" not in page.evaluate("neruna.getHtml()")


def test_a_screenshot_without_a_file_goes_into_the_text(page):
    paste_files(page, [["image.png", "image/png", "png"]])
    assert messages(page, "filepaste")  # the app first looks for a file behind it
    page.evaluate("neruna.usePastedFiles(1000000)")
    assert messages(page, "image")[-1]["data"].startswith("data:image/png")


def test_plain_text_is_pasted_as_text_not_as_a_file(page):
    paste_text(page, "Guten Tag")
    assert not messages(page, "filepaste")  # (a synthetic paste inserts nothing itself; the browser does that)


def test_pasted_addresses_become_links(page):
    page.keyboard.type("Link: ")
    paste_text(page, "https://neruna.org/de/ und <b>www.example.com</b>")
    assert links(page) == [["https://neruna.org/de/", "https://neruna.org/de/"], ["https://www.example.com", "www.example.com"]]
    assert page.evaluate("document.querySelectorAll('#editor b').length") == 0  # plain text stays plain


def test_an_address_pasted_onto_a_selection_links_the_selection(page):
    page.keyboard.type("Preise")
    select_all(page)
    paste_text(page, "https://neruna.org/preise")
    assert links(page) == [["https://neruna.org/preise", "Preise"]]


def test_lines_after_a_list_are_paragraphs_with_spacing(page):
    page.keyboard.type("Vorher")
    page.keyboard.press("Enter")
    page.keyboard.type("Punkt")
    page.evaluate("neruna.exec('insertUnorderedList')")
    page.keyboard.press("End")
    page.keyboard.press("Enter")
    page.keyboard.type("Zwei")
    page.keyboard.press("Enter")
    page.keyboard.press("Enter")
    page.keyboard.type("Nachher")
    page.keyboard.press("Enter")
    page.keyboard.type("Weiter")
    # The list and the lines after it are blocks of their own (not inside the line the list was made from), so each
    # line after the list gets the paragraph spacing – in the editor and in the sent mail.
    tags = page.evaluate("Array.from(document.getElementById('editor').children).map(e => e.tagName + ':' + e.textContent)")
    assert tags == ["DIV:Vorher", "UL:PunktZwei", "DIV:Nachher", "DIV:Weiter"]
    html = page.evaluate("neruna.getHtml()")
    assert 'margin: 0px 0px 0.5em;">Nachher' in html and 'margin-bottom: 0.5em; padding-left' in html


def paste_html(page, html):
    page.evaluate("""html => { const data = new DataTransfer(); data.setData('text/html', html);
                     document.getElementById('editor').dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true })); }""", html)


def test_text_copied_from_the_dark_reading_pane_loses_the_dark_colours(page):
    paste_html(page, '<div style="color: rgb(230, 230, 230); background-color: rgb(41, 41, 41);">Hallo '
                     '<span style="color: rgb(220, 0, 0);">rot</span> <a href="https://example.org" style="color: rgb(108, 184, 246);">Link</a></div>'
                     '<div style="background-color: rgb(0, 90, 160);"><span style="color: rgb(255, 255, 255);">Knopf</span></div>'
                     '<img src="x" onerror="window.__pwned=1">')
    page.wait_for_timeout(200)
    html = page.evaluate("document.getElementById('editor').innerHTML")
    assert "Hallo" in html and "230, 230, 230" not in html and "41, 41, 41" not in html and "108, 184, 246" not in html
    assert "rgb(220, 0, 0)" in html  # the sender's own colour stays
    assert "255, 255, 255" in html and "0, 90, 160" in html  # white on its own coloured box stays
    assert page.evaluate("window.__pwned === undefined")


def test_ordinary_html_is_pasted_by_the_browser(page):
    paste_html(page, '<b>Fett</b>')
    page.wait_for_timeout(100)
    # Without dark colours the handler leaves the paste alone (a synthetic event inserts nothing by itself).
    assert "Fett" not in page.evaluate("document.getElementById('editor').innerHTML")


@pytest.mark.parametrize("command,key,value,off,default", [
    ("color", "color", "#c00000", "#000000", "#000000"),
    ("highlight", "highlight", "#ffff00", "transparent", ""),
])
def test_a_colour_is_switched_on_and_off_at_the_caret(page, command, key, value, off, default):
    page.keyboard.type("vor ")
    page.evaluate(f"neruna.{command}('{value}')")
    assert last_state(page)[key] == value  # before anything is typed: the button shows it
    page.evaluate("neruna.focus()")
    page.keyboard.type("farbig")
    assert last_state(page)[key] == value
    page.evaluate(f"neruna.{command}('{off}')")
    assert last_state(page)[key] == default
    page.keyboard.type("normal")
    assert last_state(page)[key] == default
    assert page.evaluate("document.getElementById('editor').textContent").replace("\u00a0", " ").replace("\u200b", "") == "vor farbignormal"
    html = page.evaluate("neruna.getHtml()")
    assert "\u200b" not in html and html.count("farbig") == 1
    page.keyboard.press("ArrowLeft")
    assert last_state(page)[key] == default
    for _ in range(8):
        page.keyboard.press("ArrowLeft")
    assert last_state(page)[key] == value


@pytest.mark.parametrize("command,key,value,off,default", [
    ("color", "color", "#c00000", "#000000", "#000000"),
    ("highlight", "highlight", "#ffff00", "transparent", ""),
])
def test_a_colour_is_switched_on_and_off_for_a_marked_word(page, command, key, value, off, default):
    page.keyboard.type("eins zwei drei")
    for _ in range(5):
        page.keyboard.press("ArrowLeft")
    for _ in range(4):
        page.keyboard.press("Shift+ArrowLeft")
    page.evaluate(f"neruna.{command}('{value}')")
    assert last_state(page)[key] == value
    page.evaluate(f"neruna.{command}('{off}')")
    assert last_state(page)[key] == default
    assert page.evaluate("getSelection().toString()") == "zwei"


def test_bold_then_italic_at_the_caret_survive_the_focus_going_to_the_toolbar_and_back(page):
    page.keyboard.type("vor ")
    for command in ["bold", "italic"]:
        page.evaluate("document.getElementById('editor').blur()")
        page.evaluate("neruna.focus()")
        page.evaluate(f"neruna.exec('{command}')")
    page.evaluate("document.getElementById('editor').blur()")
    page.evaluate("neruna.focus()")
    page.keyboard.type("nach")
    state = last_state(page)
    assert state["bold"] and state["italic"]
    assert page.evaluate("document.getElementById('editor').textContent").replace("\u00a0", " ") == "vor nach"


def test_quote_marks_the_line_and_enter_twice_leaves_it(page):
    page.keyboard.type("Vorher")
    page.keyboard.press("Enter")
    page.keyboard.type("Zitiert")
    page.evaluate("neruna.exec('quote')")
    assert last_state(page)["quote"]
    page.keyboard.press("End")
    page.keyboard.press("Enter")
    page.keyboard.type("auch")
    page.keyboard.press("Enter")
    page.keyboard.press("Enter")
    page.keyboard.type("Antwort")
    assert not last_state(page)["quote"]
    assert page.evaluate("Array.from(document.querySelectorAll('#editor > *')).map(e => e.tagName + ':' + e.textContent)") == [
        "DIV:Vorher", "BLOCKQUOTE:Zitiertauch", "DIV:Antwort"]
    html = page.evaluate("neruna.getHtml()")
    assert '<blockquote type="cite" style="margin: 1ex 0; padding: 0.4ex 1ex; border-left: 2px solid #729fcf;">' in html


def test_quote_of_several_lines_is_taken_back_line_by_line_and_undone(page):
    lines = "Array.from(document.querySelectorAll('#editor div')).map(e => e.textContent)"
    for line in ["eins", "zwei", "drei"]:
        page.keyboard.type(line)
        if line != "drei":
            page.keyboard.press("Enter")
    select_all(page)
    page.evaluate("neruna.exec('quote')")
    assert page.evaluate("document.querySelectorAll('#editor > blockquote[type=cite] > div').length") == 3
    page.evaluate("neruna.exec('undo')")
    assert page.evaluate("document.querySelectorAll('#editor blockquote').length") == 0
    page.evaluate("neruna.exec('redo')")
    assert page.evaluate("document.querySelectorAll('#editor > blockquote[type=cite] > div').length") == 3
    select_all(page)
    page.evaluate("neruna.exec('quote')")
    assert page.evaluate("document.querySelectorAll('#editor blockquote').length") == 0
    assert page.evaluate(lines) == ["eins", "zwei", "drei"]


def test_quote_splits_in_the_middle_to_answer_there(page):
    page.evaluate("neruna.setContent('<blockquote type=\"cite\"><div>eins</div><div>zwei</div></blockquote>', 'Arial', 11, '')")
    page.evaluate("getSelection().collapse(document.querySelector('#editor blockquote div').firstChild, 4)")
    page.keyboard.press("Enter")
    page.keyboard.press("Enter")
    page.keyboard.type("Antwort")
    assert page.evaluate("Array.from(document.querySelectorAll('#editor > *')).filter(e => e.textContent).map(e => e.tagName + ':' + e.textContent)") == [
        "BLOCKQUOTE:eins", "DIV:Antwort", "BLOCKQUOTE:zwei"]
    assert page.evaluate("document.querySelectorAll('#editor blockquote[type=cite]').length") == 2


def test_quote_takes_a_whole_list_and_an_empty_text(page):
    page.evaluate("neruna.exec('quote')")
    page.keyboard.type("x")
    assert page.evaluate("document.querySelector('#editor > blockquote[type=cite] > div').textContent") == "x"
    page.evaluate("neruna.setContent('<ul><li>a</li><li>b</li></ul>', 'Arial', 11, '')")
    select_all(page)
    page.evaluate("neruna.exec('quote')")
    assert page.evaluate("document.querySelectorAll('#editor > blockquote[type=cite] > ul > li').length") == 2
    page.evaluate("neruna.exec('quote')")
    assert page.evaluate("document.querySelectorAll('#editor > ul > li').length") == 2
