"""Changes the pictures of the Store listings one by one on their pages, without "Import folder", then puts them in the wanted order.

python docs/store/imports/replace-screenshots.py <folder with cdt.sh> <page id> <submission id> <CSV that is in the draft> <new CSV> [language,language...]

Both CSV files come from make-listing-v*.py and lie in upload folders next to each other. Use it when Chrome refuses the folder (it cancels the
choice of a folder while Windows is locked) or when only some pictures changed. Every listing must hold the pictures of the first CSV; a
picture is known by its caption, a file with the same bytes is not sent again, a new caption takes the place of one that is gone. The server
stores every change at once, without "Save". One copy at a time: two on different pages disturb each other's uploads. About a minute per
language.
"""
import csv, hashlib, json, pathlib, re, subprocess, sys, time
TOOL, PAGE, SUBMISSION, OLD, NEW = sys.argv[1:6]
ONLY = sys.argv[6].split(',') if len(sys.argv) > 6 else None
IDS = '1_en 8_ar 10_es 58_it 5_zh-cn 60_ko 9_de 67_nl 72_pl 74_pt-br 20_ru 91_tr 93_uk 18_fr 11_hi 12_ja 4_en-us 13_ar-sa 15_es-es 59_it-it 61_ko-kr 14_de-de 68_nl-nl 73_pl-pl 21_ru-ru 92_tr-tr 94_uk-ua 19_fr-fr 16_hi-in 17_ja-jp'
URL = 'https://partner.microsoft.com/ru-ru/dashboard/products/9NRQX69XCLPT/submissions/' + SUBMISSION + '/listings?languageid=%s&languagecode=%s'
FIND = "const find = () => { const all=[]; const walk = n => { for (const e of n.querySelectorAll('*')) { if (e.classList && e.classList.contains('screenshot-swap-container')) all.push(e); if (e.shadowRoot) walk(e.shadowRoot); } }; walk(document); return all; }; const nap = ms => new Promise(r => setTimeout(r, ms)); const ready = e => !!e.querySelector('img.thumbnail-image') && !e.querySelector('he-progress');"
BASH = 'C:/Program Files/Git/bin/bash.exe'  # plain "bash" is the one of WSL for a Windows program


def cdt(*a):
    return subprocess.run([BASH, 'cdt.sh', *a], cwd=TOOL, capture_output=True, encoding='utf-8', timeout=170).stdout
def js(code):
    out = cdt('evaluate_script', code, '--pageId', PAGE, '--waitForStableDom', 'false')
    m = re.search(r'```json\s*(.*?)\s*```', out, re.S)
    if not m: raise SystemExit('no answer: ' + out[:400])
    return json.loads(m[1])
norm = lambda s: re.sub(r'\s+', ' ', s).strip()
def table(path):
    rows = list(csv.reader(open(path, encoding='utf-8-sig', newline='')))
    return [c.lower() for c in rows[0]], {r[0]: r for r in rows[1:] if r}, pathlib.Path(path).resolve().parent.parent
def shots(t, code):
    i = t[0].index(code)
    return [(norm(t[1][f'DesktopScreenshotCaption{n}'][i]), t[2] / t[1][f'DesktopScreenshot{n}'][i]) for n in range(1, 31) if t[1][f'DesktopScreenshot{n}'][i]]
digest = lambda p: hashlib.sha256(p.read_bytes()).hexdigest()
def load(i, code, n):
    """Opens the page and scrolls through the pictures: they load, and can be changed, only when they were on the screen."""
    for _ in range(3):
        cdt('navigate_page', PAGE, '--type', 'url', '--url', URL % (i, code))
        for _ in range(12):
            time.sleep(2)
            got = js("async () => { %s if (!location.href.endsWith('languagecode=%s')) return []; const all = find(); if (all.length !== %d) return []; for (const e of all) { e.scrollIntoView({block: 'center'}); await nap(150); } for (let k = 0; k < 40 && !find().every(ready); k++) await nap(250); return find().every(ready) ? find().map(e => (e.innerText || '').trim()) : []; }" % (FIND, code, n))
            if len(got) == n and all(got): return [norm(c) for c in got]
    raise SystemExit(f'{code}: the page did not load')
def uid_of(caption):
    lines = cdt('take_snapshot', PAGE).splitlines()
    for a, b in zip(lines, lines[1:]):
        if 'listing-screenshot-image' in a and caption in norm(b): return re.search(r'uid=(\S+)', a)[1]
    raise SystemExit('no picture with the caption ' + caption)


old, new = table(OLD), table(NEW)
bad = []
for entry in IDS.split():
    i, code = entry.split('_')
    if ONLY and code not in ONLY: continue
    begin = time.time()
    was, want = shots(old, code), shots(new, code)
    assert len(was) == len(want), (code, 'another number of pictures')
    there, names = dict(was), [c for c, _ in want]
    gone, fresh = [c for c in there if c not in names], [c for c in names if c not in there]
    now = load(i, code, len(want))
    done = 0
    for caption, path in want:
        if caption in now:
            if caption not in there or digest(there[caption]) == digest(path): continue  # changed by an earlier run, or the same file
            place = caption
        else: place = gone[fresh.index(caption)]
        k = now.index(place)
        for _ in range(3):  # the page answers a stored picture with a PUT of the listing asset
            js("() => { performance.clearResourceTimings(); return 1; }")
            cdt('upload_file', PAGE, uid_of(place), str(path).replace('\\', '/'))
            if js("async () => { %s for (let t = 0; t < 60; t++) { await nap(250); const e = find()[%d]; if (e && ready(e) && performance.getEntriesByType('resource').some(x => x.name.includes('/listingasset?'))) return 1; } return 0; }" % (FIND, k)): done += 1; break
        else: print(code, 'NO NEW PICTURE for', caption, flush=True); bad.append(code)
        if place != caption:
            js("async () => { %s [...find()[%d].querySelectorAll('he-button')].pop().click(); await nap(900); const t = document.getElementById('captionTextArea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(t, %s); t.dispatchEvent(new Event('input', {bubbles: true})); t.dispatchEvent(new Event('change', {bubbles: true})); await nap(300); t.closest('.modal-content').querySelector('.btn-primary').click(); await nap(1800); return 1; }" % (FIND, k, json.dumps(caption, ensure_ascii=False)))
            now[k] = caption
    swaps = []
    for k, w in enumerate(names):
        j = now.index(w)
        if j != k: now[k], now[j] = now[j], now[k]; swaps.append([j, k])
    if swaps:
        # the next swap must wait for the answer to the one before, otherwise the server mixes them up
        moved = js("async () => { %s let n = 0; for (const [x, y] of %s) { performance.clearResourceTimings(); const dt = new DataTransfer(); const ev = (el, t) => el.dispatchEvent(new DragEvent(t, { bubbles: true, cancelable: true, composed: true, dataTransfer: dt })); const a = find()[x], b = find()[y]; ev(a, 'dragstart'); ev(b, 'dragenter'); ev(b, 'dragover'); ev(b, 'drop'); ev(a, 'dragend'); for (let t = 0; t < 80; t++) { await nap(150); if (performance.getEntriesByType('resource').some(e => e.name.includes('listingasset/swap'))) { n++; break; } } await nap(400); } return n; }" % (FIND, json.dumps(swaps)))
        if moved != len(swaps): print(code, moved, 'of', len(swaps), 'swaps answered', flush=True)
    ok = load(i, code, len(want)) == names
    print(f'{code}: {done} pictures, {len(swaps)} swaps,', 'ok' if ok else 'STILL WRONG', f'{time.time() - begin:.0f} s', flush=True)
    if not ok: bad.append(code)
print('wrong:', bad or 'none')
