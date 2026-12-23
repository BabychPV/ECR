"""Довідники моделі, чиї записи належать замовнику: у репозиторії лежить лише приклад тієї самої форми.

`split(registries)` повертає справжні записи (їх пишуть у приватний файл поза git) і підставляє в модель вигадані:
та сама кількість і ті самі посилання між довідниками, а коди - з префіксом EX_ (сплутане видно і можна прибрати). Довідник позначається
`"exampleData": true`; за цією позначкою tools/land/LandPrivateData.Lib.ps1 підставляє приватні записи, а без них не
пише нічого в довідник, який уже є в базі.
"""
import re

CODES = ('LAND_PERMITNUMBERS', 'LAND_WATER_BODY', 'LAND_PERMIT_WATER')
FIRST_PERMIT = 51  # 1..50 - номери з прикладу docs/delivery/reference-data/land-contract
_NUMBER = re.compile(r'^(KZ\d{2}[A-Z]{3}\d{8})(.*)$')


def split(registries):
    """registries: {код: довідник} (змінюється на місці) -> {код: [справжні записи]}."""
    private, permits, bodies, ids = {}, {}, {}, {}

    def permit(value):
        m = _NUMBER.match(value or '')
        if not m:
            raise ValueError('example_registries: неочікувана форма номера дозволу')
        n = permits.setdefault(m.group(1), FIRST_PERMIT + len(permits))
        return 'KZ%02dTST%08d%s' % (n, n, m.group(2))

    def body(value):
        return 'Water body %03d' % bodies.setdefault(value, len(bodies) + 1)

    def guid(value):
        return '00000000-0000-0000-0000-%012d' % ids.setdefault(value, len(ids) + 1) if value else value

    for code in CODES:
        reg = registries.get(code)
        if reg is None:
            continue
        private[code] = reg['entries']
        example = []
        for e in reg['entries']:
            x = dict(e)
            x['code'] = 'EX_' + (e['code'] if code == 'LAND_WATER_BODY' else permit(e['code']))
            name = permit(e['name']) if code == 'LAND_PERMITNUMBERS' else body(e['name'])
            x['name'] = x['en'] = name
            if 'fields' in e:
                f = dict(e['fields'])
                f['PERMIT_NUMBER'] = permit(f['PERMIT_NUMBER'])
                f['NAME_EN'] = name
                if 'KEY' in f:
                    f['KEY'] = x['code']
                for k in ('PERMIT_ID', 'WATER_BODY_ID'):
                    if k in f:
                        f[k] = guid(f[k])
                x['fields'] = f
            example.append(x)
        reg['entries'] = example
        reg['exampleData'] = True
    return private
