#!/usr/bin/env python3
"""Text tool for the unofficial Japanese patch of "Terrors to Unveil - Day Off".

The repository only ever contains Japanese (translation/ja.json). English is read from YOUR installed copy
of the game into work/ (git-ignored) so translators can see the source text locally.

Commands
  extract  Read the installed game -> work/source_en.json            (English, local only)
  sheet    Build/refresh work/worksheet.json + work/worksheet.txt      (English + current Japanese, local only)
  apply    Merge work/tr/*.json drafts + worksheet -> translation/ja.json (Japanese only, committed)
  check    Check translation/ja.json (format, up to date with the worksheet, entries the game has changed since)
           and report untranslated or suspicious units
  hash     Print the text key used for a string (debug)

Typical flow
  python tools/ttu_text.py extract [--game "D:\\SteamLibrary\\steamapps\\common\\Terrors to Unveil - Day Off"]
  python tools/ttu_text.py sheet
  (edit work/worksheet.json "ja" fields, or put {"U0001": "...", ...} files in work/tr/)
  python tools/ttu_text.py apply
  python tools/ttu_text.py check

The worksheet is where translations live: sheet never changes a translation in it (an emptied "ja" stays empty;
"sheet --from-ja" copies translations from translation/ja.json into empty units, e.g. after taking over someone
else's ja.json), and apply imports each draft file of work/tr/ once (it is then moved to work/tr/applied/).
When the game changes the English of a unit, sheet does not take over the old translation; it keeps it in "jaOld"
for reference (table entries always; scene texts when the changed text is the only one at its place). A translated
unit that is no longer in the game stays in the worksheet with "removed": true; its translation is not applied.

Text keys must match TextKey in src/TTU.DayOff.JP.Plugin/Translation.cs exactly:
  normalize: CRLF -> LF, then strip ' ', '\\t', '\\n', '\\r' at both ends
  key      : 64-bit FNV-1a over the UTF-16 code units, lowercase 16-digit hex
"""
import argparse
import collections
import glob
import json
import os
import re
import struct
import sys
import time

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
WORK = os.path.join(REPO, 'work')
SOURCE = os.path.join(WORK, 'source_en.json')
SHEET = os.path.join(WORK, 'worksheet.json')
SHEET_TXT = os.path.join(WORK, 'worksheet.txt')
DRAFTS = os.path.join(WORK, 'tr')
JA_JSON = os.path.join(REPO, 'translation', 'ja.json')
APP_ID = '3587490'
GAME_FOLDER = 'Terrors to Unveil - Day Off'
DEFAULT_GAME = os.path.join(r'C:\Program Files (x86)\Steam\steamapps\common', GAME_FOLDER)
PATCH_VERSION = '1.0.0'

# ---------------------------------------------------------------------------------------------------------------
# Text key (shared with the C# plugin)
# ---------------------------------------------------------------------------------------------------------------
FNV_OFFSET = 14695981039346656037
FNV_PRIME = 1099511628211
MASK64 = (1 << 64) - 1


def normalize(s):
    if '\r' in s:
        s = s.replace('\r\n', '\n')
    return s.strip(' \t\n\r')


def text_key(s):
    n = normalize(s).encode('utf-16-le', 'surrogatepass')
    h = FNV_OFFSET
    for i in range(0, len(n), 2):
        h ^= n[i] | (n[i + 1] << 8)
        h = (h * FNV_PRIME) & MASK64
    return format(h, '016x')


def has_ascii_letter(s):
    return re.search(r'[A-Za-z]', s) is not None


# Longest string the plugin looks up by text key (Translation.TryTranslateText), in UTF-16 code units.
MAX_TEXT_LENGTH = 4000


def utf16_len(s):
    return len(s.encode('utf-16-le', 'surrogatepass')) // 2


# ---------------------------------------------------------------------------------------------------------------
# Game location
# ---------------------------------------------------------------------------------------------------------------
def _steam_libraries():
    libs = []
    try:
        import winreg
        for hive, sub, val in ((winreg.HKEY_CURRENT_USER, r'Software\Valve\Steam', 'SteamPath'),
                               (winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath')):
            try:
                with winreg.OpenKey(hive, sub) as k:
                    p = winreg.QueryValueEx(k, val)[0]
                    if p and os.path.isdir(p):
                        libs.append(os.path.normpath(p))
            except OSError:
                pass
    except ImportError:
        pass
    for steam in list(libs):
        vdf = os.path.join(steam, 'steamapps', 'libraryfolders.vdf')
        if os.path.isfile(vdf):
            with open(vdf, encoding='utf-8', errors='replace') as f:
                for m in re.finditer(r'"path"\s+"([^"]+)"', f.read()):
                    libs.append(os.path.normpath(m.group(1).replace('\\\\', '\\')))
    seen, out = set(), []
    for l in libs:
        if l.lower() not in seen:
            seen.add(l.lower())
            out.append(l)
    return out


def find_game(arg):
    # A folder given explicitly must be right: silently reading another install would be confusing.
    for name, c in (('--game', arg), ('TTU_GAME_DIR', os.environ.get('TTU_GAME_DIR'))):
        if c:
            if os.path.isfile(os.path.join(c, GAME_FOLDER + '.exe')):
                return os.path.normpath(c)
            sys.exit(f'{name}: "{c}" does not contain "{GAME_FOLDER}.exe".')
    cands = []
    for lib in _steam_libraries():
        acf = os.path.join(lib, 'steamapps', f'appmanifest_{APP_ID}.acf')
        if os.path.isfile(acf):
            with open(acf, encoding='utf-8', errors='replace') as f:
                m = re.search(r'"installdir"\s+"([^"]+)"', f.read())
            if m:
                cands.append(os.path.join(lib, 'steamapps', 'common', m.group(1)))
    cands.append(DEFAULT_GAME)
    for c in cands:
        if c and os.path.isfile(os.path.join(c, GAME_FOLDER + '.exe')):
            return os.path.normpath(c)
    sys.exit('Game not found. Pass --game "<folder containing Terrors to Unveil - Day Off.exe>".')


def game_build_id(game):
    acf = os.path.join(os.path.dirname(os.path.dirname(game)), f'appmanifest_{APP_ID}.acf')
    if os.path.isfile(acf):
        with open(acf, encoding='utf-8', errors='replace') as f:
            m = re.search(r'"buildid"\s+"([0-9]+)"', f.read())
        if m:
            return m.group(1)
    return 'unknown'


# ---------------------------------------------------------------------------------------------------------------
# Raw serialized-data reader (for MonoBehaviours the type-tree generator cannot parse)
# ---------------------------------------------------------------------------------------------------------------
class Raw:
    def __init__(self, b):
        self.b, self.p = b, 0

    def align(self):
        self.p = (self.p + 3) & ~3

    def skip(self, n):
        self.p += n

    def i32(self):
        v = struct.unpack_from('<i', self.b, self.p)[0]
        self.p += 4
        return v

    def u8(self):
        v = self.b[self.p]
        self.p += 1
        return v

    def string(self):
        n = self.i32()
        if n < 0 or self.p + n > len(self.b):
            raise ValueError('bad string length')
        s = self.b[self.p:self.p + n].decode('utf-8')
        self.p += n
        self.align()
        return s

    def mono_head(self):
        self.skip(12)  # m_GameObject PPtr
        self.u8()      # m_Enabled
        self.align()
        self.skip(12)  # m_Script PPtr
        self.string()  # m_Name


def typewriter_paragraphs(raw):
    r = Raw(raw)
    r.mono_head()
    r.skip(12)  # textComponent PPtr
    r.skip(4)   # typingSpeed
    n = r.i32()
    if n < 0 or n > 10000:
        raise ValueError('bad array length')
    return [r.string() for _ in range(n)]


# UnityEngine.InputSystem.Key (Unity.InputSystem.dll); DoorScript shows the enum name in its prompt.
_KEYS = ('None Space Enter Tab Backquote Quote Semicolon Comma Period Slash Backslash LeftBracket RightBracket Minus '
         'Equals A B C D E F G H I J K L M N O P Q R S T U V W X Y Z Digit1 Digit2 Digit3 Digit4 Digit5 Digit6 Digit7 '
         'Digit8 Digit9 Digit0 LeftShift RightShift LeftAlt RightAlt LeftCtrl RightCtrl LeftMeta RightMeta ContextMenu '
         'Escape LeftArrow RightArrow UpArrow DownArrow Backspace PageDown PageUp Home End Insert Delete CapsLock NumLock '
         'PrintScreen ScrollLock Pause NumpadEnter NumpadDivide NumpadMultiply NumpadPlus NumpadMinus NumpadPeriod '
         'NumpadEquals Numpad0 Numpad1 Numpad2 Numpad3 Numpad4 Numpad5 Numpad6 Numpad7 Numpad8 Numpad9 F1 F2 F3 F4 F5 '
         'F6 F7 F8 F9 F10 F11 F12').split()


def input_key_name(v):
    return _KEYS[v] if isinstance(v, int) and 0 <= v < len(_KEYS) else str(v)


# ---------------------------------------------------------------------------------------------------------------
# extract
# ---------------------------------------------------------------------------------------------------------------
TEXT_SCRIPTS = {'TMPro.TextMeshProUGUI': 'tmp', 'TMPro.TextMeshPro': 'tmp', 'UnityEngine.UI.Text': 'text'}
# Script fields whose string values end up on screen (found by reading the game's scripts).
FIELD_SCRIPTS = {
    'LetterInspector': ['hintRotate', 'hintExit', 'hintRead', 'readingExitText'],
    'ItemInspector': ['hintRotate', 'hintPlace'],
    'CheckpointButtonFixed': ['unlockedText', 'lockedText'],
    'CheckpointButtonItem': ['displayName'],
}


def cmd_extract(args):
    import UnityPy
    from UnityPy.helpers.TypeTreeGenerator import TypeTreeGenerator

    game = find_game(args.game)
    data = os.path.join(game, GAME_FOLDER + '_Data')
    t0 = time.time()
    build_id = args.build_id or game_build_id(game)
    print('Game:', game, 'build', build_id)

    # --- scene list -------------------------------------------------------------------------------------------
    scenes = []
    env = UnityPy.load(os.path.join(data, 'globalgamemanagers'))
    for o in env.objects:
        if o.type.name == 'BuildSettings':
            scenes = [os.path.splitext(os.path.basename(p))[0] for p in o.read_typetree().get('scenes', [])]
    unity_version = env.objects[0].assets_file.unity_version if env.objects else '?'
    print(f'Unity {unity_version}, {len(scenes)} scenes')

    # --- localization tables --------------------------------------------------------------------------------
    aa = os.path.join(data, 'StreamingAssets', 'aa')
    shared = {}       # guid -> (collection name, {id: key})
    en_tables = {}    # collection name -> {id: (value, smart)}
    for bundle in sorted(glob.glob(os.path.join(glob.escape(aa), '**', '*.bundle'), recursive=True)):
        benv = UnityPy.load(bundle)
        for o in benv.objects:
            if o.type.name != 'MonoBehaviour':
                continue
            try:
                t = o.read_typetree()
            except Exception:
                continue
            if 'm_TableCollectionName' in t and 'm_Entries' in t:
                shared[t.get('m_TableCollectionNameGuidString', '')] = (
                    t['m_TableCollectionName'], {e['m_Id']: e['m_Key'] for e in t['m_Entries']})
            elif 'm_TableData' in t and t.get('m_LocaleId', {}).get('m_Code') == 'en':
                entries = {}
                for e in t['m_TableData']:
                    items = (e.get('m_Metadata') or {}).get('m_Items') or []
                    entries[e['m_Id']] = (e.get('m_Localized') or '', len(items) > 0)
                name = t['m_Name'][:-3] if t['m_Name'].endswith('_en') else t['m_Name']
                en_tables[name] = entries
    tables = {}
    keys_by_name = {n: k for (n, k) in shared.values()}
    for name in sorted(en_tables):
        keys = keys_by_name.get(name, {})
        if name not in keys_by_name:
            print(f'  warning: no shared table data for {name}')
        tables[name] = {str(i): {'key': keys.get(i, ''), 'en': v, 'smart': smart}
                        for i, (v, smart) in en_tables[name].items()}
    guid_to_name = {g: n for g, (n, _) in shared.items()}
    print(f'Tables: {len(tables)}, entries: {sum(len(v) for v in tables.values())}')

    # --- scenes and assets ------------------------------------------------------------------------------------
    gen = TypeTreeGenerator(unity_version)
    gen.load_local_game(game)

    def order(f):
        m = re.match(r'(level|sharedassets)([0-9]+)', f)
        return (0 if f.startswith('level') else 1, int(m.group(2)) if m else 0, f)

    files = sorted([f for f in os.listdir(data)
                    if (re.fullmatch(r'level[0-9]+', f) or f.endswith('.assets')) and os.path.isfile(os.path.join(data, f))],
                   key=order)
    texts = []
    refs = collections.defaultdict(lambda: collections.defaultdict(set))  # table -> id -> scenes
    door_keys = collections.Counter()
    problems = collections.Counter()

    for f in files:
        m = re.fullmatch(r'level([0-9]+)', f)
        scene = scenes[int(m.group(1))] if m and int(m.group(1)) < len(scenes) else f
        fenv = UnityPy.load(os.path.join(data, f))
        fenv.typetree_generator = gen
        sf = next(x for x in fenv.files.values() if hasattr(x, 'objects'))
        objs = list(sf.objects.values())

        go, tr_of_go, go_of_tr, father = {}, {}, {}, {}
        for o in objs:
            tn = o.type.name
            try:
                if tn == 'GameObject':
                    d = o.read()
                    go[o.path_id] = (d.m_Name, bool(d.m_IsActive))
                elif tn in ('Transform', 'RectTransform'):
                    d = o.read()
                    g = d.m_GameObject.path_id
                    tr_of_go[g] = o.path_id
                    go_of_tr[o.path_id] = g
                    father[o.path_id] = d.m_Father.path_id
            except Exception:
                problems[f'{tn} read'] += 1

        def where(gid):
            parts, active = [], True
            t = tr_of_go.get(gid)
            guard = 0
            while t and t in go_of_tr and guard < 40:
                name, act = go.get(go_of_tr[t], ('?', True))
                parts.append(name)
                active = active and act
                t = father.get(t)
                guard += 1
            if not parts:
                name, act = go.get(gid, ('?', True))
                parts, active = [name], act
            return scene + ':' + '/'.join(reversed(parts)), active

        localized_go = set()
        pending = []
        for o in objs:
            if o.type.name != 'MonoBehaviour':
                continue
            try:
                head = o.parse_monobehaviour_head()
                scr = head.m_Script.deref_parse_as_object()
                sname = (scr.m_Namespace + '.' if scr.m_Namespace else '') + scr.m_ClassName
            except Exception:
                problems['script head'] += 1
                continue
            gid = head.m_GameObject.path_id
            if sname in TEXT_SCRIPTS:
                try:
                    t = o.read_typetree()
                except Exception:
                    problems[f'{sname} typetree'] += 1
                    continue
                txt = t.get('m_text', t.get('m_Text', ''))
                if txt:
                    pending.append((gid, TEXT_SCRIPTS[sname], txt, bool(t.get('m_Enabled', 1))))
            elif sname == 'TypewriterEffect':
                try:
                    paras = typewriter_paragraphs(o.get_raw_data())
                except Exception:
                    problems['TypewriterEffect raw'] += 1
                    continue
                for p in paras:
                    pending.append((gid, 'typewriter', p, bool(head.m_Enabled)))
            elif sname == 'DoorScript':
                try:
                    t = o.read_typetree()
                except Exception:
                    problems['DoorScript typetree'] += 1
                    continue
                dt = t.get('doorTexts', {})
                key = input_key_name(t.get('controls', {}).get('openButton', 19))
                door_keys[(bool(dt.get('enabled')), key)] += 1
                if dt.get('enabled'):
                    for fld in ('openingText', 'closingText', 'lockText'):
                        s = dt.get(fld) or ''
                        if s:
                            pending.append((gid, 'door', s.replace('[BUTTON]', "'" + key + "'"), True))
            elif sname in FIELD_SCRIPTS:
                try:
                    t = o.read_typetree()
                except Exception:
                    problems[f'{sname} typetree'] += 1
                    continue
                for fld in FIELD_SCRIPTS[sname]:
                    s = t.get(fld) or ''
                    if isinstance(s, str) and s:
                        pending.append((gid, 'field:' + sname + '.' + fld, s, bool(head.m_Enabled)))
            elif sname == 'UnityEngine.Localization.Components.LocalizeStringEvent':
                localized_go.add(gid)
                try:
                    t = o.read_typetree()
                    ref = t.get('m_StringReference', {})
                    tname = ref.get('m_TableReference', {}).get('m_TableCollectionName', '')
                    if tname.startswith('GUID:'):
                        tname = guid_to_name.get(tname[5:], tname)
                    kid = ref.get('m_TableEntryReference', {}).get('m_KeyId', 0)
                    if tname and kid:
                        refs[tname][str(kid)].add(scene)
                except Exception:
                    problems['LocalizeStringEvent typetree'] += 1
            elif sname == 'LocalizedTypewriter':
                try:
                    t = o.read_typetree()
                    tc = t.get('textComponent', {}).get('m_PathID')
                    if tc:
                        # remember the target text's GameObject through its component id later
                        pending.append((('component', tc), 'localized-typewriter', '', True))
                    for ls in t.get('fullTextParagraphs', []):
                        tname = ls.get('m_TableReference', {}).get('m_TableCollectionName', '')
                        if tname.startswith('GUID:'):
                            tname = guid_to_name.get(tname[5:], tname)
                        kid = ls.get('m_TableEntryReference', {}).get('m_KeyId', 0)
                        if tname and kid:
                            refs[tname][str(kid)].add(scene)
                except Exception:
                    problems['LocalizedTypewriter typetree'] += 1

        # components driven by LocalizedTypewriter get their text from the tables
        comp_go = {}
        for gid_or_comp, kind, _, _ in pending:
            if kind == 'localized-typewriter':
                pid = gid_or_comp[1]
                o = sf.objects.get(pid)
                if o is not None:
                    try:
                        comp_go[pid] = o.parse_monobehaviour_head().m_GameObject.path_id
                        localized_go.add(comp_go[pid])
                    except Exception:
                        pass

        n_before = len(texts)
        for gid, kind, txt, enabled in pending:
            if kind == 'localized-typewriter':
                continue
            loc, active = where(gid)
            texts.append({'en': txt, 'kind': kind, 'where': loc, 'active': bool(active and enabled),
                          'localized': gid in localized_go and kind in ('tmp', 'text')})
        print(f'  {f:24s} {scene:28s} texts={len(texts) - n_before}')

    out = {
        'note': 'English source text extracted from a local game install. Do not commit or distribute.',
        'game': {'buildId': build_id, 'unity': unity_version, 'scenes': scenes},
        'tables': tables,
        'tableRefs': {t: {i: sorted(s) for i, s in d.items()} for t, d in refs.items()},
        'texts': texts,
    }
    os.makedirs(WORK, exist_ok=True)
    with open(SOURCE, 'w', encoding='utf-8') as fp:
        json.dump(out, fp, ensure_ascii=False, indent=1)
    print(f'Door prompts (enabled, key): {dict(door_keys)}')
    if problems:
        print('Problems:', dict(problems))
    print(f'Wrote {SOURCE}: {len(tables)} tables, {len(texts)} text occurrences ({time.time() - t0:.0f}s)')
    if not re.fullmatch(r'[0-9]+', build_id):
        print(f'WARNING: the Steam build ID of the game was not found (steamapps/appmanifest_{APP_ID}.acf). '
              'Run extract again with --build-id <number>: build.ps1 does not make a release without it.')


# ---------------------------------------------------------------------------------------------------------------
# sheet
# ---------------------------------------------------------------------------------------------------------------
def load_json(path, default=None):
    if not os.path.isfile(path):
        return default
    with open(path, encoding='utf-8-sig') as fp:
        return json.load(fp)


def save_json(path, obj, indent=1):
    """Writes the file under a temporary name and then replaces it, so a failed write leaves the old file intact."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + '.tmp'
    try:
        with open(tmp, 'w', encoding='utf-8', newline='\n') as fp:
            json.dump(obj, fp, ensure_ascii=False, indent=indent, sort_keys=False)
            fp.write('\n')
        os.replace(tmp, path)
    except UnicodeEncodeError as e:
        sys.exit(f'{path} was not written: a text contains half of a surrogate pair '
                 f'({e.object[e.start:e.end]!r}: a broken emoji or \\u escape). Fix it in the worksheet or the draft.')
    finally:
        if os.path.exists(tmp):
            try:
                os.remove(tmp)
            except OSError:
                pass


_SURROGATE = re.compile('[\ud800-\udfff]')


def has_lone_surrogate(s):
    """True when s holds half of a UTF-16 surrogate pair (a broken emoji, or a bad \\u escape in a JSON file):
    such a text cannot be written as UTF-8. (json joins a complete pair into one character.)"""
    return isinstance(s, str) and _SURROGATE.search(s) is not None


def build_units(src):
    """Group every English string by its normalized form. Order: tables in scene order, then scene texts."""
    scenes = src['game']['scenes']
    scene_idx = {s: i for i, s in enumerate(scenes)}
    refs = src.get('tableRefs', {})

    def table_rank(name):
        ids = refs.get(name, {})
        idx = [scene_idx.get(s, 999) for lst in ids.values() for s in lst]
        return (min(idx) if idx else 999, name)

    units = collections.OrderedDict()

    def add(en, use, where, active, smart=False):
        n = normalize(en)
        if not n or not has_ascii_letter(n):
            return
        u = units.get(n)
        if u is None:
            u = units[n] = {'en': en, 'uses': [], 'where': [], 'active': False, 'smart': False}
        if use not in u['uses']:
            u['uses'].append(use)
        if where and where not in u['where'] and len(u['where']) < 6:
            u['where'].append(where)
        u['active'] = u['active'] or active
        # Smart String / metadata on the English entry: the plugin cannot give its Japanese entry the same (check).
        u['smart'] = u['smart'] or smart

    for name in sorted(src['tables'], key=table_rank):
        for i, e in src['tables'][name].items():
            sc = refs.get(name, {}).get(i, [])
            add(e['en'], f't:{name}:{i}', f'table {name} key={e["key"].strip()!r}' + (f' scenes={",".join(sc)}' if sc else ''),
                True, bool(e.get('smart')))
    too_long = 0
    for t in src['texts']:
        if t['localized']:
            # replaced by the game's own localization at runtime; only worth a key if it equals a table string
            if normalize(t['en']) not in units:
                continue
        if utf16_len(t['en']) > MAX_TEXT_LENGTH:
            too_long += 1  # the plugin never looks such a text up
            continue
        add(t['en'], 'x:' + text_key(t['en']), f'{t["kind"]} {t["where"]}' + ('' if t['active'] else ' (inactive)'), t['active'])
    if too_long:
        print(f'warning: {too_long} scene text(s) longer than {MAX_TEXT_LENGTH} characters left out (the plugin cannot '
              'translate them by text key)')
    return units


def cmd_sheet(args):
    src = load_json(SOURCE)
    if src is None:
        sys.exit('Run "extract" first.')
    units = build_units(src)
    old = load_json(SHEET, {'units': []})
    old_units = old.get('units', [])
    old_by_en = {normalize(u['en']): u for u in old_units}
    # IDs are never given out twice (drafts refer to them), even when the unit with the highest ID disappears.
    next_id = max([int(old.get('nextId', 1))] + [int(u['id'][1:]) + 1 for u in old_units])
    ja = load_json(JA_JSON, {'tables': {}, 'texts': {}})
    ja_texts, ja_tables = ja.get('texts', {}), ja.get('tables', {})

    def table_ja(u):
        for use in u['uses']:
            if use.startswith('t:'):
                _, t, i = use.split(':', 2)
                v = ja_tables.get(t, {}).get(i)
                if v:
                    return v
        return ''

    out, changed, cleared, taken = [], [], [], []
    fresh = []  # new units without any translation (a scene text whose English has changed may be among them)
    for n, u in units.items():
        prev = old_by_en.get(n) or {}
        if prev:
            uid = prev['id']
        else:
            uid = f'U{next_id:04d}'
            next_id += 1
        # The worksheet's own translation wins, also when the translator has emptied it. apply stores every
        # translation under the key of its English text, so translation/ja.json only fills in units the worksheet
        # does not have yet (a fresh checkout), and empty ones with --from-ja.
        ja_now = ja_texts.get(text_key(u['en']), '')
        cur = (prev.get('ja') or '') if prev else ja_now
        if prev and not cur and ja_now:
            if args.from_ja:
                cur = ja_now
                taken.append(uid)
            else:
                cleared.append(uid)
        entry = {'id': uid, 'en': u['en'], 'ja': cur, 'skip': bool(prev.get('skip')) and not cur,
                 'active': u['active'], 'uses': u['uses'], 'where': u['where']}
        if u['smart']:
            entry['smart'] = True
        # A table entry translated in ja.json whose current English has no key there was translated from an older
        # English text: the game has changed it, and the old translation is only kept for reference ("jaOld").
        old_ja = '' if cur else (('' if ja_now else table_ja(u)) or prev.get('jaOld', ''))
        if old_ja:
            entry['jaOld'] = old_ja
            if not prev.get('jaOld'):
                changed.append(entry)
        elif not prev and not cur and not is_table_unit(u):
            fresh.append(entry)
        out.append(entry)

    # Translated units that are no longer in the game's text (changed or removed by an update, or not read by this
    # extract) stay in the worksheet, so their translation is never lost; apply and check leave them out.
    current = set(units)
    removed, newly_removed = [], []
    for u in old_units:
        if normalize(u['en']) in current or not (u.get('ja') or u.get('jaOld')):
            continue
        kept = dict(u, removed=True)
        removed.append(kept)
        if not u.get('removed'):
            newly_removed.append(kept)
    was = {}  # id of a unit with a new "jaOld" -> id of the removed unit it came from
    for e in changed:
        entries = {use for use in e['uses'] if use.startswith('t:')}
        for r in newly_removed:
            if entries & set(r['uses']):
                was.setdefault(e['id'], r['id'])
    # Scene texts have no id of their own: a changed one is recognised by its place, and only when exactly one new
    # untranslated text and exactly one removed translated text share it.
    scene_removed = [r for r in newly_removed if not is_table_unit(r)]
    for r in scene_removed:
        hits = [e for e in fresh if places(e) & places(r)]
        if len(hits) != 1 or any(x is not r and places(x) & places(hits[0]) for x in scene_removed):
            continue
        hits[0]['jaOld'] = r.get('ja') or r['jaOld']
        changed.append(hits[0])
        was[hits[0]['id']] = r['id']
    explained = set(was.values())
    gone = [r['id'] for r in newly_removed if r['id'] not in explained]

    out.extend(removed)
    out.sort(key=lambda x: x['id'])
    save_json(SHEET, {'note': 'Local worksheet with English source text. Do not commit or distribute.',
                      'gameBuild': src['game']['buildId'], 'nextId': next_id, 'units': out})
    with open(SHEET_TXT, 'w', encoding='utf-8', newline='\n') as fp:
        for u in out:
            flag = 'S' if u['skip'] else ('J' if u['ja'] else '-')
            act = ' [removed]' if u.get('removed') else ('' if u['active'] else ' [inactive]')
            fp.write(f'{u["id"]} {flag}{act} | {u["where"][0] if u["where"] else ""}\n')
            fp.write(f'    EN: {json.dumps(u["en"], ensure_ascii=False)}\n')
            if u['ja']:
                fp.write(f'    JA: {json.dumps(u["ja"], ensure_ascii=False)}\n')
            if u.get('jaOld'):
                fp.write(f'    OLD: {json.dumps(u["jaOld"], ensure_ascii=False)}\n')
    live = [u for u in out if not u.get('removed')]
    done = sum(1 for u in live if u['ja'])
    print(f'Worksheet: {len(live)} units ({done} translated, {sum(1 for u in live if u["skip"])} skipped'
          + (f'; {len(removed)} removed units kept' if removed else '') + f') -> {SHEET}')
    if taken:
        print(f'Took {len(taken)} translation(s) from translation/ja.json: {", ".join(taken[:20])}')
    if changed:
        ids = [e['id'] + (f' (was {was[e["id"]]})' if e['id'] in was else '') for e in changed]
        print(f'warning: the English of {len(changed)} translated unit(s) has changed; translate them again '
              f'(old translation in "jaOld"): {", ".join(ids[:20])}')
    if gone:
        print(f'warning: {len(gone)} translated unit(s) are no longer in the game; they stay in the worksheet with '
              f'"removed": true and are not applied (delete them when they are not needed): {", ".join(gone[:20])}')
    if cleared:
        print(f'note: {len(cleared)} unit(s) have no translation in the worksheet but one in translation/ja.json, '
              f'which the next apply removes. If that ja.json has translations you want to keep (e.g. from someone '
              f'else), run "sheet --from-ja" to copy them into the worksheet: {", ".join(cleared[:20])}')


def is_table_unit(u):
    return any(use.startswith('t:') for use in u.get('uses') or [])


def places(u):
    """Where a unit's text is shown, without the " (inactive)" note (it may change while the place stays)."""
    return {w[:-len(' (inactive)')] if w.endswith(' (inactive)') else w for w in u.get('where') or []}


# ---------------------------------------------------------------------------------------------------------------
# apply
# ---------------------------------------------------------------------------------------------------------------
def draft_files():
    """Draft files waiting in work/tr/ (not the ones already applied)."""
    if not os.path.isdir(DRAFTS):
        return []
    return sorted(os.path.join(DRAFTS, f) for f in os.listdir(DRAFTS)
                  if f.lower().endswith('.json') and os.path.isfile(os.path.join(DRAFTS, f)))


def load_drafts(paths):
    merged = {}
    for path in paths:
        try:
            d = load_json(path, {})
        except ValueError as e:  # not JSON, or not UTF-8
            sys.exit(f'{path}: not a UTF-8 JSON file ({e})')
        if not isinstance(d, dict):
            sys.exit(f'{path}: expected {{"U0001": "translation", ...}}')
        for k, v in d.items():
            if not re.fullmatch(r'U[0-9]{4,}', k):
                sys.exit(f'{path}: bad unit id {k!r}')
            if v is not None and not isinstance(v, str):
                sys.exit(f'{path}: {k}: a translation must be a string (or null to skip the unit)')
            if has_lone_surrogate(v):
                sys.exit(f'{path}: {k}: the translation contains half of a surrogate pair (a broken emoji or \\u escape)')
            merged[k] = v
    return merged


def build_ja(sheet):
    """translation/ja.json for the worksheet's translations (what apply writes; check compares with it)."""
    tables, texts = collections.defaultdict(dict), {}
    n_units = 0
    for u in sheet['units']:
        ja = u.get('ja') or ''
        if not ja or u.get('removed'):
            continue
        n_units += 1
        for use in u['uses']:
            if use.startswith('t:'):
                _, t, i = use.split(':', 2)
                tables[t][i] = ja
            else:
                texts[use[2:]] = ja
        # every unit also gets a text key, so baked-in copies of table strings are translated before the
        # game's localization refreshes them (and stray copies in other components are covered too)
        texts.setdefault(text_key(u['en']), ja)
    out = {
        'meta': {'version': PATCH_VERSION, 'gameBuild': sheet.get('gameBuild', 'unknown'), 'language': 'ja',
                 'note': 'Unofficial Japanese translation. Keys are Unity Localization entry ids and hashes of '
                         'the original strings; the original text is not included.'},
        'tables': {t: dict(sorted(d.items(), key=lambda kv: int(kv[0]))) for t, d in sorted(tables.items())},
        'texts': dict(sorted(texts.items())),
    }
    return out, n_units


def cmd_apply(args):
    sheet = load_json(SHEET)
    if sheet is None:
        sys.exit('Run "sheet" first.')
    paths = draft_files()
    drafts = load_drafts(paths)
    unknown = sorted(set(drafts) - {u['id'] for u in sheet['units']})
    if unknown:
        sys.exit('Draft ids that are not in the worksheet (run "sheet" first, or fix the drafts): ' + ', '.join(unknown[:20]))
    for u in sheet['units']:
        if u['id'] in drafts:
            v = drafts[u['id']]
            u['ja'] = v if isinstance(v, str) else ''
            u['skip'] = v is None
            if u['ja']:
                u.pop('jaOld', None)
    broken = [u['id'] for u in sheet['units'] if has_lone_surrogate(u.get('ja'))]
    if broken:
        sys.exit(f'{SHEET}: "ja" contains half of a surrogate pair (a broken emoji or \\u escape): '
                 + ', '.join(broken[:20]))
    stale = sorted(u['id'] for u in sheet['units'] if u.get('removed') and u['id'] in drafts)
    try:
        old_ja = load_json(JA_JSON)  # only for the note below: apply rewrites the file whatever it holds
    except (OSError, ValueError):
        old_ja = None
    old_texts = old_ja.get('texts') if isinstance(old_ja, dict) else None
    out, n_units = build_ja(sheet)
    save_json(JA_JSON, out, indent=1)
    save_json(SHEET, sheet)
    tables, texts = out['tables'], out['texts']
    print(f'Wrote {JA_JSON}: {n_units} units, {sum(len(d) for d in tables.values())} table entries, {len(texts)} text keys')
    if stale:
        print(f'warning: {len(stale)} draft translation(s) are for units that are no longer in the game ("removed": true '
              f'in the worksheet); they are kept there but not applied: {", ".join(stale[:20])}')
    if isinstance(old_texts, dict):
        dropped = [u['id'] for u in sheet['units']
                   if not u.get('ja') and not u.get('removed') and old_texts.get(text_key(u['en']))]
        if dropped:
            print(f'note: {len(dropped)} unit(s) without a translation in the worksheet had one in the previous '
                  f'translation/ja.json; it is no longer there: {", ".join(dropped[:20])}')
    # Each draft is imported once: from now on the worksheet holds these translations, and a later edit there must
    # not be overwritten by the old draft.
    if paths:
        done_dir = os.path.join(DRAFTS, 'applied')
        os.makedirs(done_dir, exist_ok=True)
        for p in paths:
            base = os.path.splitext(os.path.basename(p))[0]
            target, k = os.path.join(done_dir, base + '.json'), 1
            while os.path.exists(target):
                k += 1
                target = os.path.join(done_dir, f'{base}.{k}.json')
            os.replace(p, target)
        print(f'Moved {len(paths)} applied draft file(s) to {done_dir}')


# ---------------------------------------------------------------------------------------------------------------
# check
# ---------------------------------------------------------------------------------------------------------------
TAG_RE = re.compile(r'</?[a-zA-Z#][^<>]*>')
# Proper nouns / key names that may stay in Latin script.
ALLOWED_LATIN = {'discord', 'twitter', 'steam', 'terrors', 'unveil', 'morrow', 'creek', 'tales', 'escape', 'tab',
                 'align', 'center'}


def placeholders(s):
    """What selects each top-level {...} value ('{0}' -> '0', '{count:plural:...}' -> 'count'), nested braces included."""
    out, depth, start = [], 0, 0
    for i, c in enumerate(s):
        if c == '{':
            if depth == 0:
                start = i
            depth += 1
        elif c == '}' and depth:
            depth -= 1
            if depth == 0:
                out.append(re.split(r'[:|]', s[start + 1:i], maxsplit=1)[0].strip())
    if depth:
        out.append('{ (not closed)')
    return sorted(out)


def tags_of(s):
    return [t.lower() for t in TAG_RE.findall(s) if not re.match(r'</?align', t, re.I)]


def misplaced_tag(s):
    """A closing rich-text tag before any opening tag of its kind (e.g. moved to the wrong place)."""
    open_count = collections.Counter()
    for t in tags_of(s):
        m = re.match(r'<(/?)(#|[a-z-]+)', t)
        if not m:
            continue
        name = 'color' if m.group(2) == '#' else m.group(2)
        if m.group(1):
            if open_count[name] == 0:
                return t
            open_count[name] -= 1
        else:
            open_count[name] += 1
    return None


def edge_whitespace(s):
    body = s.strip(' \t\r\n')
    if not body:
        return s, ''
    start = s.index(body)
    return s[:start], s[start + len(body):]


def check_ja_format(ja):
    """Problems in the structure of translation/ja.json (what the plugin expects)."""
    problems = []
    meta = ja.get('meta') if isinstance(ja, dict) else None
    if not isinstance(meta, dict):
        return ['no "meta" object']
    if meta.get('version') != PATCH_VERSION:
        problems.append(f'meta.version is {meta.get("version")!r}, expected {PATCH_VERSION!r}')
    if not re.fullmatch(r'[0-9]+', str(meta.get('gameBuild', ''))):
        problems.append(f'meta.gameBuild is {meta.get("gameBuild")!r}, not a Steam build ID (extract --build-id)')
    tables, texts = ja.get('tables'), ja.get('texts')
    if not isinstance(tables, dict) or not isinstance(texts, dict):
        return problems + ['"tables" and "texts" must be objects']
    for t, d in tables.items():
        if not isinstance(d, dict):
            problems.append(f'table {t}: not an object')
            continue
        for i, v in d.items():
            if not re.fullmatch(r'[0-9]+', i) or not isinstance(v, str) or not v:
                problems.append(f'table {t} entry {i}: bad id or empty translation')
    for k, v in texts.items():
        if not re.fullmatch(r'[0-9a-f]{16}', k) or not isinstance(v, str) or not v:
            problems.append(f'text {k}: bad key or empty translation')
    return problems


def cmd_check(args):
    ja = load_json(JA_JSON)
    if not isinstance(ja, dict):
        sys.exit(f'{JA_JSON}: not found or not a JSON object.')
    problems = check_ja_format(ja)
    meta = ja['meta'] if isinstance(ja.get('meta'), dict) else {}
    ja_tables = ja['tables'] if isinstance(ja.get('tables'), dict) else {}
    ja_texts = ja['texts'] if isinstance(ja.get('texts'), dict) else {}
    print(f'translation/ja.json: version {meta.get("version")}, game build {meta.get("gameBuild")}, '
          f'{sum(len(d) for d in ja_tables.values() if isinstance(d, dict))} table entries, {len(ja_texts)} text keys')

    # Against the English of the installed game (work/source_en.json, local only).
    src = load_json(SOURCE)
    if src is not None:
        en_tables = src.get('tables', {})
        for t, d in ja_tables.items():
            for i in (d if isinstance(d, dict) else {}):
                e = en_tables.get(t, {}).get(i)
                if e is None:
                    problems.append(f'table {t} entry {i}: not in the game any more')
                elif text_key(e['en']) not in ja_texts:
                    problems.append(f'table {t} entry {i}: translated from an older English text (run sheet)')
                elif e.get('smart'):
                    # The plugin fills the game's preloaded Japanese tables entry by entry and cannot copy this.
                    problems.append(f'table {t} entry {i}: the English entry is a Smart String or has metadata, which '
                                    'the plugin does not support')
    else:
        print('note: no work/source_en.json; run extract to compare with the game')

    sheet = load_json(SHEET)
    if sheet is None:
        print('note: no worksheet; only the file format was checked')
        missing, issues, info = [], [], []
    else:
        if meta.get('gameBuild') != sheet.get('gameBuild'):
            print(f'note: ja.json was made for build {meta.get("gameBuild")}, worksheet is {sheet.get("gameBuild")}')
        pending = draft_files()
        if pending:
            problems.append(f'{len(pending)} draft file(s) in work/tr/ not applied yet (run apply)')
        expected, _ = build_ja(sheet)
        if expected['tables'] != ja_tables or expected['texts'] != ja_texts or expected['meta'] != meta:
            problems.append('translation/ja.json does not match the worksheet (run apply)')
        missing, issues, info = [], [], []
        for u in sheet['units']:
            if u.get('skip') or u.get('removed'):
                continue
            if not u.get('ja'):
                missing.append(u)
                continue
            en, j = u['en'], u['ja']
            if placeholders(en) != placeholders(j):
                issues.append((u['id'], 'placeholders differ'))
            if sorted(tags_of(en)) != sorted(tags_of(j)):
                issues.append((u['id'], 'rich-text tags differ'))
            elif misplaced_tag(j):
                issues.append((u['id'], f'rich-text tag {misplaced_tag(j)} closes before it opens'))
            latin = [w for w in re.findall(r'[A-Za-z]{4,}', j) if w.lower() not in ALLOWED_LATIN]
            if latin:
                issues.append((u['id'], 'Latin word left in Japanese: ' + ', '.join(latin[:3])))
            if j.count('\n') > max(en.count('\n') + 2, en.count('\n') * 2):
                issues.append((u['id'], f'many more line breaks than the original ({j.count(chr(10))} vs {en.count(chr(10))})'))
            if edge_whitespace(en) != edge_whitespace(j):
                info.append(u['id'])
    active_missing = [u for u in missing if u['active']]
    if sheet is not None:
        live = [u for u in sheet['units'] if not u.get('removed')]
        n_removed = len(sheet['units']) - len(live)
        print(f'Units: {len(live)}, translated: {sum(1 for u in live if u.get("ja"))}, '
              f'skipped: {sum(1 for u in live if u.get("skip"))}, missing: {len(missing)} ({len(active_missing)} active)'
              + (f'; {n_removed} removed units kept in the worksheet (not applied)' if n_removed else ''))
    for p in problems[: args.limit]:
        print(f'  problem: {p}')
    for u in missing[: args.limit]:
        print(f'  missing {u["id"]}{"" if u["active"] else " (inactive)"}: {json.dumps(u["en"][:80], ensure_ascii=False)}')
    for uid, msg in issues[: args.limit]:
        print(f'  {uid}: {msg}')
    if info:
        print(f'info: {len(info)} translation(s) start or end with other spaces/line breaks than their English '
              f'(may be intended): {", ".join(info[:10])}{" ..." if len(info) > 10 else ""}')
    if args.strict and (problems or active_missing or issues):
        sys.exit(1)


def cmd_hash(args):
    for s in args.text:
        print(text_key(s), json.dumps(normalize(s), ensure_ascii=False))


def main():
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest='cmd', required=True)
    p = sub.add_parser('extract')
    p.add_argument('--game')
    p.add_argument('--build-id', type=lambda v: v if re.fullmatch(r'[0-9]+', v) else ap.error('--build-id: digits only'),
                   help='Steam build ID of the installed game, when it cannot be read from the Steam library')
    p.set_defaults(fn=cmd_extract)
    p = sub.add_parser('sheet')
    p.add_argument('--from-ja', action='store_true',
                   help='copy translations from translation/ja.json into units whose "ja" is empty in the worksheet')
    p.set_defaults(fn=cmd_sheet)
    sub.add_parser('apply').set_defaults(fn=cmd_apply)
    p = sub.add_parser('check')
    p.add_argument('--limit', type=int, default=60)
    p.add_argument('--strict', action='store_true')
    p.set_defaults(fn=cmd_check)
    p = sub.add_parser('hash')
    p.add_argument('text', nargs='+')
    p.set_defaults(fn=cmd_hash)
    args = ap.parse_args()
    args.fn(args)


if __name__ == '__main__':
    main()
