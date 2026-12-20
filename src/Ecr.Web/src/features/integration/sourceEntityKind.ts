import type { SourceEntityStatus } from '@/api/types';
import type { CatalogKind } from '@/features/mapping/piafCatalogApi';

/** What is needed from an entity row to name its kind and label. */
type EntityLike = Pick<SourceEntityStatus, 'code' | 'displayName' | 'entityPath' | 'transport'> & {
  readonly kind?: SourceEntityStatus['kind'] | undefined;
};

/**
 * Kind of a stored collection entity (PI-FLOW-A, `D-597`).
 *
 * ✎ ui2: the kind is read from the API (`kind`, column `ext.SourceEntity.Kind`); `Unclassified` — its own badge (old entities
 * with an empty path are not labelled with an invented kind). Deriving from the code/path form is only a fallback, when `kind` did not
 * arrive (an old server). Its rules are the same ones by which the PI SQL Client catalog creates items:
 * `element|attribute` — an attribute; PI SQL Client without a path — an event template (the catalog gives it no path);
 * the rest — an element. Unknown — `null`, no badge (better without a label than with an invented one).
 */
export function sourceEntityKind(entity: EntityLike): CatalogKind | null {
  if (entity.kind !== undefined && entity.kind !== null) return entity.kind;
  if (entity.code.includes('|')) return 'Attribute';
  if (entity.transport === 'PiSqlClient' && (entity.entityPath === null || entity.entityPath.length === 0)) {
    return 'EventTemplate';
  }
  if (entity.transport === 'PiSqlClient' || entity.transport === 'PiWebApi') return 'Element';

  return null;
}

/**
 * Entity label with the owner (human Q2: "an attribute must not walk alone").
 *
 * ⛔ Human's colleague 09.12: in the Entities tab there was "Name_En / 0001" — it is not visible that `0001` is an element and `Name_En` is
 * its attribute. The PI-FLOW-A catalog label already carries the chain `template › element › attribute`; for entities created
 * earlier (label = the attribute name), the chain is composed from the code `element|attribute`.
 */
export function sourceEntityLabel(entity: EntityLike): string {
  const name = entity.displayName ?? '';
  if (name.includes('›')) return name;

  const separator = entity.code.lastIndexOf('|');
  if (separator > 0) return `${entity.code.slice(0, separator)} › ${entity.code.slice(separator + 1)}`;

  return name.length > 0 ? name : entity.code;
}
