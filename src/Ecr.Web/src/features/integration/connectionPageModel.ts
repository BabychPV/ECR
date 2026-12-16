import type { SourceEntityStatus } from '@/api/types';
import type { CalcSubject } from '@/features/calcSubjects/api';
import type { CatalogKind } from '@/features/mapping/piafCatalogApi';
import { KeyedKinds } from './KeyAttributeModal';
import { sourceEntityKind, sourceEntityLabel } from './sourceEntityKind';

/**
 * Сторінка з'єднання (ux-sources-panel, людина 16.12: «це вікно … не зручне») — чиста логіка розкладки, без React.
 *
 * ⚠ Рішення: повноширинна сторінка за ТІЄЮ САМОЮ адресою `/admin/sources?panel=<code>` замість шухляди 520 px —
 * так само, як сторінка сутності (`?entity=`): посилання й e2e, що відкривають `?panel=`, лишаються чинними, а
 * таблиця сутностей отримує всю ширину (1366 без горизонтальної прокрутки).
 */

/** Вкладки сторінки з'єднання в порядку показу. */
export type ConnectionTab = 'entities' | 'connection' | 'schedule' | 'events';

/**
 * Видимі вкладки за правами. ⛔ Без `Integration.Manage` немає сутностей і подій (їхні переліки читаються з цим правом),
 * без `Integration.EditSchedule` — розкладів (сервер вимагає його й на перелік). Сутності — першими: щоденна робота
 * адміністратора саме там; «Connection» лишається завжди.
 */
export function connectionTabs(rights: { readonly canView: boolean; readonly canSchedule: boolean }): ConnectionTab[] {
  return [
    ...(rights.canView ? (['entities'] as const) : []),
    'connection' as const,
    ...(rights.canSchedule ? (['schedule'] as const) : []),
    ...(rights.canView ? (['events'] as const) : []),
  ];
}

/** Вкладка з `?tab=`; невідома чи недоступна за правами — перша видима (застаріле посилання не дає порожньої сторінки). */
export function resolveConnectionTab(param: string | null, tabs: readonly ConnectionTab[]): ConnectionTab {
  const found = tabs.find((tab) => tab === param);

  return found ?? tabs[0] ?? 'connection';
}

/** Розрахунок, який читає сутність (колонка «Feeds»). */
export interface FeedsCalc {
  readonly id: number;
  readonly code: string;
  readonly methodology: string | null;
}

/** Рядок таблиці сутностей — ОДИН компактний рядок: вид, назва, код; решта — у своїх колонках. */
export interface EntityRowView {
  readonly id: number;
  readonly code: string;
  readonly label: string;
  readonly kind: CatalogKind | null;
  /** Ланцюг власників у PI — у підказці назви, а не окремим рядком. */
  readonly path: string | null;
  /** Вид із атрибутом ключа (вʼюха, шаблони) — колонка «Key attribute» має значення й кнопку зміни. */
  readonly keyed: boolean;
  readonly keyAttribute: string | null;
  readonly bound: boolean;
  readonly feeds: FeedsCalc | null;
  readonly isActive: boolean;
}

export function entityRowView(entity: SourceEntityStatus, streams: ReadonlyMap<number, CalcSubject>): EntityRowView {
  const kind = sourceEntityKind(entity);
  const stream = streams.get(entity.id);

  return {
    id: entity.id,
    code: entity.code,
    label: sourceEntityLabel(entity),
    kind,
    path: entity.entityPath ?? null,
    keyed: kind !== null && KeyedKinds.has(kind),
    keyAttribute: entity.keyAttribute ?? null,
    bound: entity.registryDefId != null,
    feeds:
      stream === undefined
        ? null
        : { id: stream.id, code: stream.code, methodology: stream.methodologyCode.length > 0 ? stream.methodologyCode : null },
    isActive: entity.isActive,
  };
}

/** Сутності цього з'єднання (порядок сервера). */
export function ownEntities(all: readonly SourceEntityStatus[], dataSourceId: number): SourceEntityStatus[] {
  return all.filter((entity) => entity.dataSourceId === dataSourceId);
}

/**
 * Пояснення «не прив'язана — значення лише в документи» показується ОДИН раз над таблицею, і лише коли є хоч одна
 * неприв'язана сутність (раніше — п'ятьма рядками в кожному рядку таблиці).
 */
export function showUnboundNote(rows: readonly Pick<EntityRowView, 'bound'>[]): boolean {
  return rows.some((row) => !row.bound);
}

/** Картка розрахунку на сторінці «External calculations». */
export function externalCalcHref(feeds: Pick<FeedsCalc, 'id'>): string {
  return `/admin/external-calculations?panel=subject-${String(feeds.id)}`;
}
