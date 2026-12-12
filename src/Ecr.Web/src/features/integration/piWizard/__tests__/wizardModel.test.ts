import { describe, expect, it } from 'vitest';
import {
  columnProblems,
  columnsBody,
  cronOf,
  ecrNameOf,
  examplesOf,
  initialColumns,
  lookbackDaysFrom,
  type PickedObject,
  type WizardColumn,
} from '../wizardModel';

/**
 * Модель майстра «Add PI data» (integ-pi-wizard-6). Інваріанти колонок — ті самі, що `SourceEntity.ConfigureColumns`:
 * проблему людина бачить на кроці 2, а не `422` після «Create».
 */

const View: PickedObject = {
  method: 'View',
  kind: 'TemplateView',
  code: 'FlareEventFull_Manual_V',
  displayName: null,
  path: null,
  sql: null,
};

/** AC-0: колонки `FlareEventFull_Manual_V`, як їх віддає `objects/columns` живого PI (11.12). */
const Flert = [
  { name: 'ID', dataType: 'Guid', suggestedRole: 'Key' as const },
  { name: 'Modified', dataType: 'DateTime', suggestedRole: 'ChangedAt' as const },
  { name: 'StartTime', dataType: 'DateTime', suggestedRole: 'Start' as const },
  { name: 'EndTime', dataType: 'DateTime', suggestedRole: 'End' as const },
  { name: 'Name', dataType: 'String', suggestedRole: null },
  { name: 'EventFrameID', dataType: 'Guid', suggestedRole: null },
  { name: 'Volume m3', dataType: 'Double', suggestedRole: null },
];

function col(patch: Partial<WizardColumn> & Pick<WizardColumn, 'name'>): WizardColumn {
  return { dataType: null, example: null, selected: true, role: 'Text', ecrName: patch.name, ...patch };
}

describe('initialColumns — AC-0', () => {
  it('обрано лише підказані сервером ролі: ID=Key, Modified=ChangedAt, StartTime=Start, EndTime=End', () => {
    const columns = initialColumns(Flert, new Map([['ID', 'f1d4de7c']]));

    expect(columns.filter((c) => c.selected).map((c) => `${c.name}=${c.role}`)).toEqual([
      'ID=Key',
      'Modified=ChangedAt',
      'StartTime=Start',
      'EndTime=End',
    ]);
    expect(columns.find((c) => c.name === 'ID')?.example).toBe('f1d4de7c');
    // Не обрана числова — Value, решта — Text (коли людина поставить галочку).
    expect(columns.find((c) => c.name === 'Volume m3')?.role).toBe('Value');
    expect(columns.find((c) => c.name === 'Name')?.role).toBe('Text');
    expect(columnProblems(View, columns)).toEqual([]);
  });

  it('назва в ECR без пробілів і унікальна без регістру', () => {
    expect(ecrNameOf('Volume m3')).toBe('Volumem3');
    const columns = initialColumns(
      [
        { name: 'a b', dataType: null, suggestedRole: null },
        { name: 'AB', dataType: null, suggestedRole: null },
      ],
      new Map(),
    );
    expect(columns.map((c) => c.ecrName)).toEqual(['ab', 'AB2']);
  });
});

describe('columnProblems — ті самі правила, що на сервері', () => {
  it('немає ключа, два Start, немає Start у подій, дубль назви, ChangedAt не дата', () => {
    expect(columnProblems(View, []).map((p) => p.key)).toEqual(['piWizard.problem.none']);
    expect(columnProblems(View, [col({ name: 'StartTime', role: 'Start' })]).map((p) => p.key)).toEqual(['piWizard.problem.key']);
    expect(
      columnProblems(View, [
        col({ name: 'ID', role: 'Key' }),
        col({ name: 'A', role: 'Start' }),
        col({ name: 'B', role: 'Start' }),
      ]).map((p) => p.key),
    ).toEqual(['piWizard.problem.single']);
    expect(columnProblems(View, [col({ name: 'ID', role: 'Key' })]).map((p) => p.key)).toEqual(['piWizard.problem.start']);
    expect(
      columnProblems(View, [
        col({ name: 'ID', role: 'Key' }),
        col({ name: 'S', role: 'Start', ecrName: 'x' }),
        col({ name: 'T', role: 'Text', ecrName: 'X' }),
      ]).map((p) => p.key),
    ).toEqual(['piWizard.problem.duplicate']);
    expect(
      columnProblems(View, [
        col({ name: 'ID', role: 'Key' }),
        col({ name: 'S', role: 'Start' }),
        col({ name: 'M', role: 'ChangedAt', dataType: 'String' }),
      ]).map((p) => p.key),
    ).toEqual(['piWizard.problem.changedAtType']);
  });

  it('шаблону елементів Start не потрібен; не обрані колонки не рахуються', () => {
    const element: PickedObject = { ...View, method: 'Template', kind: 'ElementTemplate' };
    expect(columnProblems(element, [col({ name: 'Name', role: 'Key' }), col({ name: 'X', role: 'Key', selected: false })])).toEqual([]);
  });
});

describe('columnsBody / розклад', () => {
  it('тіло PUT columns: лише обрані, sql лише для Sql', () => {
    const body = columnsBody(View, [col({ name: 'ID', role: 'Key', ecrName: ' EventId ' }), col({ name: 'X', selected: false })]);
    expect(body).toEqual({ readMethod: 'View', sql: null, columns: [{ columnName: 'ID', role: 'Key', ecrName: 'EventId', dataType: null }] });
    expect(columnsBody({ ...View, method: 'Sql', sql: 'SELECT 1' }, []).sql).toBe('SELECT 1');
  });

  it('cron за частотою; вікно історії 1…366 днів', () => {
    expect(cronOf('Hourly')).toBe('0 0 * * * ?');
    expect(cronOf('Daily')).toBe('0 0 6 * * ?');
    expect(cronOf('Manual')).toBeNull();
    const now = new Date('2026-12-12T10:00:00Z');
    expect(lookbackDaysFrom('2026-12-01', now)).toBe(12);
    expect(lookbackDaysFrom('2020-01-01', now)).toBe(366);
    expect(lookbackDaysFrom('', now)).toBeNull();
  });

  it('приклади — перший непорожній рядок колонки', () => {
    const examples = examplesOf([{ name: 'a' }, { name: 'b' }], [
      [null, 'x'],
      [5, 'y'],
    ]);
    expect(examples.get('a')).toBe('5');
    expect(examples.get('b')).toBe('x');
  });
});

describe('розклад: не частіше ніж раз на 5 хв (стеля сервера SRC, #1137)', () => {
  it('кожен варіант майстра — фіксовані секунда й хвилина, тобто не частіше ніж щогодини', () => {
    for (const every of ['Hourly', 'Daily', 'Manual'] as const) {
      const cron = cronOf(every);
      if (cron === null) continue;
      const [second, minute] = cron.split(' ');
      expect(second, every).toMatch(/^\d+$/);
      expect(minute, every).toMatch(/^\d+$/);
    }
  });
});
