import type { JSX } from 'react';
import { Code } from '@mantine/core';
import { t } from '@/shared/i18n';

/**
 * Human-readable field name in `MethodologyDiffItemDto.changedFields` (`BE-25`).
 *
 * ⚠ The list is exactly `MethodologyDiffFields.All` on the server
 * (`Ecr.Application/Calculations/MethodologyDiffFields.cs`). That every field has
 * a branch here and a row in the seed is guarded by `MethodologyDiffFieldCatalogTests`:
 * a new field on the server without a name — red with its name.
 *
 * ⚠ The keys are literals in each branch, not a template from `field`: this way the catalogue
 * guard (`EndpointCoverageTests`) sees them and demands a seed row.
 *
 * ⛔ An unknown value (a new field on the server ahead of the client) — the raw value
 * in `Code`, not blank and not an invented name: a person must see WHAT exactly
 * changed, even if there is no name yet.
 */
export function DiffFieldLabel({ field }: { field: string }): JSX.Element {
  switch (field) {
    case 'expression':
      return <>{t('methodologyDiffField.expression')}</>;
    case 'resultType':
      return <>{t('methodologyDiffField.resultType')}</>;
    case 'outputUnitId':
      return <>{t('methodologyDiffField.outputUnitId')}</>;
    case 'argumentsCsv':
      return <>{t('methodologyDiffField.argumentsCsv')}</>;
    case 'scope':
      return <>{t('methodologyDiffField.scope')}</>;
    case 'kind':
      return <>{t('methodologyDiffField.kind')}</>;
    case 'value':
      return <>{t('methodologyDiffField.value')}</>;
    case 'textValue':
      return <>{t('methodologyDiffField.textValue')}</>;
    case 'unitId':
      return <>{t('methodologyDiffField.unitId')}</>;
    case 'validTo':
      return <>{t('methodologyDiffField.validTo')}</>;
    case 'source':
      return <>{t('methodologyDiffField.source')}</>;
    case 'inputJson':
      return <>{t('methodologyDiffField.inputJson')}</>;
    case 'expectedJson':
      return <>{t('methodologyDiffField.expectedJson')}</>;
    case 'tolerance':
      return <>{t('methodologyDiffField.tolerance')}</>;
    case 'scriptText':
      return <>{t('methodologyDiffField.scriptText')}</>;
    default:
      return <Code>{field}</Code>;
  }
}
