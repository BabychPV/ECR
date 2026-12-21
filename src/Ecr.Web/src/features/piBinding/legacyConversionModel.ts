import { t } from '@/shared/i18n';
import type { ConvertLegacyMapsRequest, LegacyMapConversionRow } from './bindingApi';
import type { LegacyScopeKey } from './bindingQueries';

/**
 * ✎ D-603 step 10: model of the «Convert to binding» dialog — the request by bounds and the row refusal text.
 *
 * ⚠ Bounds — exactly one of three (source entity, table, template version): the server rejects anything else with `422`.
 */
export type LegacyScope = LegacyScopeKey;

/** Dry-run request (`fieldMapIds = null` — all mappings of the bounds) or applying to the chosen ones. */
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

/** Mappings that pass, except those the person unchecked. */
export function pickedIds(rows: readonly LegacyMapConversionRow[], excluded: ReadonlySet<number>): number[] {
  return rows.filter((r) => r.ok && !excluded.has(r.fieldMapId)).map((r) => r.fieldMapId);
}

/**
 * Row refusal text from a catalog key and server parameters; an unknown key — the key itself (it shows what exactly is untranslated).
 *
 * ⚠ Each key is a literal (the guard `EndpointCoverageTests` sees only literals in `t(…)`).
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
