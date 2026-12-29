"""Looks for what nobody uses any more: styles, ids, texts, commands and files. Also that every comment is in English."""
import glob, os, re, sys
os.chdir(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..'))
read = lambda f: open(f, encoding='utf-8').read()
js, html, css, texts = read('ui/app.js'), read('ui/index.html'), read('ui/app.css'), read('ui/i18n.js')
desktop = ''.join(read(f) for f in sorted(glob.glob('src/*.cs')))
selectors = re.sub(r'\{[^{}]*\}', ' ', css)
found = []
def look(name, rest): print(('ok   ' if not rest else 'FAIL ') + name, rest or ''); found.extend(rest)

ids = set(re.findall(r'\bid="([^"]+)"', html)) | set(re.findall(r"\.id = '(\w+)'", js))
others = lambda i: js + css + re.sub(r'\bid="' + re.escape(i) + '"', '', html)
look('Every id is used', [i for i in ids if not re.search(r'\b' + re.escape(i) + r'\b', others(i)) and not re.match(r'part(Drive|Cpu)', i)])
look('Every id exists', sorted(set(re.findall(r"\$\('(\w+)'\)", js)) - ids) + sorted(set(re.findall(r'#([A-Za-z][\w-]*)', selectors)) - ids))
look('Every style is used', [c for c in set(re.findall(r'\.([a-zA-Z][\w-]*)', selectors)) if not re.search(r'\b' + re.escape(c) + r'\b', js + html)])
look('Every variable of the styles is used', [v for v in set(re.findall(r'(--[\w-]+)\s*:', css)) if 'var(' + v not in css + html])
look('Every name in the page code is used', [f for f in set(re.findall(r'(?:function|const|let)\s+(\w+)', js)) if len(re.findall(r'\b' + f + r'\b', js)) == 1])
keys = [k[1:-1].replace("\\'", "'") for k in re.findall(r"\[('(?:[^'\\]|\\.)*'|\"[^\"]*\"), ", texts)]
look('No text is translated twice', [k for k in set(keys) if keys.count(k) > 1])
sent, known = set(re.findall(r"send\('(\w+)'", js)) | {'ready'}, set(re.findall(r'case "(\w+)":', read('src/MainWindow.cs')))
look('The page and the desktop side know the same commands', sorted(sent ^ known))
code = [f for p in ('src/*.cs', 'setup/*.cs', 'tests/*.cs', 'tests/*/*.cs', 'tests/*.py', 'src/*.py', 'ui/app.js', 'ui/app.css', 'ui/index.html') for f in glob.glob(p)]
comments = lambda f: re.findall(r'(?<![:"\'])//[^\n]*|/\*.*?\*/|<!--.*?-->|(?m:^\s*#[^\n]*)', read(f), re.S)
spanish = re.compile(r'[áéíóúñ¿¡]|\b(el|los|las|una|para|que|con|del|esta|cuando|pero)\b', re.I)
look('Every comment is in English', [f + ': ' + c[:60] for f in code if not f.endswith('tidy.py') for c in comments(f) if spanish.search(c)])
look('Nothing was left for later', [f for f in code if not f.endswith('tidy.py') and re.search(r'\b(TODO|FIXME|HACK)\b|console\.log|debugger;', read(f))])
versions = {re.search(r'(\d+\.\d+\.\d+)\.0', read(f)).group(1) for f in ('src/Program.cs', 'src/app.manifest', 'setup/Setup.cs', 'setup/Open.cs', 'setup/setup.manifest', 'setup/open.manifest') for _ in [0]}
look('Every part has the same version', sorted(versions) if len(versions) > 1 else [])
sys.exit(len(found))
