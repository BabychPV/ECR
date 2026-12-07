import type { CellConflictDto } from '@/api/types';

// ✎ b51: модель конфлікту окремо від панелі — сама панель вантажиться ліниво (бюджет динамічного чанка RowLockDialog).
/** Конфлікт версії, який людина ще не розв'язала (`B-09`). */
export interface OpenConflict {
  /** Розбіжні комірки, як їх назвав сервер (`ECR-CELL-0409`). */
  readonly conflicts: readonly CellConflictDto[];

  /** Скільки розбіжностей сервер не вмістив у перелік (стеля — 100). */
  readonly more: number;
}

/**
 * Чи назвав сервер чинну версію рядка — тобто чи є куди писати «Keep mine».
 *
 * ⚠ Перевірка захищена, хоч у типі поле обов'язкове: конфлікт приходить у
 * розширенні `problem+json`, яке компілятор не бачить (`EcrApiError.conflicts`
 * — `unknown[]`), і старіший сервер чи обрізана відповідь без нього мали б
 * вимкнути кнопку, а не знести сітку.
 */
export function hasCurrentVersion(conflict: CellConflictDto): boolean {
  return typeof conflict.currentVersion === 'string' && conflict.currentVersion.length > 0;
}
