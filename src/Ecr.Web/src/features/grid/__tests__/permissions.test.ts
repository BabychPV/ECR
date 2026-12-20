import { describe, it, expect, vi } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { addRowDenialOf, cellKey, confirmationOf, decide, guardOf } from '@/features/grid/permissions';

/** Cell permissions come from the server and are shown, not guessed. */
function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Обсяг',
    dataType: 'Decimal',
    ordinal: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
    ...overrides,
  };
}

function slice(
  permissions: Record<string, string>,
  columns: ColumnDto[] = [column()],
  confirmations: Record<string, string> = {},
): TableSliceDto {
  return {
    tableInstanceId: 1,
    periodKey: 202603,
    columns,
    rows: [
      {
        rowKey: 'R1',
        ordinal: 1,
        rowKind: 'Static',
        label: null,
        rowVersion: '0x01',
        cells: {},
        isOrphaned: false,
      },
    ],
    cellPermissions: permissions,
    cellConfirmations: confirmations,
  };
}

describe('Права по комірках', () => {
  it('read-only комірки візуально відрізняються', () => {
    const decision = decide(slice({}), 'R1', column({ isReadOnly: true }));

    expect(decision.editable).toBe(false);

    // ⚠ The reason name is VERBATIM the server's (`EditDenyReason.ColumnReadOnly`).
    // Before the audit the client had its own `ReadOnlyColumn`, and the server never
    // matched it (`A7-02`).
    expect(decision.reason).toBe('ColumnReadOnly');
  });

  it('ФВ-6.17: підказка показує причину заборони, а не просто «недоступно»', () => {
    // ⚠ A user who sees a grey cell without an explanation goes to the
    // administrator, and the administrator goes to the developer.
    const decision = decide(slice({ [cellKey('R1', 'C1')]: 'PeriodClosed' }), 'R1', column());

    expect(decision.reason).toBe('PeriodClosed');

    // ⚠ The NAMED reason is checked, not a specific text: texts live in
    // the catalog on the server (D-95), and a test repeating them would break on
    // every wording change while protecting nothing.
    expect(decision.hint).toContain('PeriodClosed');
    expect(decision.hint).not.toBe(decide(slice({ [cellKey('R1', 'C1')]: 'NoGrant' }), 'R1', column()).hint);
  });

  it('редагування забороненої комірки не надсилає запит на сервер', async () => {
    const send = vi.fn();
    const guard = guardOf(slice({ [cellKey('R1', 'C1')]: 'NoPermission' }));

    const reason = guard('R1', 'C1');
    if (reason === null) send();

    expect(reason).not.toBeNull();
    expect(send).not.toHaveBeenCalled();
  });

  it('обчислені комірки не редагуються', () => {
    for (const dataType of ['Formula', 'Calculated']) {
      const decision = decide(slice({}), 'R1', column({ dataType }));

      expect(decision.editable).toBe(false);
      expect(decision.reason).toBe('CalculatedCell');
    }
  });

  it('відсутність запису у словнику прав означає ДОЗВІЛ', () => {
    // The server returns only deviations: a dictionary for 500×60 with permissions for every
    // cell would weigh more than the data itself.
    expect(decide(slice({}), 'R1', column()).editable).toBe(true);
  });

  it('невідома причина від сервера НЕ відкриває редагування', () => {
    // ⛔ A new reason on the server would otherwise open editing where it
    // has just been forbidden.
    const decision = decide(slice({ [cellKey('R1', 'C1')]: 'СутоНоваПричина' }), 'R1', column());

    expect(decision.editable).toBe(false);

    // ⚠ And does not pass it off as "no right": substituting a familiar reason for an unknown one
    // means lying to the user about why the cell is grey.
    expect(decision.reason).toBeNull();

    // ⚠ The server's reason reaches the user even without a translation: otherwise
    // a new name turns into a meaningless "unavailable".
    expect(decision.hint).toContain('СутоНоваПричина');
  });

  it('усі причини сервера мають власний текст, а не спільну заглушку', () => {
    // The list is checked against `EditDenyReason` by the architecture test
    // `Кожна_причина_заборони_має_підказку_на_клієнті`; here we check that the
    // texts are DIFFERENT — otherwise "there is a hint" would mean the same "unavailable".
    const reasons = ['PeriodClosed', 'DocumentSubmitted', 'SimulationReadOnly', 'ProjectArchived'];

    const hints = reasons.map(
      (reason) => decide(slice({ [cellKey('R1', 'C1')]: reason }), 'R1', column()).hint,
    );

    expect(new Set(hints).size).toBe(reasons.length);
  });

  it('Q-191: серверна причина переважає локальну евристику "обчислена колонка"', () => {
    // The column is computed (locally it would give `CalculatedCell`), but the server has already
    // surfaced a higher-priority reason by the full `EditRules.CanEdit` queue
    // (document submitted — checked EARLIER than `CalculatedCell`). The client
    // must show the SERVER's reason, not its own local guess.
    const data = slice(
      { [cellKey('R1', 'C1')]: 'DocumentSubmitted' },
      [column({ dataType: 'Formula' })],
    );

    const decision = decide(data, 'R1', column({ dataType: 'Formula' }));

    expect(decision.reason).toBe('DocumentSubmitted');
    expect(decision.reason).not.toBe('CalculatedCell');
  });

  it('Q-191: серверна причина переважає локальну евристику "read-only колонка"', () => {
    // The same case for the second local heuristic: the column is read-only
    // (locally it would give `ColumnReadOnly`), but the project is archived — a reason that
    // stands much higher in the server's queue.
    const data = slice(
      { [cellKey('R1', 'C1')]: 'ProjectArchived' },
      [column({ isReadOnly: true })],
    );

    const decision = decide(data, 'R1', column({ isReadOnly: true }));

    expect(decision.reason).toBe('ProjectArchived');
    expect(decision.reason).not.toBe('ColumnReadOnly');
  });

  it('сторож вставки і сіра комірка ніколи не розходяться', () => {
    // One predicate for both behaviours: otherwise "the cell is grey" and "it will not be pasted
    // here" would answer by different rules.
    const data = slice({ [cellKey('R1', 'C1')]: 'DocumentSubmitted' });

    expect(guardOf(data)('R1', 'C1')).toBe(decide(data, 'R1', column()).hint);
  });
});

describe('Підтвердження перед правкою (ФВ-2.16, #43)', () => {
  it('комірка без запису в cellConfirmations підтвердження не потребує', () => {
    expect(confirmationOf(slice({}), 'R1', column())).toBeNull();
  });

  it('комірка з cellConfirmations повертає пояснення для діалогу', () => {
    const hint = 'Період поза вікном дії дозволу.';
    const data = slice({}, [column()], { [cellKey('R1', 'C1')]: hint });

    expect(confirmationOf(data, 'R1', column())).toBe(hint);
  });

  it('комірка лишається редаговною — AllowWithConfirmation не заборона', () => {
    // ⚠ `#43` is not about a grey cell: `cellPermissions` is empty for it,
    // `decide(...).editable` is `true`. The gate is separate, in `onBeforeEdit`.
    const data = slice({}, [column()], { [cellKey('R1', 'C1')]: 'Потрібне підтвердження.' });

    expect(decide(data, 'R1', column()).editable).toBe(true);
    expect(confirmationOf(data, 'R1', column())).not.toBeNull();
  });

  it('заборона й підтвердження на різних комірках не плутаються', () => {
    const data = slice(
      { [cellKey('R1', 'C1')]: 'PeriodClosed' },
      [column({ code: 'C1' }), column({ code: 'C2' })],
      { [cellKey('R1', 'C2')]: 'Потрібне підтвердження.' },
    );

    expect(confirmationOf(data, 'R1', column({ code: 'C1' }))).toBeNull();
    expect(confirmationOf(data, 'R1', column({ code: 'C2' }))).not.toBeNull();
  });
});

describe('addRowDenialOf (D9: «Add row» без гранту)', () => {
  const twoRows = (permissions: Record<string, string>): TableSliceDto => {
    const base = slice(permissions);
    return { ...base, rows: [...base.rows, { ...base.rows[0]!, rowKey: 'R2', ordinal: 2 }] };
  };

  it('кожна вхідна комірка відхилена грантом — кнопка вимкнена з причиною', () => {
    const denial = addRowDenialOf(
      twoRows({ [cellKey('R1', 'C1')]: 'InsufficientGrantLevel', [cellKey('R2', 'C1')]: 'InsufficientGrantLevel' }),
    );

    expect(denial?.reason).toBe('InsufficientGrantLevel');
    expect(denial?.hint).not.toBe('');
  });

  it('хоч одна комірка дозволена або відхилена не грантом — null', () => {
    expect(addRowDenialOf(twoRows({ [cellKey('R1', 'C1')]: 'NoGrant' }))).toBeNull();
    expect(
      addRowDenialOf(twoRows({ [cellKey('R1', 'C1')]: 'NoGrant', [cellKey('R2', 'C1')]: 'PeriodClosed' })),
    ).toBeNull();
  });

  it('C1 без гранту, але C2 дозволена — null (сервер вирішує на рівні рядка)', () => {
    const columns = [column(), column({ id: 2, code: 'C2', ordinal: 2 })];
    const denied = { [cellKey('R1', 'C1')]: 'NoGrant', [cellKey('R2', 'C1')]: 'NoGrant' };
    const base = slice(denied, columns);
    const two: TableSliceDto = { ...base, rows: [...base.rows, { ...base.rows[0]!, rowKey: 'R2', ordinal: 2 }] };

    expect(addRowDenialOf(two)).toBeNull();
    // all columns × all rows rejected — the reason is from the first rejected one
    const all = {
      ...denied,
      [cellKey('R1', 'C2')]: 'InsufficientGrantLevel',
      [cellKey('R2', 'C2')]: 'InsufficientGrantLevel',
    };
    expect(addRowDenialOf({ ...two, cellPermissions: all })?.reason).toBe('NoGrant');
  });

  it('порожня таблиця — null (права не відомі)', () => {
    expect(addRowDenialOf({ ...slice({}), rows: [] })).toBeNull();
  });
});