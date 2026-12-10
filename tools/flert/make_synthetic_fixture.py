"""integ-flert-methodologies: SYNTHETIC parity fixture for CI from a real (local, outside git) extract.

Real flaring rows must not be in the public repository (human decision 10.12). This script takes a few rows per type from a
real extract and makes them synthetic:
  * keys (EFID) are replaced by SYN-<n>, times move by random minutes inside the same day;
  * volumes (Total) and durations are scaled by a random factor 0.5..1.5;
  * CONT_FG rows get fuel types 1,2,3,4 in turn (the B2 composition choice is exercised; legacy only had type 1);
  * composition (MOL_PCT) is scaled by 0.8..1.2, temperatures move by +-5 C, case names become CASE-<n> keeping only the
    keywords the scripts look for (SOR/EOR/Summer/Winter), legacy composition ids are replaced by synthetic numbers;
  * HSE400 values are scaled by 0.9..1.1.
Expected values are NOT legacy values: they are left empty here and recorded from the engine (a snapshot of the scripts that
FlertParityTests proved against legacy on the real extracts; see the card). Deterministic for a given --seed.

  python -X utf8 tools/flert/make_synthetic_fixture.py --real C:/EcrData/flert-parity/flert-parity-2026-03.json.gz
      --out tests/Ecr.Calculations.Tests/Scripting/FlertParity/flert-synthetic-2026-03.json.gz [--rows 6] [--seed 1210]
"""
import argparse
import gzip
import io
import json
import random
import re
from decimal import Decimal

KEEP_WORDS = ('SOR', 'EOR', 'Summer', 'Winter')
CONT_SG_STREAMS = {317, 19, 21, 146}


def num(text, factor, places=6):
    return str((Decimal(text) * Decimal(str(factor))).quantize(Decimal(1).scaleb(-places)))


def shift_minutes(stamp, rnd):
    # Same day: only HH:MM move (registry versions and the methodology version are chosen by the date).
    day, _, _ = stamp.partition('T')
    return f"{day}T{rnd.randint(0, 23):02d}:{rnd.randint(0, 59):02d}:00"


def case_name(real, names):
    if real not in names:
        words = [w for w in KEEP_WORDS if w in real]
        names[real] = ' '.join([f"CASE-{len(names) + 1}"] + words)
    return names[real]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--real', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--rows', type=int, default=6)
    ap.add_argument('--seed', type=int, default=1210)
    a = ap.parse_args()
    rnd = random.Random(a.seed)
    real = json.load(gzip.open(a.real, 'rt', encoding='utf-8'))

    cases = {}
    efids = {}
    streams = set()
    subjects = []
    for s in real['subjects']:
        col = {c: i for i, c in enumerate(s['columns'])}
        key_cols = ['EFID'] + (['DataForJoin'] if 'DataForJoin' in col else [])
        with_result = [r for r in s['rows'] if ';'.join(r[col[k]] for k in key_cols) in s['expected']]
        step = max(1, len(with_result) // a.rows)
        picked = with_result[::step][:a.rows]
        rows = []
        for n, r in enumerate(picked):
            r = list(r)
            efids.setdefault(r[col['EFID']], f"SYN-{len(efids) + 1}")
            r[col['EFID']] = efids[r[col['EFID']]]
            for c in ('StartTime', 'EndTime'):
                if c in col and r[col[c]]:
                    r[col[c]] = shift_minutes(r[col[c]], rnd)
            r[col['Total']] = num(r[col['Total']], rnd.uniform(0.5, 1.5), 3)
            if s['code'].startswith('FLERT_INT'):
                r[col['Duration']] = str(max(60, int(Decimal(r[col['Duration']]) * Decimal(str(rnd.uniform(0.5, 1.5))))))
            if 'CaseName' in col and r[col['CaseName']] is not None:
                r[col['CaseName']] = case_name(r[col['CaseName']], cases)
            if 'FuelType' in col:
                r[col['FuelType']] = str(1 + n % 4)
            if 'StreamId' in col and r[col['StreamId']] is not None:
                streams.add(int(Decimal(r[col['StreamId']])))
            rows.append(r)
        subjects.append({'code': s['code'], 'columns': s['columns'], 'types': s['types'], 'rows': rows, 'expected': {}})

    if any(s['code'] == 'FLERT_CONT_SG' for s in subjects):
        streams |= CONT_SG_STREAMS
    reg = real['registry']
    stream_ids = {e['id'] for e in reg if e['reg'] == 'STREAM' and int(Decimal(e['values']['LEGACY_ID'])) in streams}
    case_ids = {e['id'] for e in reg if e['reg'] == 'STREAM_CASE' and e['values'].get('STREAM') in stream_ids}
    registry = []
    for e in reg:
        v = dict(e['values'])
        if e['reg'] == 'STREAM' and e['id'] not in stream_ids:
            continue
        if e['reg'] == 'STREAM_CASE':
            if e['id'] not in case_ids:
                continue
            if v.get('CASE_NAME') is not None:
                v['CASE_NAME'] = case_name(v['CASE_NAME'], cases)
            if v.get('T_C') is not None:
                v['T_C'] = str((Decimal(v['T_C']) + Decimal(str(round(rnd.uniform(-5, 5), 3)))).quantize(Decimal('0.001')))
            v['LEGACY_COMPOSITION_ID'] = str(9000 + len(registry))  # synthetic id: FCID output stays covered
        if e['reg'] == 'GAS_COMPOSITION':
            if v.get('CASE') not in case_ids:
                continue
            if v.get('MOL_PCT') is not None:
                v['MOL_PCT'] = num(v['MOL_PCT'], rnd.uniform(0.8, 1.2), 10)
        code = e['code']
        if e['reg'] == 'STREAM_CASE':
            code = f"SC{e['id']}"
        elif e['reg'] == 'GAS_COMPOSITION':
            code = f"GC{e['id']}"
        registry.append({'id': e['id'], 'reg': e['reg'], 'code': code, 'from': e['from'], 'to': e['to'], 'values': v})

    hse400 = None
    if real.get('hse400'):
        hse400 = {t: {k: num(x, rnd.uniform(0.9, 1.1), 10) for k, x in rows.items()} for t, rows in real['hse400'].items()}

    fixture = {'month': real['month'], 'synthetic': True, 'subjects': subjects, 'registry': registry, 'hse400': hse400}
    data = json.dumps(fixture, ensure_ascii=False, separators=(',', ':'), sort_keys=True).encode('utf-8')
    with open(a.out, 'wb') as raw, gzip.GzipFile(filename='', mode='wb', fileobj=raw, mtime=0) as f:
        f.write(data)
    print(a.out, sum(len(s['rows']) for s in subjects), 'rows,', len(registry), 'registry entries')


if __name__ == '__main__':
    main()
