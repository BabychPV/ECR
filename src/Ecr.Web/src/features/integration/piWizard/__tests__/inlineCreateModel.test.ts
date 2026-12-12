import { describe, expect, it } from 'vitest';
import {
  codeOf,
  EcrCodePattern,
  newStreamBody,
  newStreamMissing,
  plannedRegistryFields,
  registryFieldsByColumn,
} from '../inlineCreateModel';
import type { WizardColumn } from '../wizardModel';

const column = (name: string, role: WizardColumn['role'], selected = true, ecrName = name): WizardColumn => ({
  name,
  dataType: null,
  example: null,
  selected,
  role,
  ecrName,
});

describe('inline create model (integ-pi-wizard-inline-create)', () => {
  it('codeOf: код ECR з назви вʼюхи — латиниця, перша літера, до 64', () => {
    expect(codeOf('FlareDailyReport_V')).toBe('FlareDailyReport_V');
    expect(codeOf('Flare Daily-Report')).toBe('FlareDailyReport');
    expect(codeOf('2023 events')).toBe('F2023events');
    expect(codeOf('Факел', 'Stream')).toBe('Stream');
    expect(codeOf('x'.repeat(80))).toHaveLength(64);
    for (const text of ['FlareDailyReport_V', '2023 events', 'Факел', 'x'.repeat(80)]) expect(codeOf(text)).toMatch(EcrCodePattern);
  });

  it('newStreamMissing: назва, код і методологія обовʼязкові', () => {
    expect(newStreamMissing({ code: ' ', name: '', methodologyId: null })).toEqual(['code', 'name', 'methodology']);
    expect(newStreamMissing({ code: 'S', name: 'S', methodologyId: 4 })).toEqual([]);
  });

  it('newStreamBody: поля джерела — з ролей кроку 2, код/назва/методологія — з форми, решта порожня', () => {
    const body = newStreamBody(
      {
        dataSourceId: 3,
        sourceEntityId: 77,
        eventIdColumn: 'ID',
        keyColumns: ['ID'],
        rangeColumn: 'StartTime',
        dateColumn: 'StartTime',
        modifiedColumn: 'Modified',
        query: null,
        viewColumns: [{ kind: 'Input', sourceName: 'Volume', columnName: 'Volume', dataType: 'Number', isVisible: true }],
      },
      { code: ' FlareDailyReport_V ', name: ' Flare daily ', methodologyId: 9 },
    );

    expect(body).toMatchObject({
      id: null,
      code: 'FlareDailyReport_V',
      name: 'Flare daily',
      methodologyId: 9,
      dataSourceId: 3,
      sourceEntityId: 77,
      eventIdColumn: 'ID',
      keyColumns: ['ID'],
      rangeColumn: 'StartTime',
      dateColumn: 'StartTime',
      modifiedColumn: 'Modified',
      grain: 'Event',
      isActive: true,
      projects: [],
      rowMethodologies: [],
      scheduleCron: null,
      unpackKind: 'None',
    });
    expect(body.viewColumns).toHaveLength(1);
  });

  it('plannedRegistryFields: поле на кожну обрану колонку, Key — ключове, коди унікальні, типи за роллю', () => {
    const planned = plannedRegistryFields([
      column('ID', 'Key'),
      column('StartTime', 'Start'),
      column('Volume', 'Value'),
      column('Vol ume', 'Value', true, 'Volume'),
      column('Name', 'Text', false),
    ]);

    expect(planned.map((item) => [item.column, item.field.code, item.field.dataType, item.field.isKey])).toEqual([
      ['ID', 'ID', 'String', true],
      ['StartTime', 'StartTime', 'Date', false],
      ['Volume', 'Volume', 'Decimal', false],
      ['Vol ume', 'Volume_2', 'Decimal', false],
    ]);
    expect(planned.every((item) => !item.field.isRequired && item.field.id === null)).toBe(true);
    expect(planned.map((item) => item.field.ordinal)).toEqual([1, 2, 3, 4]);
  });

  it('registryFieldsByColumn: колонка → Id поля за кодом', () => {
    const planned = plannedRegistryFields([column('ID', 'Key'), column('Volume', 'Value')]);
    const fields = [
      { id: 51, code: 'VOLUME' },
      { id: 50, code: 'ID' },
    ] as Parameters<typeof registryFieldsByColumn>[0]['fields'];

    expect(registryFieldsByColumn({ fields }, planned)).toEqual({ ID: 50, Volume: 51 });
    expect(registryFieldsByColumn({ fields: [] }, planned)).toEqual({ ID: null, Volume: null });
  });
});
