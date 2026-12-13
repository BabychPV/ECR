import { describe, expect, it } from 'vitest';
import type { CalcSubject } from '@/features/calcSubjects/api';
import type { SourceEntityStatus } from '@/api/types';
import { connectionGroups, isDraftEntity, writesTo } from '../ConnectionCards';
import type { DataSource } from '../dataSourceApi';

/** integ-pi-wizard-6, екран 1: колонка «Writes to» і групування сутностей за з'єднаннями. */
const Stream = { id: 4, code: 'FLARE_CALC', methodologyCode: 'FLARE-1', dataSourceCode: 'PI_AIR' } as unknown as CalcSubject;
const Registries = [{ id: 9, code: 'Flares', nameL10n: {} }] as never[];

describe('writesTo', () => {
  it('потік зовнішнього розрахунку має пріоритет над довідником', () => {
    const target = writesTo({ id: 1, registryDefId: 9 }, new Map([[1, Stream]]), Registries);
    expect(target).toEqual({ kind: 'Calc', label: 'FLARE_CALC', detail: 'FLARE-1' });
  });

  it('без потоку — довідник; без назви — його код', () => {
    expect(writesTo({ id: 2, registryDefId: 9 }, new Map(), Registries)).toEqual({ kind: 'Registry', label: 'Flares', detail: null });
  });

  it('нічого не прив’язано — «not set», а не порожня клітинка', () => {
    expect(writesTo({ id: 3, registryDefId: null }, new Map(), Registries).kind).toBe('None');
  });
});

describe('connectionGroups', () => {
  const connection = { id: 7, code: 'PI_AIR' } as DataSource;
  const entity = (id: number, dataSourceId: number, dataSourceCode: string) =>
    ({ id, dataSourceId, dataSourceCode, code: `E${String(id)}` }) as unknown as SourceEntityStatus;

  it('сутність без з’єднання в переліку не зникає — окрема картка з кодом з’єднання', () => {
    const groups = connectionGroups([connection], [entity(1, 7, 'PI_AIR'), entity(2, 8, 'GONE')]);
    expect(groups.map((group) => [group.connection.code, group.own.map((e) => e.id)])).toEqual([
      ['PI_AIR', [1]],
      ['GONE', [2]],
    ]);
    expect(groups[1]?.connection.id).toBeLessThan(0);
  });

  it('з’єднання без сутностей лишається карткою (у ній — «+ Add PI data»)', () => {
    expect(connectionGroups([connection], [])).toHaveLength(1);
  });
});

describe('isDraftEntity', () => {
  const none = { kind: 'None' as const, label: '', detail: null };

  it('сутність без розкладу, без читань і без призначення — чернетка', () => {
    expect(isDraftEntity({ lastRun: null }, none, undefined)).toBe(true);
  });

  it('є розклад, читання чи призначення — не чернетка', () => {
    expect(isDraftEntity({ lastRun: null }, none, { id: 1 } as never)).toBe(false);
    expect(isDraftEntity({ lastRun: { status: 'Success' } as never }, none, undefined)).toBe(false);
    expect(isDraftEntity({ lastRun: null }, { kind: 'Registry', label: 'x', detail: null }, undefined)).toBe(false);
  });
});
