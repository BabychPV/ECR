import { t } from '@/shared/i18n';
import type { ConvertLegacyMapsRequest, LegacyMapConversionRow } from './bindingApi';
import type { LegacyScopeKey } from './bindingQueries';

/**
 * ✎ D-603 крок 10: модель діалогу «Перевести на прив'язку» — запит за межами й текст відмови рядка.
 *
 * ⚠ Межі — рівно одне з трьох (сутність джерела, таблиця, версія шаблону): сервер інше відхиляє `422`.
 */
export type LegacyScope = LegacyScopeKey;

/** Запит пробного запуску (`fieldMapIds = null` — усі мапінги меж) або застосування до вибраних. */
export function legacyRequestOf(
  scope: LegacyScope,
  dryRun: boolean,
  fieldMapIds: readonly number[] | null,
): ConvertLegacyMapsRequest {
  return {
    sourceEntityId: 'sourceEntityId' in scope ? scope.sourceEntityId : null,
    tableDefId: 'tableDefId' in scope ? scope.tableDefId : null,
    templateVersionId: 'templateVersionId' in scope ? scope.templateVersionId : null,
    fieldMapIds: fieldMapIds === null ? null : [...fieldMapIds],
    dryRun,
  };
}

/** Мапінги, що проходять, крім тих, з яких людина зняла позначку. */
export function pickedIds(rows: readonly LegacyMapConversionRow[], excluded: ReadonlySet<number>): number[] {
  return rows.filter((r) => r.ok && !excluded.has(r.fieldMapId)).map((r) => r.fieldMapId);
}

/**
 * Текст відмови рядка з ключа каталогу й параметрів сервера; невідомий ключ — сам ключ (видно, що саме не перекладено).
 *
 * ⚠ Кожен ключ — літералом (сторож `EndpointCoverageTests` бачить лише літерали в `t(…)`).
 */
export function legacyRefusalText(row: LegacyMapConversionRow): string {
  const params: Record<string, string> = { ...(row.params ?? {}) };
  switch (row.messageKey) {
    case 'err.ECR-INT-0409.bindingTargetIsFormula':
      return t('err.ECR-INT-0409.bindingTargetIsFormula', params);
    case 'err.ECR-INT-0422.bindingNotMonthColumn':
      return t('err.ECR-INT-0422.bindingNotMonthColumn', params);
    case 'err.ECR-INT-0422.bindingTargetNotNumeric':
      return t('err.ECR-INT-0422.bindingTargetNotNumeric', params);
    case 'err.ECR-INT-0409.bindingRoutedTable':
      return t('err.ECR-INT-0409.bindingRoutedTable', params);
    case 'err.ECR-INT-0422.bindingRowNotFound':
      return t('err.ECR-INT-0422.bindingRowNotFound', params);
    case 'err.ECR-INT-0409.bindingCellTaken':
      return t('err.ECR-INT-0409.bindingCellTaken', params);
    case 'err.ECR-INT-0409.legacyMapTargetDeleted':
      return t('err.ECR-INT-0409.legacyMapTargetDeleted', params);
    case 'err.ECR-INT-0422.legacyAggregationUnsupported':
      return t('err.ECR-INT-0422.legacyAggregationUnsupported', params);
    case 'err.ECR-INT-0409.legacyMapCellShared':
      return t('err.ECR-INT-0409.legacyMapCellShared', params);
    case 'err.ECR-INT-0409.legacyMapVersionSplit':
      return t('err.ECR-INT-0409.legacyMapVersionSplit', params);
    case 'err.ECR-AUTH-0403.noProjectManageGrant':
      return t('err.ECR-AUTH-0403.noProjectManageGrant', params);
    case 'err.ECR-AUTH-0403.columnUsedInHiddenProjects':
      return t('err.ECR-AUTH-0403.columnUsedInHiddenProjects', params);
    default:
      return row.messageKey ?? row.errorCode ?? '';
  }
}
