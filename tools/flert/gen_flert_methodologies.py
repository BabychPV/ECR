"""FLERT flaring methodologies: legacy AF_Formulas/AF_Constants (NCalc) -> ECR Script (DESIGN-pi-composition-methodology v2, L2).

Everything customer-specific stays OUTSIDE git (human 10.12): the catalog folder ECR_FLERT_LEGACY_DIR (default
C:/EcrData/flert-legacy, or --dir) holds the inputs and receives the output; flert-provision reads the scripts from there.
  af_formulas.txt       name~MInfo~start~end~text   (read-only extract of the legacy AF_Formulas, MInfo_Name IN ('Flert','Common'))
  af_constants.txt      name~category~value~start~end~MInfo   (legacy AF_Constants, same filter)
  flert-subjects.json   subjects (code, row columns, key, date column, query), "versions" (methodology version dates) and
                        "sourSplit" (version date -> sour analyzer stream id -> share); written by hand
  parity-verified.json  per script text: sha256, months and rows compared with the legacy system (0 differing; written after Compare-FlertParity.ps1)
Output: <catalog>/scripts/<CODE>@<yyyy-mm-dd>.ecrs, one per methodology version.
The repository holds only a FICTIONAL catalog (tools/flert/example: invented formulas, constants, names and ids) used by CI.

Run:  python -X utf8 tools/flert/gen_flert_methodologies.py [--dir <catalog>]           (rewrites <catalog>/scripts)
      python -X utf8 tools/flert/gen_flert_methodologies.py [--dir <catalog>] --check   (exit 1 if scripts differ)

Translation rules (the legacy engine is NCalc over doubles; ECR Script in NumericMode Legacy reproduces double arithmetic and x/0 = 0):
  !F -> var F (dependency order);  CST.k -> const k (a map by row.Category when the value depends on the flare location);
  @GCV.X -> composition var GCV_X;  @Arg and bare Total/Duration/FlareUnitMode/IsPilot -> row.Arg, or a composition var for FG;
  if(a, b, c) -> (a ? b : c);  = and <> -> == and !=;  'text' -> "text".
"""
import collections
import datetime as dt
import json
import os
import re
import sys



def catalog_dir(argv):
    if '--dir' in argv:
        return argv[argv.index('--dir') + 1]
    return os.environ.get('ECR_FLERT_LEGACY_DIR') or 'C:/EcrData/flert-legacy'


LEGACY = catalog_dir(sys.argv)
REQUIRED = ('af_formulas.txt', 'af_constants.txt', 'flert-subjects.json')
_missing = [n for n in REQUIRED if not os.path.isfile(os.path.join(LEGACY, n))]
if _missing:
    sys.exit(f'FLERT catalog folder {LEGACY!r} lacks {", ".join(_missing)}: set ECR_FLERT_LEGACY_DIR or --dir to the folder with the '
             'legacy extract (outside git), or use tools/flert/example for the fictional catalog.')
with open(os.path.join(LEGACY, 'flert-subjects.json'), encoding='utf-8') as _f:
    CATALOG = json.load(_f)
VERSIONS = [dt.date.fromisoformat(v) for v in CATALOG.get('versions', ['2024-01-01', '2025-01-01'])]
ROW_ARGS = {'Total', 'Duration', 'FlareUnitMode', 'IsPilot', 'Category', 'CategoryFlare'}

# Composition args of the FG formulas (legacy: HSE400 calc result columns FG_Internal_<X> = HSE400 row F_<X>).
FG_COMPOSITION = {
    'MolecularWeight': 'F_MolecularWeight', 'Density': 'F_Density20', 'H2S_mass': 'F_H2S_mass',
    'EMercaptan_mass': 'F_EMercaptan_mass', 'nPMercaptan_mass': 'F_nPMercaptan_mass', 'nBMercaptan_mass': 'F_nBMercaptan_mass',
    'MMercaptan_mass': 'F_MMercaptan_mass', 'TotalSulphurContent': 'F_TotalSulphurContent',
}
FG_DENSITY_SLOTS = ['FG_Makat_Density', 'FG_HMB_Density', 'FG_Export_Density', 'FG_Internal_Density']

# HSE400 tables (ECR HSE400 template) and the indicator rows they have; a missing row reads as 0, as in legacy.
HSE400_ROWS = {
    'FG_Internal': set(FG_COMPOSITION.values()),
    'FG_HMB': set(FG_COMPOSITION.values()),
    'LPG_HMB': set(FG_COMPOSITION.values()),
    'LPG_Internal': set(FG_COMPOSITION.values()),
    'FG_Makat': {'F_MolecularWeight', 'F_Density_20', 'F_H2S_mass', 'F_EMercaptan_mass', 'F_TotalSulphurContent'},
    'FG_Export': {'F_MolecularWeight', 'F_Density20', 'F_H2S_mass', 'F_EMercaptan_mass', 'F_TotalSulphurContent'},
}

# Row names that differ per HSE400 table (the FG_Makat sheet spells density with an underscore: F_Density_20).
HSE400_ROW_ALIAS = {('FG_Makat', 'F_Density20'): 'F_Density_20'}

# B2/D1 fix (human 09.12): CONT_FG takes the composition of its fuel gas type (FLERT.dbo.FuelGasType Id -> HSE400 table, legacy
# density slot). LPG types go to the slot of their owner (assumption: LPG (HMB) -> HMB, LPG (Internal) -> Internal).
FUEL_TYPES = [(1, 'FG_Internal', 'FG_Internal_Density'), (2, 'FG_Makat', 'FG_Makat_Density'), (3, 'FG_HMB', 'FG_HMB_Density'),
              (4, 'FG_Export', 'FG_Export_Density'), (7, 'LPG_HMB', 'FG_HMB_Density'), (8, 'LPG_Internal', 'FG_Internal_Density')]

# Component columns of the legacy formulas (GCV_<X>) -> ECR COMPONENT code (FlertCompositionSchema.ComponentColumns).
COMPONENT_ALIAS = {'Carbon_Monoxide': 'CO', 'Hydrogen': 'H2', 'Oxygen': 'O2'}
LEGACY_ZERO = {'Helium', 'C2H6S'}

# Sour analyzer split from the catalog: version date -> stream id -> share of the column total.
SOUR_SPLIT = {dt.date.fromisoformat(k): v for k, v in CATALOG.get('sourSplit', {}).items()}

SG_TEXT_COLUMNS = {'Check1', 'Check2', 'Check3', 'Check4', 'Check5', 'An_Volmax', 'An_Vpred', 'An_SO2', 'An_SO2pred'}
SG_RESULT = ('Density,MolecularWeight,TotalSulphurContent,TotalSumComposition,Nitrogen_mass,CO2_mass,H2S_mass,Methane_mass,'
             'Ethane_mass,Propane_mass,IC4_1_mass,NC4_1_mass,IC5_1_mass,NC5_1_mass,C6_1_mass,Benzene_mass,C7_1_mass,Toluene_mass,'
             'C8_1_mass,pXylene_mass,EBenzene_mass,C9_1_mass,C10_1_mass,C11_1_mass,C12_1_mass,C13_1_mass,C14_1_mass,CN1_2_mass,'
             'CN2_2_mass,CN3_1_mass,MMercaptan_mass,EMercaptan_mass,nPMercaptan_mass,nBMercaptan_mass,CS2_mass,COS_mass,H2O_mass,'
             'TEGlycol_mass,SO2_mass,O2_mass,NH3_mass,H2_mass,CO_mass,C2H7NO_mass,Sulfur_mass,C2H6S2_mass,C3H8S2_mass,C4H10S2_mass,'
             'C4H11NO2_mass,TotalSumComposition_mass,FuelLowerHeating,TJThousand,GHGEmissionFactor,VolumeFlaredSourGas,EC_NO2_tonn,'
             'EC_NO_tonn,EC_Soot_tonn,EC_SO2_tonn,EC_H2S_tonn,EC_CO_tonn,EC_CH4_tonn,EC_C4H10S_tonn,EC_CH4S_tonn,EC_C5H8S_tonn,'
             'EC_C2H6S_tonn,EC_Wist_Wzv,EC_Wist,EC_Wzv,EC_NO2_gsec,EC_NO_gsec,EC_Soot_gsec,EC_SO2_gsec,EC_H2S_gsec,EC_CO_gsec,'
             'EC_CH4_gsec,EC_C4H10S_gsec,EC_CH4S_gsec,EC_C5H8S_gsec,EC_C2H6S_gsec,GHG_CO2_tonn,GHG_CH4_tonn,GHG_N2O_tonn').split(',')
FG_RESULT = ('EC_NO2_tonn,EC_NO_tonn,EC_Soot_tonn,EC_SO2_tonn,EC_H2S_tonn,EC_CO_tonn,EC_CH4_tonn,EC_C4H10S_tonn,EC_CH4S_tonn,'
             'EC_C5H8S_tonn,EC_C2H6S_tonn,EC_Wist_Wzv,EC_Wist,EC_Wzv,EC_NO2_gsec,EC_NO_gsec,EC_Soot_gsec,EC_SO2_gsec,EC_H2S_gsec,'
             'EC_CO_gsec,EC_CH4_gsec,EC_C4H10S_gsec,EC_CH4S_gsec,EC_C5H8S_gsec,EC_C2H6S_gsec,FG_Makat_tonn,FG_HMB_tonn,'
             'FG_Export_tonn,FG_Internal_tonn,FG_Total_tonn').split(',')


def unit_of(column):
    if column.endswith(('_tonn', '_tonne')):
        return 't'
    if column.endswith('_gsec'):
        return 'g_per_s'
    if column == 'Density':
        return 'kg_per_m3'
    if column == 'MolecularWeight':
        return 'g_per_mol'
    return 'one'


# ───────────────────────────── legacy extract ─────────────────────────────

def read_tilde(name, n):
    with open(os.path.join(LEGACY, name), encoding='utf-8-sig') as f:
        for line in f:
            line = line.rstrip('\r\n')
            if '~' not in line:
                continue
            p = line.split('~')
            if len(p) >= n:
                yield p


def day(s):
    return dt.datetime.strptime(s.strip()[:10], '%Y-%m-%d').date()


FORMULAS = collections.defaultdict(list)
for p in read_tilde('af_formulas.txt', 5):
    FORMULAS[p[0].strip()].append((day(p[2]), day(p[3]), '~'.join(p[4:]).strip()))

CONSTS = collections.defaultdict(list)
for p in read_tilde('af_constants.txt', 6):
    CONSTS[p[0].strip()].append((p[1].strip(), p[2], day(p[3]), day(p[4])))


def formula(name, when):
    found = sorted(((s, e, t) for s, e, t in FORMULAS.get(name, []) if s <= when <= e), key=lambda x: (-x[0].toordinal(), x[1]))
    if not found:
        raise KeyError(f'formula {name} @ {when}: no text')
    # Overlapping windows (only HSE30X_Cont_FG_EC_Wist in 2024): the narrower window is the version of that year.
    return found[0][2]


def const_values(name, when):
    """category -> raw value valid on the date (legacy: '_GCV_' constants ignore the category)."""
    out = {}
    for cat, val, s, e in CONSTS.get(name, []):
        if s <= when <= e:
            out[cat] = val
    if not out:
        raise KeyError(f'constant {name} @ {when}')
    return out


# ───────────────────────────── NCalc parser ─────────────────────────────

TOKEN = re.compile(r"""\s*(?:
    (?P<num>\d+\.\d*(?:[eE][-+]?\d+)?|\d+(?:[eE][-+]?\d+)?|\.\d+(?:[eE][-+]?\d+)?)
  | (?P<str>'[^']*')
  | (?P<gcv>@GCV\.\w+)
  | (?P<arg>@\w+)
  | (?P<ref>!\w+)
  | (?P<cst>CST\.\w+)
  | (?P<id>[A-Za-z_]\w*)
  | (?P<op>&&|\|\||<>|<=|>=|==|!=|[-+*/%(),<>=!])
)""", re.X)


def tokenize(text):
    text = text.strip().rstrip(';').strip()
    pos, out = 0, []
    while pos < len(text):
        m = TOKEN.match(text, pos)
        if not m or m.end() == pos:
            if text[pos:].strip() == '':
                break
            raise SyntaxError(f'bad token at {pos}: {text[pos:pos + 30]!r} in {text!r}')
        pos = m.end()
        kind = m.lastgroup
        out.append((kind, m.group(kind)))
    out.append(('end', ''))
    return out


class Parser:
    """NCalc precedence: || < && < equality/relational < additive < multiplicative < unary."""

    def __init__(self, text):
        self.t = tokenize(text)
        self.i = 0
        self.text = text

    def peek(self):
        return self.t[self.i]

    def take(self, value=None):
        tok = self.t[self.i]
        if value is not None and tok[1] != value:
            raise SyntaxError(f'expected {value!r}, got {tok!r} in {self.text!r}')
        self.i += 1
        return tok

    def parse(self):
        node = self.orx()
        if self.peek()[0] != 'end':
            raise SyntaxError(f'trailing {self.peek()!r} in {self.text!r}')
        return node

    def orx(self):
        node = self.andx()
        while self.peek()[1] in ('||',) or self.peek()[1].lower() == 'or':
            self.take()
            node = ('bin', '||', node, self.andx())
        return node

    def andx(self):
        node = self.cmp()
        while self.peek()[1] in ('&&',) or self.peek()[1].lower() == 'and':
            self.take()
            node = ('bin', '&&', node, self.cmp())
        return node

    def cmp(self):
        node = self.add()
        while self.peek()[1] in ('=', '==', '!=', '<>', '<', '<=', '>', '>='):
            op = {'=': '==', '<>': '!='}.get(self.take()[1], self.t[self.i - 1][1])
            node = ('bin', op, node, self.add())
        return node

    def add(self):
        node = self.mul()
        while self.peek()[1] in ('+', '-'):
            op = self.take()[1]
            node = ('bin', op, node, self.mul())
        return node

    def mul(self):
        node = self.unary()
        while self.peek()[1] in ('*', '/', '%'):
            op = self.take()[1]
            node = ('bin', op, node, self.unary())
        return node

    def unary(self):
        if self.peek()[1] in ('-', '!'):
            op = self.take()[1]
            return ('un', op, self.unary())
        if self.peek()[1].lower() == 'not':
            self.take()
            return ('un', '!', self.unary())
        return self.primary()

    def primary(self):
        kind, value = self.take()
        if kind == 'num':
            return ('num', value)
        if kind == 'str':
            return ('str', value[1:-1])
        if kind == 'gcv':
            return ('gcv', value[5:])
        if kind == 'arg':
            return ('arg', value[1:])
        if kind == 'ref':
            return ('ref', value[1:])
        if kind == 'cst':
            return ('cst', value[4:])
        if value == '(':
            node = self.orx()
            self.take(')')
            return node
        if kind == 'id':
            if self.peek()[1] == '(':
                self.take('(')
                args = []
                if self.peek()[1] != ')':
                    args.append(self.orx())
                    while self.peek()[1] == ',':
                        self.take(',')
                        args.append(self.orx())
                self.take(')')
                return ('call', value, args)
            if value.lower() in ('true', 'false'):
                return ('bool', value.lower())
            if value in ROW_ARGS:
                return ('arg', value)
            if value in FORMULAS:
                return ('ref', value)   # a bare formula name is its result (legacy HSE_TO_SG_SOR_GHG2 is written without '!')
            raise SyntaxError(f'unknown bare name {value!r} in {self.text!r}')
        raise SyntaxError(f'unexpected {value!r} in {self.text!r}')


FUNCS = {'pow': 'Pow', 'round': 'Round', 'floor': 'Floor', 'max': 'Max', 'min': 'Min', 'abs': 'Abs'}


def number(text):
    if text.startswith('.'):
        text = '0' + text
    if text.endswith('.'):
        text = text + '0'
    return text


def walk(node, visit):
    visit(node)
    kind = node[0]
    if kind == 'bin':
        walk(node[2], visit)
        walk(node[3], visit)
    elif kind == 'un':
        walk(node[2], visit)
    elif kind == 'call':
        for a in node[2]:
            walk(a, visit)


# ───────────────────────────── script writer ─────────────────────────────

class Ctx:
    """Name resolution of one methodology version."""

    def __init__(self, when, args):
        self.when = when
        self.args = args            # legacy @Arg name -> script expression
        self.consts = {}            # const name -> script declaration
        self.row_columns = set()
        self.used_args = set()      # legacy @Arg names the translated formulas read

    def const_ref(self, name):
        values = const_values(name, self.when)
        if name not in self.consts:
            if '_GCV_' in name or len(set(values.values())) == 1:
                self.consts[name] = f'const {name} = {literal(next(iter(values.values())))};'
            else:
                body = ', '.join(f'"{k}": {literal(v)}' for k, v in sorted(values.items()))
                self.consts[name] = f'const {name} = {{ {body} }};'
        return name if ('_GCV_' in name or len(set(values.values())) == 1) else f'{name}[flare]'

    def arg_ref(self, name):
        self.used_args.add(name)
        if name in self.args:
            return self.args[name]
        self.row_columns.add(name)
        return f'row.{name}'


def literal(raw):
    v = raw.strip()
    if v.lower() in ('true', 'false'):
        return v.lower()
    try:
        float(v)
        return number(v)
    except ValueError:
        return '"' + raw.replace('\\', '\\\\').replace('"', '\\"') + '"'


def emit(node, ctx, refs):
    kind = node[0]
    if kind == 'num':
        return number(node[1])
    if kind == 'str':
        return '"' + node[1] + '"'
    if kind == 'bool':
        return node[1]
    if kind == 'gcv':
        refs['gcv'].add(node[1])
        return 'GCV_' + node[1]
    if kind == 'arg':
        return ctx.arg_ref(node[1])
    if kind == 'ref':
        refs['ref'].add(node[1])
        return node[1]
    if kind == 'cst':
        return ctx.const_ref(node[1])
    if kind == 'un':
        return f'{node[1]}({emit(node[2], ctx, refs)})'
    if kind == 'bin':
        return f'({emit(node[2], ctx, refs)} {node[1]} {emit(node[3], ctx, refs)})'
    if kind == 'call':
        name = node[1].lower()
        args = [emit(a, ctx, refs) for a in node[2]]
        if name == 'if':
            if len(args) != 3:
                raise SyntaxError('if() needs 3 arguments')
            return f'({args[0]} ? {args[1]} : {args[2]})'
        if name not in FUNCS:
            raise SyntaxError(f'function {node[1]} is not ported')
        return f'{FUNCS[name]}({", ".join(args)})'
    raise ValueError(node)


def chain(names, ctx, gcv_needed):
    """Formulas reachable from `names`, translated, in dependency order: [(name, script_expr)]."""
    order, state, texts = [], {}, {}

    def visit(name):
        if state.get(name) == 2:
            return
        if state.get(name) == 1:
            raise ValueError(f'cycle at {name}')
        state[name] = 1
        refs = {'gcv': set(), 'ref': set()}
        texts[name] = emit(Parser(formula(name, ctx.when)).parse(), ctx, refs)
        gcv_needed.update(refs['gcv'])
        for r in sorted(refs['ref']):
            visit(r)
        state[name] = 2
        order.append(name)

    for n in names:
        visit(n)
    return [(n, texts[n]) for n in order]


def result_formula(prefix, column):
    if column == 'Density':
        return f'{prefix}_DensityReport'
    if column.startswith('FG_') and column.endswith('_tonn'):
        return f'{prefix}_{column[3:]}'
    return f'{prefix}_{column}'


def outputs_of(prefix, columns, when):
    found = []
    for c in columns:
        n = result_formula(prefix, c)
        if any(s <= when <= e for s, e, _ in FORMULAS.get(n, [])):
            found.append((c, n))
    return found


def header(code, when, lines):
    out = [f'// {code}, methodology version from {when.isoformat()}. GENERATED by tools/flert/gen_flert_methodologies.py from the',
           '// AF_Formulas/AF_Constants extract of its catalog folder. Do not edit by hand: change the generator and rerun it.']
    out += [f'// {line}' for line in lines]
    return out


def block(statements, indent):
    return [(' ' * indent) + s for s in statements]


def write_chain(steps, outputs, indent, common):
    lines = []
    for name, expr in steps:
        if name in common:
            continue
        lines.append(f'var {name} = {expr};')
    for column, name in outputs:
        lines.append(f'output {column} : {unit_of(column)} = {name};')
    return block(lines, indent)


def composition_vars(gcv, prefix_lines):
    lines = []
    for x in sorted(gcv):
        if x == 'Temperature':
            lines.append('var case_has_no_temperature = REGFIELD(gas_case, "T_C") == null;')
            lines.append('reject when case_has_no_temperature;')
            lines.append('var GCV_Temperature = REGFIELD(gas_case, "T_C");')
        elif x in LEGACY_ZERO:
            lines.append(f'var GCV_{x} = 0;')
        else:
            component = COMPONENT_ALIAS.get(x, x)
            lines.append(f'var GCV_{x} = REGSUM("GAS_COMPOSITION", ROW.CASE == gas_case && ROW.COMPONENT == REGFIND("COMPONENT", "{component}"), ROW.MOL_PCT);')
    return prefix_lines + lines


GUARDS_TAIL = [
    'var composition_case_not_found = REGCOUNT("STREAM_CASE", ROW.STREAM == gas_stream && {case_cond}) != 1;',
    'reject when composition_case_not_found;',
    'var gas_case = REGONE("STREAM_CASE", ROW.STREAM == gas_stream && {case_cond});',
    'var case_marked_no_composition = REGFIELD(gas_case, "NO_COMPOSITION") == true;',
    'reject when case_marked_no_composition;',
    'var case_composition_empty = REGSUM("GAS_COMPOSITION", ROW.CASE == gas_case, ROW.MOL_PCT) == 0;',
    'reject when case_composition_empty;',
]


def sg_script(code, kind, when, subject):
    """INT_SG / CONT_SG: onshore -> HSE300_*, offshore -> HSE30X_* (both families share Common_WtCi_*)."""
    on, off = (f'HSE300_{kind}_SG', f'HSE30X_{kind}_SG')
    ctx = Ctx(when, {})
    out_on = outputs_of(on, [c for c in SG_RESULT if c not in SG_TEXT_COLUMNS], when)
    out_off = outputs_of(off, [c for c in SG_RESULT if c not in SG_TEXT_COLUMNS], when)

    if kind == 'Int':
        notes = ['Row = AF_FlaringsIntermittent_SG event (key EFID); composition: FLERT stream x case on the event end (registry as of).',
                 'Onshore events: HSE300_Int_SG_* formulas, offshore: HSE30X_Int_SG_*. Legacy text diagnostics (Check1..5, An_*) are',
                 'not results here. D-580: an event without a unique stream/case or with an empty composition is rejected, not zero.']
        date = 'EndTime'
        select = [
            'var onshore = row.IsOnshore == 1;',
            'var stream_not_found = REGCOUNT("STREAM", ROW.LEGACY_ID == row.StreamId && ROW.IS_ONSHORE == onshore) != 1;',
            'reject when stream_not_found;',
            'var gas_stream = REGONE("STREAM", ROW.LEGACY_ID == row.StreamId && ROW.IS_ONSHORE == onshore);',
            'var case_name = row.CaseName;',
        ]
        case_cond = 'ROW.CASE_NAME == case_name'
    else:
        notes = ['Row = AF_FlaringsContinuous day x LP sour analyzer stream (key EFID;DataForJoin = "<column> <stream>").',
                 'Onshore: the onshore stream, SOR case, HSE300_Cont_SG_*; offshore: its streams x share (sourSplit), Summer (Apr-Sep)',
                 'or Winter case, HSE30X_Cont_SG_*. Output FCID = the legacy composition id of the case (legacy parity key).']
        date = 'StartTime'
        select = [
            'var onshore = row.IsOnshore == 1;',
            'var stream_not_found = REGCOUNT("STREAM", ROW.LEGACY_ID == row.StreamId) != 1;',
            'reject when stream_not_found;',
            'var gas_stream = REGONE("STREAM", ROW.LEGACY_ID == row.StreamId);',
            'var case_fragment = onshore ? "SOR" : (asof.Month >= 4 && asof.Month <= 9 ? "Summer" : "Winter");',
        ]
        case_cond = 'CONTAINS(ROW.CASE_NAME, case_fragment)'
        split = max(((d, v) for d, v in SOUR_SPLIT.items() if d <= when), default=(None, None))[1]
        if not split:
            raise KeyError(f'{code} @ {when}: no sourSplit in flert-subjects.json')
        ctx.consts['sour_split'] = 'const sour_split = { ' + ', '.join(f'"{k}": {v}' for k, v in split.items()) + ' };'
        ctx.args['Total'] = 'split_total'

    gcv = set()
    steps_on = chain([n for _, n in out_on], ctx, gcv)
    steps_off = chain([n for _, n in out_off], ctx, gcv)
    common = [(n, t) for n, t in steps_on if n.startswith('Common_')]
    common += [(n, t) for n, t in steps_off if n.startswith('Common_') and n not in dict(common)]
    common_names = {n for n, _ in common}
    for n, t in steps_off + steps_on:
        if n in common_names and dict(common)[n] != t:
            raise ValueError(f'{n} differs between branches')

    check_columns(code, ctx, subject)
    lines = header(code, when, notes)
    lines.append(f'rows from {code};')
    lines.append(f'registry as of row.{date};')
    lines += sorted(ctx.consts.values(), key=lambda s: s.split()[1].lower())
    lines.append('var flare = row.Category;')
    if kind == 'Cont':
        lines.append('var split_total = row.Total * sour_split[row.StreamId];')
    lines += select
    lines += [g.format(case_cond=case_cond) for g in GUARDS_TAIL]
    lines = composition_vars(gcv, lines)
    lines += [f'var {n} = {t};' for n, t in common]
    # Legacy CalcResult_FCID of both SG kinds = the legacy composition id of the chosen case (parity key, review #1091).
    lines.append('output FCID : one = REGFIELD(gas_case, "LEGACY_COMPOSITION_ID");')
    lines.append('if (onshore) {')
    lines += write_chain(steps_on, out_on, 4, common_names)
    lines.append('} else {')
    lines += write_chain(steps_off, out_off, 4, common_names)
    lines.append('}')
    return '\n'.join(lines) + '\n'


def docvalue(table, row):
    row = HSE400_ROW_ALIAS.get((table, row), row)
    return f'DOCVALUE("HSE400", "{table}", "{hse400_indicator(row)}")' if row in HSE400_ROWS[table] else '0'


def hse400_indicator(row):
    """Template row F_<X> -> the indicator name DOCVALUE reads (Hse400CompositionMapping: F_ dropped, _20 -> 20, _0 -> 0).

    fx-shadow-stream-binding (live b64): DOCVALUE("HSE400", t, "F_Density20") never matched - the reader and the editor
    know only indicator names (Density20), so every FG row was rejected hse400_composition_missing. The _V2 suffix applies
    only when an input row X exists next to F_X; none of the FG composition rows has one.
    """
    name = row[2:] if row.startswith('F_') else row
    return re.sub(r'_0(?=$|_)', '0', re.sub(r'_20(?=$|_)', '20', name))


def fg_script(code, kind, when, subject):
    prefix = f'HSE30X_{kind}_FG'
    ctx = Ctx(when, {})
    for arg in FG_COMPOSITION:
        ctx.args[arg] = f'gas_{arg}'
    for slot in FG_DENSITY_SLOTS:
        ctx.args[slot] = slot
    pre = []
    if code == 'FLERT_CONT_FG':
        notes = ['Row = AF_FlaringsContinuous day x purge/pilot/sweet-analyzer column (key EFID;DataForJoin = column).',
                 'Composition: HSE400 document of the project, month of the row, table of the row fuel gas type (FuelType: 1 FG_Internal,',
                 '2 FG_Makat, 3 FG_HMB, 4 FG_Export, 7 LPG_HMB, 8 LPG_Internal). This FIXES legacy defect D1 for continuous flaring',
                 '(human decision 09.12, B2): legacy always read FG_Internal. No HSE400 value for the month -> row rejected (no result).']
        pre.append('var fuel_type = row.FuelType;')
        pre.append('var fuel_type_unknown = !(fuel_type in (' + ', '.join(str(t) for t, _, _ in FUEL_TYPES) + '));')
        pre.append('reject when fuel_type_unknown;')
        for arg, row in FG_COMPOSITION.items():
            expr = docvalue('FG_Internal', row)
            for t, table, _ in reversed([x for x in FUEL_TYPES if x[0] != 1]):
                expr = f'(fuel_type == {t} ? {docvalue(table, row)} : {expr})'
            pre.append(f'var gas_{arg} = {expr};')
        for slot in FG_DENSITY_SLOTS:
            types = [str(t) for t, _, s in FUEL_TYPES if s == slot]
            pre.append(f'var {slot} = fuel_type in ({", ".join(types)}) ? gas_Density : 0;')
    else:
        notes = ['Row = AF_FlaringsIntermittent_FG event (key EFID). Composition: HSE400 document of the project, month of the event,',
                 'ALWAYS table FG_Internal - legacy defect D1 is reproduced on purpose for intermittent flaring (human decision 09.12,',
                 'B2: intermittent FG stays 1:1 with legacy). No HSE400 value for the month -> row rejected (no result), as legacy.']
        if code == 'FLERT_INT_FG_N2':
            notes = ['Row = AF_FlaringsIntermittent_FG nitrogen event (fluid is not fuel gas, stream Nitrogen; key EFID).',
                     'D2 (human 09.12: not a defect, kept): the nitrogen tonnage goes to the FG column of the previous fuel gas type; with D1',
                     'that type is always FG_Internal, so FG_Internal_tonn = FG_Total_tonn = Nitrogen_tonn and the emissions are 0. Legacy',
                     'computes nitrogen only in a month that has HSE400 composition, so the row is rejected without it, as legacy.']
        for arg, row in FG_COMPOSITION.items():
            pre.append(f'var gas_{arg} = {docvalue("FG_Internal", row)};')
        for slot in FG_DENSITY_SLOTS:
            pre.append(f'var {slot} = {"gas_Density" if slot == "FG_Internal_Density" else "0"};')
    pre.append('var hse400_composition_missing = gas_Density == null;')
    pre.append('reject when hse400_composition_missing;')

    gcv = set()
    if code == 'FLERT_INT_FG_N2':
        steps = chain([f'{prefix}_Nitrogen_tonn'], ctx, gcv)
        outs = [(c, '0') for c in FG_RESULT if not c.startswith('FG_')]
        outs += [('FG_Makat_tonn', '0'), ('FG_HMB_tonn', '0'), ('FG_Export_tonn', '0'),
                 ('FG_Internal_tonn', f'{prefix}_Nitrogen_tonn'), ('FG_Total_tonn', f'{prefix}_Nitrogen_tonn')]
    else:
        outs = outputs_of(prefix, FG_RESULT, when)
        steps = chain([n for _, n in outs], ctx, gcv)
    if gcv:
        raise ValueError(f'{code}: FG formulas read gas composition {sorted(gcv)}')

    check_columns(code, ctx, subject)
    lines = header(code, when, notes)
    lines.append(f'rows from {code};')
    lines += sorted(ctx.consts.values(), key=lambda s: s.split()[1].lower())
    lines.append('var flare = row.Category;')
    lines += pre
    lines += write_chain(steps, outs, 0, set())
    return '\n'.join(lines) + '\n'


# Thermal oxidizer (TOX, legacy CLR Air_HSE_Thermaloxidizer, MInfo Thermaloxidizer): composition columns of a sour-gas row of
# CalcResult_FlaringThermaloxidizer[Daily] (the GCV values themselves) and its columns the CLR writes as 0 for sour-gas rows.
TOX_COMPONENTS = ('Nitrogen,CO2,H2S,Methane,Ethane,Propane,IC4_1,NC4_1,IC5_1,NC5_1,C6_1,Benzene,C7_1,Toluene,C8_1,pXylene,EBenzene,'
                  'C9_1,C10_1,C11_1,C12_1,C13_1,C14_1,CN1_2,CN2_2,CN3_1,MMercaptan,EMercaptan,nPMercaptan,nBMercaptan,CS2,COS,H2O,'
                  'SO2,O2,NH3,H2,Helium,CO,C2H7NO,Sulfur,C2H6S,C2H6S2,C3H8S2,C4H10S2,Methanol').split(',')
TOX_SG_FORMULA_COLUMNS = ['TotalSumComposition', 'SumMCmHn', 'SumNCmHn', 'Summn4CmHn', 'MolecularWeight', 'Density0', 'Density20',
                          'Vwdg', 'Vog', 'VoH2O', 'Vo', 'Sr', 'ConcNitrogenOxides', 'ConcCarbonMonoxide'] + \
                         [f'{c}_mass' for c in TOX_COMPONENTS] + \
                         ['TotalSumComposition_mass', 'GHGEmissionFactor', 'CalculateMethodResult', 'CO2_tonne']
TOX_SG_ZERO = ['MonthlyAvgNitrogen', 'MonthlyAvgSO2', 'TotalFlowStack'] + \
              [f'EC_{s}_{u}' for u in ('tonn', 'gsec') for s in ('NO2', 'NO', 'SO2', 'CO', 'CH4')]
TOX_FORMULA_ALIAS = {'Summn4CmHn': 'SumMNCmHn'}


def tox_sg_script(code, when, subject):
    """TOX_SG: one row = (EFID, day|month, train, mode, type SOR/EOR, sour stream column); HSE_TO_SG_<type>_* formulas."""
    ctx = Ctx(when, {})
    types = ('SOR', 'EOR')
    for t in types:
        for x in TOX_COMPONENTS + ['TEGlycol', 'C4H11NO2', 'Temperature']:
            ctx.args[f'GCV_{t}_{x}'] = 'GCV_H2S_x' if x == 'H2S' else f'GCV_{x}'
    branches = {}
    for t in types:
        # A column without a formula in effect is not an output; FlertParityTests compares the output set with the legacy columns.
        outs = [(c, n) for c, n in ((c, f'HSE_TO_SG_{t}_{TOX_FORMULA_ALIAS.get(c, c)}') for c in TOX_SG_FORMULA_COLUMNS)
                if any(s <= when <= e for s, e, _ in FORMULAS.get(n, []))]
        h2s = f'HSE_TO_SG_481_{t}_H2S'
        if not any(s <= when <= e for s, e, _ in FORMULAS.get(h2s, [])):
            raise KeyError(f'{code} @ {when}: no formula {h2s}')
        branches[t] = (chain([h2s], ctx, set()), chain([n for _, n in outs], ctx, set()), outs, h2s)
    gcv = {a.split('_', 2)[2] for a in ctx.used_args if a.startswith('GCV_')} | set(TOX_COMPONENTS)

    ctx.row_columns |= {'StreamId', 'StreamIdTrain1', 'Train', 'Is481', 'Type'}
    check_columns(code, ctx, subject)
    lines = header(code, when, [
        'Row = AF_Air_HSE_Thermaloxidizer day (or month: sums) x train x mode x type x sour stream column (key EFID;DayKey;Type;DataForJoin).',
        'Composition: the FLERT stream of the column, its SOR case also for EOR rows (legacy L1, reproduced) - except stream 481: its',
        'own type case, so EOR H2S = HSE_TO_SG_481_EOR_H2S over the EOR composition (D-601, legacy copied SOR). Column 9 (Normal) / 8',
        '(By-pass) of Train 1 = stream 481A (StreamIdTrain1), else 481B (D-601: legacy compared train with \"1\" and always took 481B).',
        'FCID_SG = the case of the row type. Stream 481: H2S = HSE_TO_SG_481_<type>_H2S. Constants by category TO<train digit>_<mode>. EC_* = 0 as legacy (real',
        'emissions are in the AGR row). No unique stream/case or an empty composition -> row rejected (D-580), not zero.'])
    lines.append(f'rows from {code};')
    lines.append(f'registry as of row.{subject["date"]};')
    lines += sorted(ctx.consts.values(), key=lambda s: s.split()[1].lower())
    lines.append('var flare = row.Category;')
    lines += [
        'var stream_id = row.Train == "Train 1" ? row.StreamIdTrain1 : row.StreamId;',
        'var stream_not_found = REGCOUNT("STREAM", ROW.LEGACY_ID == stream_id) != 1;',
        'reject when stream_not_found;',
        'var gas_stream = REGONE("STREAM", ROW.LEGACY_ID == stream_id);',
        'var type_fragment = row.Type;',
        'var type_case_not_found = REGCOUNT("STREAM_CASE", ROW.STREAM == gas_stream && CONTAINS(ROW.CASE_NAME, type_fragment)) != 1;',
        'reject when type_case_not_found;',
        'var type_case = REGONE("STREAM_CASE", ROW.STREAM == gas_stream && CONTAINS(ROW.CASE_NAME, type_fragment));',
    ]
    lines.append('var composition_fragment = row.Is481 == 1 ? row.Type : "SOR";')
    lines += [g.format(case_cond='CONTAINS(ROW.CASE_NAME, composition_fragment)') for g in GUARDS_TAIL]
    lines = composition_vars(gcv, lines)
    lines.append('output IsSour : one = 1;')
    lines.append('output NumCol : one = row.NumCol;')
    lines.append('output Volume : one = row.Volume;')
    lines.append('output OperTime : one = row.OperTime;')
    lines.append('output FCID_SG : one = REGFIELD(type_case, "LEGACY_COMPOSITION_ID");')
    lines += [f'output {c} : {unit_of(c)} = 0;' for c in TOX_SG_ZERO]
    for i, t in enumerate(types):
        pre, steps, outs, h2s = branches[t]
        lines.append(f'if (row.Type == "{t}") {{' if i == 0 else '} else {')
        body = [f'var {n} = {x};' for n, x in pre]
        body.append(f'var GCV_H2S_x = row.Is481 == 1 ? {h2s} : GCV_H2S;')
        body += [f'var {n} = {x};' for n, x in steps if n not in dict(pre)]
        body += [f'output {c} : one = {"GCV_H2S_x" if c == "H2S" else "GCV_" + c};' for c in TOX_COMPONENTS]
        body += [f'output {c} : {unit_of(c)} = {n};' for c, n in outs]
        lines += block(body, 4)
    lines.append('}')
    return '\n'.join(lines) + '\n'


# TOX fuel gas rows (CLR Air_HSE_Thermaloxidizer_FG): column NumCol 1..6 = HSE400 table; the row reads THAT table (AC-3).
TOX_FG_TABLES = ['FG_Makat', 'FG_HMB', 'FG_Export', 'FG_Internal', 'LPG_HMB', 'LPG_Internal']
TOX_FG_V2 = ('Nitrogen', 'H2S', 'COS', 'MMercaptan', 'EMercaptan', 'DimethilSulfide', 'nPMercaptan', 'nBMercaptan')
TOX_FG_FORMULAS = ['ConcNitrogenOxides', 'ConcCarbonMonoxide', 'CalculateMethodResult', 'CO2_tonne']
TOX_FG_COPIED = [c for c in TOX_COMPONENTS + TOX_SG_FORMULA_COLUMNS if c not in TOX_FG_FORMULAS + ['Sr']]


def tox_fg_indicator(table, column):
    """HSE400 indicator behind a TOX FG argument/column (CLR renames, then the table's own column); None = no such row -> 0.

    The CLR strips the table prefix and renames: *_Internal X_V2 -> X (8 components), FG_Makat/FG_Export NitrogenV2 -> Nitrogen;
    the output maps DimethilSulfide -> C2H6S, SumMNCmHn -> Summn4CmHn, TotalSumGasComposition -> TotalSumComposition (HMB/Export
    spell it so). The rows each table has are the catalog's "hse400Tables" (HSE400 template, in the names DOCVALUE reads).
    """
    have = set(CATALOG.get('hse400Tables', {}).get(table, ()))
    name = {'Summn4CmHn': 'SumMNCmHn', 'C2H6S': 'DimethilSulfide', 'C2H6S_mass': 'DimethilSulfide_mass'}.get(column, column)
    candidates = [name]
    if table.endswith('_Internal') and name in TOX_FG_V2:
        candidates.insert(0, name + '_V2')
    if table in ('FG_Makat', 'FG_Export') and name == 'Nitrogen':
        candidates.insert(0, 'NitrogenV2')
    if name.startswith('TotalSumComposition'):
        candidates.append(name.replace('TotalSumComposition', 'TotalSumGasComposition'))
    return next((c for c in candidates if c in have), None)


def tox_fg_value(column):
    """Choice over the row's table: DOCVALUE of that table's indicator, 0 where the table has none (legacy: absent = 0).

    n-pentane: the CLR adds neopentane C5_1 (tables that have it: Export, *_Internal) to NC5_1 and NC5_1_mass (parity 5 months).
    """
    expr = '0'
    for table in reversed(TOX_FG_TABLES):
        expr = f'(hse400_table == "{table}" ? {tox_fg_table_value(table, column)} : {expr})'
    return expr


def tox_fg_table_value(table, column):
    parts = [tox_fg_indicator(table, column)]
    if column in ('NC5_1', 'NC5_1_mass'):
        parts.append(tox_fg_indicator(table, column.replace('NC5_1', 'C5_1')))
    found = [f'DOCVALUE("HSE400", "{table}", "{p}")' for p in parts if p]
    # No such row in the table template -> literal 0, as legacy: the CLR copies only the fields its HSE400 record has, the
    # rest keep 0 (FG_Makat has no H2S, LPG_HMB no Methane...). DOCVALUE names are guarded by FlertCompositionTests.
    return ('(' + ' + '.join(found) + ')' if len(found) > 1 else found[0]) if found else '0'


class ToxFgCtx(Ctx):
    """FG formulas read @Volume/@OperTime of the row and every other @X from the HSE400 table of the row (var fg_X)."""

    def arg_ref(self, name):
        self.used_args.add(name)
        return f'row.{name}' if name in ('Volume', 'OperTime') else f'fg_{name}'


def tox_fg_script(code, when, subject):
    """TOX_FG: one row = (EFID, day|month, train, mode, type, FG/LPG column 1..6); HSE_TO_FG_<type>_* formulas."""
    ctx = ToxFgCtx(when, {})
    branches = {}
    for t in ('SOR', 'EOR'):
        outs = [(c, f'HSE_TO_FG_{t}_{c}') for c in TOX_FG_FORMULAS]
        missing = [n for _, n in outs if not any(s <= when <= e for s, e, _ in FORMULAS.get(n, []))]
        if missing:
            raise KeyError(f'{code} @ {when}: no formula {", ".join(missing)}')
        branches[t] = (chain([n for _, n in outs], ctx, set()), outs)
    fg_args = sorted((ctx.used_args - {'Volume', 'OperTime'}) | {'Density0'})

    check_columns(code, ctx, subject)
    lines = header(code, when, [
        'Row = AF_Air_HSE_Thermaloxidizer day (or month: sums) x train x mode x type x fuel gas column (key EFID;DayKey;Type;DataForJoin).',
        'Composition: the HSE400 table of the column (FG_Makat/HMB/Export/Internal, LPG_HMB/Internal; AC-3), HSE400 document of the',
        'project, month of the row; legacy renames reproduced; Density0/Density20 are written CROSSED as legacy (decision 31.07, kept).',
        'No HSE400 for the month -> row rejected (no result, legacy has none). EC_* = 0 as legacy (real emissions are in the AGR row).'])
    lines.append(f'rows from {code};')
    lines += sorted(ctx.consts.values(), key=lambda s: s.split()[1].lower())
    lines.append('var flare = row.Category;')
    lines.append('var hse400_table = row.Table;')
    lines.append('var table_unknown = !(hse400_table in (' + ', '.join(f'"{t}"' for t in TOX_FG_TABLES) + '));')
    lines.append('reject when table_unknown;')
    lines += [f'var fg_{a} = {tox_fg_value(a)};' for a in fg_args]
    lines.append('var hse400_composition_missing = fg_Density0 == null;')
    lines.append('reject when hse400_composition_missing;')
    lines += ['output IsSour : one = 0;', 'output NumCol : one = row.NumCol;', 'output Volume : one = row.Volume;',
              'output OperTime : one = row.OperTime;']
    lines += [f'output {c} : {unit_of(c)} = 0;' for c in ['FCID_SG', 'Sr'] + TOX_SG_ZERO]
    crossed = {'Density0': 'Density20', 'Density20': 'Density0'}
    lines += [f'output {c} : {unit_of(c)} = {tox_fg_value(crossed.get(c, c))};' for c in TOX_FG_COPIED]
    for i, t in enumerate(('SOR', 'EOR')):
        steps, outs = branches[t]
        lines.append(f'if (row.Type == "{t}") {{' if i == 0 else '} else {')
        lines += block([f'var {n} = {x};' for n, x in steps] + [f'output {c} : {unit_of(c)} = {n};' for c, n in outs], 4)
    lines.append('}')
    return '\n'.join(lines) + '\n'


# TOX aggregate row (CLR Air_HSE_Thermaloxidizer_AGR; IsSour 2, NumCol 11 Normal / 13 Bypass): HSE_TO_AGR_<mode>_* read
# @<Prop>_<stream> = the value the stream's own SG/FG row gives (AC-4). Q3: AGR computes those itself, no run of other subjects.
TOX_AGR_STREAMS = {'Normal': TOX_FG_TABLES + ['417', '453', '481', '14'],
                   'Bypass': TOX_FG_TABLES + ['453', '481', '14', '412', '415', '416']}
TOX_AGR_ZERO = ['OperTime', 'Density20', 'GHGEmissionFactor', 'CalculateMethodResult', 'CO2_tonne', 'FCID_SG',
                'MonthlyAvgNitrogen', 'MonthlyAvgSO2', 'TotalFlowStack']
TOX_EC = [f'EC_{s}_{u}' for u in ('tonn', 'gsec') for s in ('NO2', 'NO', 'SO2', 'CO', 'CH4')]
COMPONENT_ID = re.compile(r'REGFIND\("COMPONENT", "(\w+)"\)')
SG_STREAM_IDS = re.compile(r'\b(stream_not_found|gas_stream|composition_case_not_found|gas_case|case_marked_no_composition|'
                           r'case_composition_empty|case_has_no_temperature|GCV_\w+|HSE_TO_\w+)\b')


def same_for_types(sor_name, when):
    """Stream rows SOR win over EOR in the AGR (CLR !ContainsKey); the sub-formulas are read as SOR - legal only if EOR is equal."""
    eor = sor_name.replace('_SOR_', '_EOR_')
    if formula(sor_name, when).replace('SOR', 'T') != formula(eor, when).replace('EOR', 'T'):
        raise ValueError(f'{sor_name} and {eor} differ: the AGR would need the winning type per stream')
    return sor_name


class ToxAgrCtx(Ctx):
    def __init__(self, when, streams):
        super().__init__(when, {})
        self.streams = sorted(streams, key=len, reverse=True)
        self.stream_args = set()

    def arg_ref(self, name):
        self.used_args.add(name)
        stream = next((s for s in self.streams if name.endswith('_' + s)), None)
        if stream is None:
            raise KeyError(f'AGR argument {name} names no stream')
        prop = name[:-len(stream) - 1]
        if prop in ('Volume', 'OperTime'):
            return f'{"v" if prop == "Volume" else "ot"}_{stream}'   # declared once per stream: SOR wins (tox_agr_script)
        self.stream_args.add((prop, stream))
        return f's_{stream}_{prop}'


def tox_agr_stream_lines(ctx, streams):
    """Declarations of s_<stream>_<prop> for the streams: FG/LPG from HSE400, SG from the stream's SOR case."""
    lines = []
    suffix = lambda text, stream: SG_STREAM_IDS.sub(lambda m: m.group(1) + '_' + stream, text).replace('<S>', stream)
    for stream in streams:
        props = sorted(p for p, s in ctx.stream_args if s == stream)
        conc = [p for p in props if p.startswith('Conc')]
        if stream in TOX_FG_TABLES:
            sub = Ctx(ctx.when, {})
            sub.arg_ref = lambda n, t=stream: f'{"v" if n == "Volume" else "ot"}_{t}' if n in ('Volume', 'OperTime') \
                else tox_fg_table_value(t, n)
            body = [f'var {n} = {x};' for n, x in chain([same_for_types(f'HSE_TO_FG_SOR_{p}', ctx.when) for p in conc], sub, set())]
            body += [f'var s_<S>_{p} = HSE_TO_FG_SOR_{p};' for p in conc]
            body += [f'var s_<S>_{p} = {tox_fg_table_value(stream, "Density0" if p == "Density20" else p)};'
                     for p in props if p not in conc]
            ctx.consts.update(sub.consts)
            lines += [suffix(b, stream) for b in body]
            continue
        sub = Ctx(ctx.when, {f'GCV_SOR_{x}': f'GCV_{x}' for x in TOX_COMPONENTS + ['TEGlycol', 'C4H11NO2', 'Temperature']})
        sub.args['GCV_SOR_H2S'] = 'GCV_H2S_x'
        h2s = chain([same_for_types('HSE_TO_SG_481_SOR_H2S', ctx.when)], sub, set()) if stream == '481' else []
        steps = chain([same_for_types(f'HSE_TO_SG_SOR_{p}', ctx.when) for p in conc + [p for p in props if p == 'Density20']],
                      sub, set())
        ctx.consts.update(sub.consts)
        gcv = {a.split('_', 2)[2] for a in sub.used_args if a.startswith('GCV_')} | {p for p in props if p in TOX_COMPONENTS}
        # D-601: 481 of Train 1 = stream 481A (SidTrain1_481); its case = the type of the winning row (SOR if the group has one).
        sid = '(row.Train == "Train 1" ? row.SidTrain1_<S> : row.Sid_<S>)' if stream == '481' else 'row.Sid_<S>'
        body = [f'var stream_not_found = REGCOUNT("STREAM", ROW.LEGACY_ID == {sid}) != 1;',
                'reject when stream_not_found;',
                f'var gas_stream = REGONE("STREAM", ROW.LEGACY_ID == {sid});']
        body += [g.format(case_cond='CONTAINS(ROW.CASE_NAME, ' + ('agr_case_type' if stream == '481' else '"SOR"') + ')') for g in GUARDS_TAIL]
        body = composition_vars(gcv | {'H2S'}, body)
        # 481: the SOR formula over the case agr_case_type (EOR formula is equal, same_for_types) -> named by the case, not SOR.
        h2s = [('HSE_TO_SG_481_CASE_H2S' if n == 'HSE_TO_SG_481_SOR_H2S' else n, x) for n, x in h2s]
        body += [f'var {n} = {x};' for n, x in h2s]
        body.append('var GCV_H2S_x = HSE_TO_SG_481_CASE_H2S;' if h2s else 'var GCV_H2S_x = GCV_H2S;')
        body += [f'var {n} = {x};' for n, x in steps if n not in dict(h2s)]
        for p in props:
            if p in TOX_COMPONENTS:
                body.append(f'var s_<S>_{p} = GCV_{"H2S_x" if p == "H2S" else p};')
            elif p in conc or p == 'Density20':
                body.append(f'var s_<S>_{p} = HSE_TO_SG_SOR_{p};')
            else:
                raise KeyError(f'AGR argument {p}_{stream}: no source')
        lines += [suffix(b, stream) for b in body]
    ctx.row_columns |= {f'Sid_{s}' for s in streams if s not in TOX_FG_TABLES} | ({'SidTrain1_481', 'Train'} if '481' in streams else set())
    return lines


def tox_agr_script(code, when, subject):
    """TOX_AGR: one row = (EFID, day|month, train, mode, type); V_/OT_<stream> = the volumes of the group SOR rows win (CLR)."""
    lines = header(code, when, [
        'Row = AF_Air_HSE_Thermaloxidizer day (or month: sums) x train x mode x type: the AVG row (key EFID;DayKey;Type;Train;Mode;AVG;).',
        'Arguments <Prop>_<stream> = what the stream row gives: FG/LPG - its HSE400 table (crossed Density20 = HSE400 Density0),',
        'SG - its SOR case; 481 (D-601) - stream 481A in Train 1, else 481B, case of the winning row type, H2S =',
        'HSE_TO_SG_481_<that type>_H2S over that case (legacy: always 481B and SOR); Volume/OperTime v_/ot_<stream> - of the SOR row of the group if',
        'there is one (HasSor, SV_/SOT_), else the row own V_/OT_ (CLR General: !ContainsKey, SOR rows first, so the EOR AVG',
        'reads SOR values). Computed here (Q3), not read from FLERT_TOX_SG/FG results.',
        'No HSE400 table for the month, or no stream/SOR case of a stream of the mode -> row rejected (D-580), also for a stream',
        'with volume 0: legacy SG rows are built for every column and a missing case fails the whole legacy run (NRE), no result.',
        'Volume = HSE_TO_AGR_<mode>_Volume.',
        'agr_<X> = HSE_TO_AGR_<mode>[_<type>]_<X>; one block for SOR and EOR where their formulas are equal (generator checks).'])
    lines.append(f'rows from {code};')
    lines.append(f'registry as of row.{subject["date"]};')
    branches, consts, ctxs = [], {}, {}
    for mode in ('Normal', 'Bypass'):
        ctx = ToxAgrCtx(when, TOX_AGR_STREAMS[mode])
        per_type = []
        for t in ('SOR', 'EOR'):
            cols = [(c, f'HSE_TO_AGR_{mode}_{t}_{TOX_FORMULA_ALIAS.get(c, c)}')
                    for c in TOX_COMPONENTS + TOX_SG_FORMULA_COLUMNS + TOX_EC if c not in TOX_AGR_ZERO]
            outs = [(c, n) for c, n in cols if any(s <= when <= e for s, e, _ in FORMULAS.get(n, []))]
            zero = [c for c, n in cols if (c, n) not in outs] + TOX_AGR_ZERO
            per_type.append((t, chain([f'HSE_TO_AGR_{mode}_Volume'] + [n for _, n in outs], ctx, set()), outs, zero))
        ctxs[mode] = ctx
        # EOR formulas equal to SOR (up to the type in the names) -> one block for both types (script size limit 200000).
        same = [(n.replace('_SOR_', '_T_'), x.replace('_SOR_', '_T_')) for n, x in per_type[0][1]] == \
               [(n.replace('_EOR_', '_T_'), x.replace('_EOR_', '_T_')) for n, x in per_type[1][1]]
        branches.append((mode, per_type[:1] if same else per_type))
    # Streams of both modes are declared once, before the mode branches (size); the rest inside their mode.
    common = [s for s in TOX_AGR_STREAMS['Normal'] if s in TOX_AGR_STREAMS['Bypass']]
    shared = ToxAgrCtx(when, common)
    shared.stream_args = {a for c in ctxs.values() for a in c.stream_args if a[1] in common}
    top = tox_agr_stream_lines(shared, common)
    own = {m: tox_agr_stream_lines(c, [s for s in TOX_AGR_STREAMS[m] if s not in common]) for m, c in ctxs.items()}
    for c in [shared, *ctxs.values()]:
        check_columns(code, c, subject)
        consts.update(c.consts)
    lines += sorted(consts.values(), key=lambda s: s.split()[1].lower())
    lines.append('var flare = row.Category;')
    lines.append('var agr_case_type = row.HasSor == 1 ? "SOR" : row.Type;')   # D-601: 481 composition of the winning row type
    # Every FG/LPG table the AVG reads must be in the month's HSE400 document (Density0 of each), else no result (D-580).
    # Stricter than legacy on purpose: the legacy HSE400 record is one row with ALL tables (month missing -> continue, no
    # result); an ECR document can lack a table, and reading it as 0 would be a silent zero the legacy never produced.
    missing = ' || '.join(f'DOCVALUE("HSE400", "{t}", "{tox_fg_indicator(t, "Density0")}") == null' for t in TOX_FG_TABLES)
    lines.append(f'var hse400_composition_missing = {missing};')
    lines.append('reject when hse400_composition_missing;')
    lines += ['output IsSour : one = 2;', 'output NumCol : one = row.NumCol;']
    lines += [f'var cid_{c} = REGFIND("COMPONENT", "{c}");' for c in sorted(set(COMPONENT_ID.findall('\n'.join(top + sum(own.values(), [])))))]
    all_streams = TOX_FG_TABLES + [s for s in TOX_AGR_STREAMS['Bypass'] + TOX_AGR_STREAMS['Normal'] if s not in TOX_FG_TABLES]
    for s in dict.fromkeys(all_streams):
        lines.append(f'var v_{s} = row.HasSor == 1 ? row.SV_{s} : row.V_{s};')
        lines.append(f'var ot_{s} = row.HasSor == 1 ? row.SOT_{s} : row.OT_{s};')
    shared.row_columns |= {f'{p}_{s}' for s in all_streams for p in ('V', 'OT', 'SV', 'SOT')} | {'HasSor'}
    check_columns(code, shared, subject)
    lines += [COMPONENT_ID.sub(r'cid_\1', s) for s in top]
    for i, (mode, per_type) in enumerate(branches):
        streams = [COMPONENT_ID.sub(r'cid_\1', s) for s in own[mode]]
        lines.append(f'if (row.Mode == "{mode}") {{' if i == 0 else '} else {')
        body = list(streams)
        short = re.compile(r'\bHSE_TO_AGR_' + mode + (r'_(?:SOR_|EOR_)?(\w+)' if len(per_type) == 1 else r'_(\w+)'))
        for j, (t, steps, outs, zero) in enumerate(per_type):
            inner = [short.sub(r'agr_\1', f'var {n} = {x};') for n, x in steps]
            inner.append(short.sub(r'agr_\1', f'output Volume : one = HSE_TO_AGR_{mode}_Volume;'))
            inner += [short.sub(r'agr_\1', f'output {c} : {unit_of(c)} = {n};') for c, n in outs]
            inner += [f'output {c} : {unit_of(c)} = 0;' for c in zero]
            if len(per_type) == 1:
                body += inner
                continue
            body.append(f'if (row.Type == "{t}") {{' if j == 0 else '} else {')
            body += block(inner, 4)
        if len(per_type) > 1:
            body.append('}')
        lines += block(body, 4)
    lines.append('}')
    return '\n'.join(lines) + '\n'


def check_columns(code, ctx, subject):
    missing = sorted(ctx.row_columns - set(subject['columns']))
    if missing:
        raise ValueError(f'{code}: formulas read row columns {missing} that the subject query does not return')


GENERATORS = {
    'FLERT_INT_SG': lambda w, s: sg_script('FLERT_INT_SG', 'Int', w, s),
    'FLERT_CONT_SG': lambda w, s: sg_script('FLERT_CONT_SG', 'Cont', w, s),
    'FLERT_INT_FG': lambda w, s: fg_script('FLERT_INT_FG', 'Int', w, s),
    'FLERT_INT_FG_N2': lambda w, s: fg_script('FLERT_INT_FG_N2', 'Int', w, s),
    'FLERT_CONT_FG': lambda w, s: fg_script('FLERT_CONT_FG', 'Cont', w, s),
    'FLERT_TOX_SG': lambda w, s: tox_sg_script('FLERT_TOX_SG', w, s),
    'FLERT_TOX_SG_M': lambda w, s: tox_sg_script('FLERT_TOX_SG_M', w, s),
    'FLERT_TOX_FG': lambda w, s: tox_fg_script('FLERT_TOX_FG', w, s),
    'FLERT_TOX_FG_M': lambda w, s: tox_fg_script('FLERT_TOX_FG_M', w, s),
    'FLERT_TOX_AGR': lambda w, s: tox_agr_script('FLERT_TOX_AGR', w, s),
    'FLERT_TOX_AGR_M': lambda w, s: tox_agr_script('FLERT_TOX_AGR_M', w, s),
}


def generate():
    subjects = CATALOG['subjects']
    files = {}
    for subject in subjects:
        code = subject['code']
        texts = [(w, GENERATORS[code](w, subject)) for w in VERSIONS]
        previous = None
        for when, text in texts:
            body = text.split('\n', 2)[2]
            if previous is not None and body == previous:
                continue   # same formulas and constants -> no new version
            previous = body
            files[f'{code}@{when.isoformat()}.ecrs'] = text
    return files


def main():
    out = os.path.join(LEGACY, 'scripts')
    files = generate()
    if '--check' in sys.argv:
        bad = []
        present = set(os.listdir(out)) if os.path.isdir(out) else set()
        for name, text in files.items():
            path = os.path.join(out, name)
            if not os.path.exists(path) or open(path, encoding='utf-8', newline='').read() != text:
                bad.append(name)
        bad += sorted(present - set(files))
        print('scripts up to date' if not bad else 'scripts differ: ' + ', '.join(bad))
        return 1 if bad else 0
    os.makedirs(out, exist_ok=True)
    for name in os.listdir(out):
        if name.endswith('.ecrs') and name not in files:
            os.remove(os.path.join(out, name))
    for name, text in files.items():
        with open(os.path.join(out, name), 'w', encoding='utf-8', newline='\n') as f:
            f.write(text)
    print('\n'.join(f'{n}: {len(t.splitlines())} lines' for n, t in sorted(files.items())))
    return 0


if __name__ == '__main__':
    sys.exit(main())
