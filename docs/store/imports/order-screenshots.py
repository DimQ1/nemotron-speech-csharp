"""Puts the pictures of every Store listing in the order of the imported CSV. A picture is known by its caption.

python docs/store/imports/order-screenshots.py <folder with cdt.sh> <page id> <submission id> <CSV that was imported> [language,language...]

An import keeps the pictures of a language in the order in which their uploads ended, and a second import does not move them. On the listing
page they are moved by dragging one onto another; the server stores every swap at once, without "Save". cdt.sh calls the chrome-devtools
command line of chrome-devtools-mcp, connected as docs/store/uno-store-release.md says. About 20 s per language.
"""
import csv, json, re, subprocess, sys, time
TOOL, PAGE, SUBMISSION, CSV = sys.argv[1:5]
ONLY = sys.argv[5].split(',') if len(sys.argv) > 5 else None
IDS = '1_en 8_ar 10_es 58_it 5_zh-cn 60_ko 9_de 67_nl 72_pl 74_pt-br 20_ru 91_tr 93_uk 18_fr 11_hi 12_ja 4_en-us 13_ar-sa 15_es-es 59_it-it 61_ko-kr 14_de-de 68_nl-nl 73_pl-pl 21_ru-ru 92_tr-tr 94_uk-ua 19_fr-fr 16_hi-in 17_ja-jp'
URL = 'https://partner.microsoft.com/ru-ru/dashboard/products/9NRQX69XCLPT/submissions/' + SUBMISSION + '/listings?languageid=%s&languagecode=%s'
FIND = "const all=[]; const walk = n => { for (const e of n.querySelectorAll('*')) { if (e.classList && e.classList.contains('screenshot-swap-container')) all.push(e); if (e.shadowRoot) walk(e.shadowRoot); } }; walk(document);"
BASH = 'C:/Program Files/Git/bin/bash.exe'  # plain "bash" is the one of WSL for a Windows program


def cdt(*a):
    return subprocess.run([BASH, 'cdt.sh', *a], cwd=TOOL, capture_output=True, encoding='utf-8', timeout=120).stdout
def js(code):
    out = cdt('evaluate_script', code, '--pageId', PAGE)
    m = re.search(r'```json\s*(.*?)\s*```', out, re.S)
    if not m: raise SystemExit('no answer: ' + out[:400])
    return json.loads(m[1])
norm = lambda s: re.sub(r'\s+', ' ', s).strip()
def captions(): return [norm(c) for c in js("() => { %s return [location.href, ...all.map(e => (e.innerText||'').trim())]; }" % FIND)]
t = list(csv.reader(open(CSV, encoding='utf-8-sig', newline=''))); cols = t[0][4:]; r = {x[0]: x[4:] for x in t[1:] if x}
def load(i, code, n):
    cdt('navigate_page', PAGE, '--type', 'url', '--url', URL % (i, code))
    for _ in range(20):
        time.sleep(2)
        got = captions()
        if got[0].endswith('languagecode=' + code) and len(got) == n + 1 and all(got): return got[1:]
    raise SystemExit(f'{code}: the page did not load: {got}')
bad = []
for entry in IDS.split():
    i, code = entry.split('_')
    if ONLY and code not in ONLY: continue
    col = [c.lower() for c in cols].index(code)
    want = [norm(c) for n in range(1, 31) if (c := r[f'DesktopScreenshotCaption{n}'][col])]
    now = load(i, code, len(want))
    assert sorted(now) == sorted(want), (code, now, want)
    swaps = []
    for k, w in enumerate(want):
        j = now.index(w)
        if j != k: now[k], now[j] = now[j], now[k]; swaps.append([j, k])
    if not swaps: print(code, 'in order', flush=True); continue
    for a, b in swaps:
        js("async () => { %s const dt = new DataTransfer(); const ev = (el, t) => el.dispatchEvent(new DragEvent(t, { bubbles: true, cancelable: true, composed: true, dataTransfer: dt })); const a = all[%d], b = all[%d]; ev(a, 'dragstart'); ev(b, 'dragenter'); ev(b, 'dragover'); ev(b, 'drop'); ev(a, 'dragend'); await new Promise(r => setTimeout(r, 1800)); return 1; }" % (FIND, a, b))
    ok = load(i, code, len(want)) == want
    print(code, len(swaps), 'swaps', 'ok' if ok else 'STILL WRONG', flush=True)
    if not ok: bad.append(code)
print('wrong:', bad or 'none')
