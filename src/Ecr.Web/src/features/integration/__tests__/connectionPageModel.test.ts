import { describe, expect, it } from 'vitest';
import type { SourceEntityStatus } from '@/api/types';
import type { CalcSubject } from '@/features/calcSubjects/api';
import {
  connectionTabs,
  entityRowView,
  externalCalcHref,
  ownEntities,
  resolveConnectionTab,
  showUnboundNote,
} from '../connectionPageModel';

/**
 * ux-sources-panel (людина 16.12): логіка розкладки сторінки з'єднання — вкладки за правами, один рядок на сутність,
 * пояснення «не прив'язана» один раз, «Feeds» → картка зовнішнього розрахунку.
 */
function entity(overrides: Partial<SourceEntityStatus> = {}): SourceEntityStatus {
  return {
    id: 11,
    code: 'FLARE_EF',
    displayName: 'Flaring events',
    dataSourceId: 7,
    dataSourceCode: 'PI-MAIN',
    entityPath: '\\\\AF\\Plant\\Flaring',
    kind: 'EventTemplate',
    keyAttribute: null,
    registryDefId: null,
    isActive: true,
    lastRun: null,
    oldestGap: null,
    ...overrides,
  } as unknown as SourceEntityStatus;
}

function subject(overrides: Partial<CalcSubject> = {}): CalcSubject {
  return { id: 501, code: 'FLARE_CALC', methodologyCode: 'GHG-FL-3', ...overrides } as unknown as CalcSubject;
}

describe('connectionTabs / resolveConnectionTab', () => {
  it('усі права: сутності першими, далі з\'єднання, розклад, події', () => {
    expect(connectionTabs({ canView: true, canSchedule: true })).toEqual(['entities', 'connection', 'schedule', 'events']);
  });

  it('без Integration.Manage — без сутностей і подій; без EditSchedule — без розкладу', () => {
    expect(connectionTabs({ canView: false, canSchedule: false })).toEqual(['connection']);
    expect(connectionTabs({ canView: false, canSchedule: true })).toEqual(['connection', 'schedule']);
    expect(connectionTabs({ canView: true, canSchedule: false })).toEqual(['entities', 'connection', 'events']);
  });

  it('?tab= лише з видимих; невідома чи недоступна за правами — перша видима', () => {
    const tabs = connectionTabs({ canView: false, canSchedule: false });
    expect(resolveConnectionTab('entities', tabs)).toBe('connection');
    expect(resolveConnectionTab('nonsense', connectionTabs({ canView: true, canSchedule: true }))).toBe('entities');
    expect(resolveConnectionTab(null, connectionTabs({ canView: true, canSchedule: true }))).toBe('entities');
    expect(resolveConnectionTab('schedule', connectionTabs({ canView: true, canSchedule: true }))).toBe('schedule');
  });
});

describe('entityRowView', () => {
  it('рядок: вид, назва, код, шлях (для підказки), без «Feeds», коли розрахунок не читає сутність', () => {
    const view = entityRowView(entity(), new Map());
    expect(view).toMatchObject({
      id: 11,
      code: 'FLARE_EF',
      kind: 'EventTemplate',
      path: '\\\\AF\\Plant\\Flaring',
      keyed: true,
      keyAttribute: null,
      bound: false,
      feeds: null,
      isActive: true,
    });
  });

  it('«Feeds»: розрахунок, що читає сутність, з методологією; порожня методологія — null', () => {
    expect(entityRowView(entity(), new Map([[11, subject()]])).feeds).toEqual({ id: 501, code: 'FLARE_CALC', methodology: 'GHG-FL-3' });
    expect(entityRowView(entity(), new Map([[11, subject({ methodologyCode: '' })]])).feeds?.methodology).toBeNull();
    // Розрахунок іншої сутності — не цей рядок.
    expect(entityRowView(entity(), new Map([[12, subject()]])).feeds).toBeNull();
  });

  it('прив\'язана до довідника; атрибут без ключа (не вʼюха й не шаблон) — keyed=false', () => {
    const view = entityRowView(entity({ kind: 'Attribute', code: 'FG|Flow', registryDefId: 3 } as Partial<SourceEntityStatus>), new Map());
    expect(view.bound).toBe(true);
    expect(view.keyed).toBe(false);
  });
});

describe('ownEntities / showUnboundNote / externalCalcHref', () => {
  it('лише сутності цього з\'єднання, порядок сервера', () => {
    const rows = [entity({ id: 1 }), entity({ id: 2, dataSourceId: 8 }), entity({ id: 3 })];
    expect(ownEntities(rows, 7).map((row) => row.id)).toEqual([1, 3]);
  });

  it('«не прив\'язана» — один раз і лише коли така є', () => {
    expect(showUnboundNote([{ bound: true }, { bound: true }])).toBe(false);
    expect(showUnboundNote([{ bound: true }, { bound: false }, { bound: false }])).toBe(true);
    expect(showUnboundNote([])).toBe(false);
  });

  it('картка розрахунку — та сама адреса, що й у задачах проєкту', () => {
    expect(externalCalcHref({ id: 501 })).toBe('/admin/external-calculations?panel=subject-501');
  });
});
