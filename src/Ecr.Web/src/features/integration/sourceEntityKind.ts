import type { SourceEntityStatus } from '@/api/types';
import type { CatalogKind } from '@/features/mapping/piafCatalogApi';

/** Те, що потрібно від рядка сутності, щоб назвати її вид і підпис. */
type EntityLike = Pick<SourceEntityStatus, 'code' | 'displayName' | 'entityPath' | 'transport'>;

/**
 * Вид збереженої сутності збору (PI-FLOW-A, `D-597`).
 *
 * ⚠ Виводиться з форми коду/шляху, а не читається з бази: колонки `ext.SourceEntity.Kind` ще немає (міграція —
 * окремим PR, одна міграція в польоті). Правила — ті самі, якими каталог PI SQL Client заводить позиції:
 * `елемент|атрибут` — атрибут; PI SQL Client без шляху — шаблон подій (каталог не дає йому шляху);
 * решта — елемент. Невідоме — `null`, бейджа немає (краще без підпису, ніж із вигаданим).
 */
export function sourceEntityKind(entity: EntityLike): CatalogKind | null {
  if (entity.code.includes('|')) return 'Attribute';
  if (entity.transport === 'PiSqlClient' && (entity.entityPath === null || entity.entityPath.length === 0)) {
    return 'EventTemplate';
  }
  if (entity.transport === 'PiSqlClient' || entity.transport === 'PiWebApi') return 'Element';

  return null;
}

/**
 * Підпис сутності з власником (Q2 людини: «атрибут не має ходити сам»).
 *
 * ⛔ Колега людини 09.12: у вкладці Entities було «Name_En / 0001» — не видно, що `0001` — елемент, а `Name_En` —
 * його атрибут. Підпис з каталогу PI-FLOW-A вже несе ланцюг `шаблон › елемент › атрибут`; для сутностей, заведених
 * раніше (підпис = ім'я атрибута), ланцюг складається з коду `елемент|атрибут`.
 */
export function sourceEntityLabel(entity: EntityLike): string {
  const name = entity.displayName ?? '';
  if (name.includes('›')) return name;

  const separator = entity.code.lastIndexOf('|');
  if (separator > 0) return `${entity.code.slice(0, separator)} › ${entity.code.slice(separator + 1)}`;

  return name.length > 0 ? name : entity.code;
}
