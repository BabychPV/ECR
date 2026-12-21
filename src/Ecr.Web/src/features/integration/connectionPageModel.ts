import type { SourceEntityStatus } from '@/api/types';
import type { CalcSubject } from '@/features/calcSubjects/api';
import type { CatalogKind } from '@/features/mapping/piafCatalogApi';
import { KeyedKinds } from './KeyAttributeModal';
import { sourceEntityKind, sourceEntityLabel } from './sourceEntityKind';

/**
 * The connection page (ux-sources-panel, human 16.12: "this window … is not convenient") — pure layout logic, without React.
 *
 * ⚠ Decision: a full-width page at the SAME address `/admin/sources?panel=<code>` instead of a 520 px drawer —
 * the same as the entity page (`?entity=`): links and e2e that open `?panel=` stay valid, and
 * the entity table gets the full width (1366 without horizontal scrolling).
 */

/** Connection page tabs in display order. */
export type ConnectionTab = 'entities' | 'connection' | 'schedule' | 'events';

/**
 * Visible tabs by rights. ⛔ Without `Integration.Manage` there are no entities and events (their lists are read with this right),
 * without `Integration.EditSchedule` — no schedules (the server requires it for the list too). Entities come first: the administrator's daily work
 * is exactly there; "Connection" always stays.
 */
export function connectionTabs(rights: { readonly canView: boolean; readonly canSchedule: boolean }): ConnectionTab[] {
  return [
    ...(rights.canView ? (['entities'] as const) : []),
    'connection' as const,
    ...(rights.canSchedule ? (['schedule'] as const) : []),
    ...(rights.canView ? (['events'] as const) : []),
  ];
}

/** The tab from `?tab=`; unknown or unavailable by rights — the first visible (a stale link does not give an empty page). */
export function resolveConnectionTab(param: string | null, tabs: readonly ConnectionTab[]): ConnectionTab {
  const found = tabs.find((tab) => tab === param);

  return found ?? tabs[0] ?? 'connection';
}

/** A calculation that reads the entity (the "Feeds" column). */
export interface FeedsCalc {
  readonly id: number;
  readonly code: string;
  readonly methodology: string | null;
}

/** Entity table row — ONE compact row: kind, name, code; the rest — in their own columns. */
export interface EntityRowView {
  readonly id: number;
  readonly code: string;
  readonly label: string;
  readonly kind: CatalogKind | null;
  /** Owner chain in PI — in the name hint, not a separate row. */
  readonly path: string | null;
  /** A kind with a key attribute (view, templates) — the "Key attribute" column has a value and a change button. */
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

/** Entities of this connection (server order). */
export function ownEntities(all: readonly SourceEntityStatus[], dataSourceId: number): SourceEntityStatus[] {
  return all.filter((entity) => entity.dataSourceId === dataSourceId);
}

/**
 * The explanation "not bound — values go only to documents" is shown ONCE above the table, and only when there is at least one
 * unbound entity (before — five lines in every table row).
 */
export function showUnboundNote(rows: readonly Pick<EntityRowView, 'bound'>[]): boolean {
  return rows.some((row) => !row.bound);
}

/** A calculation card on the "External calculations" page. */
export function externalCalcHref(feeds: Pick<FeedsCalc, 'id'>): string {
  return `/admin/external-calculations?panel=subject-${String(feeds.id)}`;
}
