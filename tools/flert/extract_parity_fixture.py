"""Read-only extract of a FLERT parity fixture (DESIGN-pi-composition-methodology v2, AC-1/AC-2).

For each subject of the catalog flert-subjects.json (outside git: --catalog, ECR_FLERT_LEGACY_DIR) and each month it runs THE SUBJECT QUERY itself (the one the calc subject will run) against
the legacy ECR database and stores, per month:
  rows      - the query result (column types: n number, s text, d datetime);
  expected  - the legacy results CalcResult_* of those rows, by row key (the parity target);
  hse400    - FG subjects: the legacy HSE400 composition of the month (CalcResult_AirGasCompositions_HSE400, <table>_<X> -> F_<X>);
  registry  - SG subjects: the ECR gas composition registries (STREAM, STREAM_CASE, GAS_COMPOSITION, COMPONENT) of the streams used.
Nothing is written to any database: only SELECT through sqlcmd -E (Windows login), every batch inside SET TRANSACTION ISOLATION LEVEL
READ COMMITTED with no DML.

The extracts are real customer rows: --out must be OUTSIDE git (default of Compare-FlertParity.ps1: C:/EcrData/flert-parity).

  python -X utf8 tools/flert/extract_parity_fixture.py --months 2025-03,2026-03 --out C:/EcrData/flert-parity
      [--catalog C:/EcrData/flert-legacy] [--server localhost] [--legacy-db ECR] [--app-db EcrLandUi] [--sqlcmd sqlcmd]
"""
import argparse
import datetime as dt
import gzip
import json
import os
import re
import subprocess
import sys

RESULT_TABLE = {
    'FLERT_INT_SG': 'CalcResult_FlaringsIntermittent_SG',
    'FLERT_INT_FG': 'CalcResult_FlaringsIntermittent_FG',
    'FLERT_INT_FG_N2': 'CalcResult_FlaringsIntermittent_FG',
    'FLERT_CONT_SG': 'CalcResult_FlaringsContinuous_SG',
    'FLERT_CONT_FG': 'CalcResult_FlaringsContinuous_FG',
    'FLERT_TOX_SG': 'CalcResult_FlaringThermaloxidizerDaily',
    'FLERT_TOX_SG_M': 'CalcResult_FlaringThermaloxidizer',
    'FLERT_TOX_FG': 'CalcResult_FlaringThermaloxidizerDaily',
    'FLERT_TOX_FG_M': 'CalcResult_FlaringThermaloxidizer',
    'FLERT_TOX_AGR': 'CalcResult_FlaringThermaloxidizerDaily',
    'FLERT_TOX_AGR_M': 'CalcResult_FlaringThermaloxidizer',
}
# Thermal oxidizer tables hold sour (IsSour 1), fuel gas (0) and aggregate (2) rows; the row key is EFID;day;type;DataForJoin.
TOX_SOUR = {'FLERT_TOX_SG': 1, 'FLERT_TOX_SG_M': 1, 'FLERT_TOX_FG': 0, 'FLERT_TOX_FG_M': 0,
            'FLERT_TOX_AGR': 2, 'FLERT_TOX_AGR_M': 2}


def legacy_key(subject, r):
    if subject['code'] in TOX_SOUR:
        return f"{r['EFID_']};{r['Date'][:10]};{r['Type']};{r['DataForJoin']}"
    return r['EFID_'] if subject['key'] == 'EFID' else f"{r['EFID_']};{r['DataForJoin']}"
HSE400_TABLES = ('FG_Internal', 'FG_Makat', 'FG_HMB', 'FG_Export', 'LPG_HMB', 'LPG_Internal')
REGISTRIES = ('STREAM', 'STREAM_CASE', 'GAS_COMPOSITION', 'COMPONENT')
FIELDS = {
    'STREAM': ('LEGACY_ID', 'IS_ONSHORE'),
    'STREAM_CASE': ('STREAM', 'CASE_NAME', 'T_C', 'NO_COMPOSITION', 'LEGACY_COMPOSITION_ID'),
    'GAS_COMPOSITION': ('CASE', 'COMPONENT', 'MOL_PCT'),
    'COMPONENT': (),
}
FORBIDDEN = re.compile(r'\b(INSERT|UPDATE|DELETE|MERGE|DROP|ALTER|CREATE|TRUNCATE|EXEC|EXECUTE|GRANT|DENY|REVOKE)\b', re.I)


class Num(str):
    """A JSON number kept as its exact text."""


def sql_json(args, database, query):
    """Runs a read-only query ending in FOR JSON PATH and returns the parsed rows."""
    if FORBIDDEN.search(query):
        raise SystemExit(f'refusing a non read-only query: {query[:80]}')
    text = 'SET NOCOUNT ON; SET TRANSACTION ISOLATION LEVEL READ COMMITTED; ' + query
    out = subprocess.run(
        [args.sqlcmd, '-S', args.server, '-E', '-d', database, '-b', '-y', '0', '-f', 'o:65001', '-Q', text],
        capture_output=True, check=False)
    if out.returncode != 0:
        raise SystemExit(f'sqlcmd failed ({database}): {out.stdout.decode("utf-8", "replace")[-500:]}{out.stderr.decode("utf-8", "replace")[-500:]}')
    body = ''.join(line for line in out.stdout.decode('utf-8-sig').splitlines()).strip()
    return json.loads(body, parse_float=Num, parse_int=Num) if body else []


ISO = re.compile(r'^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}')


def kind_of(value):
    if value is None:
        return None
    if isinstance(value, Num):
        return 'n'
    if isinstance(value, bool):
        return 'n'
    if isinstance(value, str) and ISO.match(value):
        return 'd'
    return 's'


def month_bounds(month):
    start = dt.date(int(month[:4]), int(month[5:7]), 1)
    end = dt.date(start.year + (start.month == 12), start.month % 12 + 1, 1)
    return start.isoformat(), end.isoformat()


def subject_rows(args, subject, month):
    start, end = month_bounds(month)
    query = (f"DECLARE @PeriodStart date = '{start}', @PeriodEnd date = '{end}'; "
             f"SELECT q.* FROM ({subject['query'].replace('{LegacyDb}', args.legacy_db)}) AS q FOR JSON PATH, INCLUDE_NULL_VALUES;")
    rows = sql_json(args, args.legacy_db, query)
    columns = subject['columns']
    types = []
    for c in columns:
        kinds = {kind_of(r.get(c)) for r in rows} - {None}
        if len(kinds) > 1:
            raise SystemExit(f"{subject['code']} {month}: column {c} has mixed types {kinds}")
        types.append(kinds.pop() if kinds else 's')
    values = [[None if r.get(c) is None else (str(int(r[c])) if isinstance(r[c], bool) else str(r[c])) for c in columns] for r in rows]
    return columns, types, values, rows


def legacy_results(args, subject, rows, month):
    table = RESULT_TABLE[subject['code']]
    if subject['code'] in TOX_SOUR:
        # TOX: ALL legacy rows of the month and kind, not only those the query found - a query that misses rows (or a
        # month without any) is then a parity difference, not a silently smaller comparison.
        start, end = month_bounds(month)
        result = sql_json(args, args.legacy_db,
                          f"SELECT CONVERT(nvarchar(36), r.EFID) AS EFID_, r.* FROM [dbo].[{table}] AS r WHERE r.[Date] >= '{start}' "
                          f"AND r.[Date] < '{end}' AND r.IsSour = {TOX_SOUR[subject['code']]} FOR JSON PATH, INCLUDE_NULL_VALUES;")
        return {legacy_key(subject, r): values_of(r) for r in result}
    efids = sorted({r['EFID'] for r in rows})
    if not efids:
        return {}
    found = {}
    for i in range(0, len(efids), 400):
        chunk = ', '.join(f"'{e}'" for e in efids[i:i + 400] if re.fullmatch(r'[0-9A-Fa-f-]{36}', e))
        result = sql_json(args, args.legacy_db,
                          f"SELECT CONVERT(nvarchar(36), r.EFID) AS EFID_, r.* FROM [dbo].[{table}] AS r "
                          f"WHERE r.EFID IN ({chunk}) FOR JSON PATH, INCLUDE_NULL_VALUES;")
        for r in result:
            found[legacy_key(subject, r)] = values_of(r)
    keys = set()
    for r in rows:
        keys.add(';'.join(str(r[c]) for c in subject['key'].split(';')))
    return {k: v for k, v in found.items() if k in keys}


def values_of(r):
    return {k: str(v) for k, v in r.items() if isinstance(v, Num) and k not in ('ID', 'EFID', 'EFID_') and not k.startswith('Check')}


def hse400(args, month):
    result = sql_json(args, args.legacy_db,
                      "SELECT r.* FROM [dbo].[CalcResult_AirGasCompositions_HSE400] AS r "
                      f"WHERE CONVERT(char(7), r.[DateTime], 126) = '{month}' FOR JSON PATH, INCLUDE_NULL_VALUES;")
    if not result:
        return None
    if len(result) != 1:
        raise SystemExit(f'HSE400 {month}: {len(result)} legacy rows')
    out = {}
    for k, v in result[0].items():
        for table in HSE400_TABLES:
            if k.startswith(table + '_') and isinstance(v, Num):
                # fx-shadow-stream-binding: keyed by the indicator name the ECR HSE400 reader gives DOCVALUE (Density20), not
                # by the template row key F_<X>: a fixture keyed F_<X> proved parity that the real reader could never give.
                name = k[len(table) + 1:]
                out.setdefault(table, {})[re.sub(r'_0(?=$|_)', '0', re.sub(r'_20(?=$|_)', '20', name))] = str(v)
    return out


def registry(args, stream_ids):
    rows = sql_json(args, args.app_db, """
        SELECT e.Id, e.Code, d.Code AS Reg, CONVERT(char(10), e.ValidFrom, 23) AS ValidFrom, CONVERT(char(10), e.ValidTo, 23) AS ValidTo,
               f.Code AS Field, v.ValueNumeric, v.ValueString, v.ValueBool, v.ValueRefEntryId
        FROM dic.RegistryEntry AS e
        JOIN cfg.RegistryDef AS d ON d.Id = e.RegistryDefId
        LEFT JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id
        LEFT JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
        WHERE d.Code IN ('STREAM', 'STREAM_CASE', 'GAS_COMPOSITION', 'COMPONENT') AND e.IsDeleted = 0
        FOR JSON PATH, INCLUDE_NULL_VALUES;""")
    entries = {}
    for r in rows:
        e = entries.setdefault(int(r['Id']), {'id': int(r['Id']), 'reg': r['Reg'], 'code': r['Code'],
                                             'from': r['ValidFrom'], 'to': r['ValidTo'], 'values': {}})
        field = r['Field']
        if field and field in FIELDS[r['Reg']]:
            value = (int(r['ValueRefEntryId']) if r['ValueRefEntryId'] is not None else
                     bool(r['ValueBool']) if r['ValueBool'] is not None else
                     str(r['ValueNumeric']) if r['ValueNumeric'] is not None else r['ValueString'])
            e['values'][field] = value
    streams = {i for i, e in entries.items() if e['reg'] == 'STREAM' and e['values'].get('LEGACY_ID') is not None
               and int(float(e['values']['LEGACY_ID'])) in stream_ids}
    cases = {i for i, e in entries.items() if e['reg'] == 'STREAM_CASE' and e['values'].get('STREAM') in streams}
    keep = streams | cases
    keep |= {i for i, e in entries.items() if e['reg'] == 'GAS_COMPOSITION' and e['values'].get('CASE') in cases}
    keep |= {i for i, e in entries.items() if e['reg'] == 'COMPONENT'}
    return [entries[i] for i in sorted(keep)]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--months', required=True)
    parser.add_argument('--out', required=True)
    parser.add_argument('--server', default='localhost')
    parser.add_argument('--legacy-db', default='ECR')
    parser.add_argument('--app-db', default='EcrLandUi')
    parser.add_argument('--sqlcmd', default='sqlcmd')
    parser.add_argument('--catalog', default=os.environ.get('ECR_FLERT_LEGACY_DIR') or 'C:/EcrData/flert-legacy')
    args = parser.parse_args()
    with open(os.path.join(args.catalog, 'flert-subjects.json'), encoding='utf-8') as f:
        catalog = json.load(f)   # customer data, outside git (human 10.12)
    subjects = catalog['subjects']
    sour_streams = {int(s) for split in catalog.get('sourSplit', {}).values() for s in split}
    os.makedirs(args.out, exist_ok=True)
    for month in args.months.split(','):
        fixture = {'month': month, 'subjects': []}
        streams = set(sour_streams)
        h400 = hse400(args, month)
        for subject in subjects:
            columns, types, values, rows = subject_rows(args, subject, month)
            if subject['code'] in ('FLERT_INT_SG', 'FLERT_TOX_SG'):
                streams |= {int(r[c]) for r in rows for c in ('StreamId', 'StreamIdTrain1') if r.get(c) is not None}
            streams |= {int(v) for r in rows for k, v in r.items() if k.startswith(('Sid_', 'SidTrain1_')) and v is not None}   # TOX_AGR
            fixture['subjects'].append({
                'code': subject['code'], 'columns': columns, 'types': types, 'rows': values,
                'expected': legacy_results(args, subject, rows, month)})
            print(f"{month} {subject['code']}: rows={len(values)} legacy={len(fixture['subjects'][-1]['expected'])}")
        fixture['hse400'] = h400
        fixture['registry'] = registry(args, streams)
        path = os.path.join(args.out, f'flert-parity-{month}.json.gz')
        data = json.dumps(fixture, ensure_ascii=False, separators=(',', ':'), sort_keys=True).encode('utf-8')
        with open(path, 'wb') as raw, gzip.GzipFile(filename='', mode='wb', fileobj=raw, mtime=0) as f:
            f.write(data)   # mtime 0: the same extract gives the same bytes
        print(f'{path}: {os.path.getsize(path)} bytes')
    return 0


if __name__ == '__main__':
    sys.exit(main())
