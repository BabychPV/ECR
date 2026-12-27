import { language, t } from '@/shared/i18n';
import type { PermitPreviewWarning } from '../api/bindingsTypes';
import type { NoPermitReason, WarningKind } from './bindingModel';

/*
 * Texts of causes and warnings. Catalog keys are LITERALS in `t('…')`: the guard `EndpointCoverageTests` does not
 * accept `t(variable)` (see `DynamicKeySites`), so the "case → key" mapping lives here, not in the model.
 */

export function reasonText(kind: NoPermitReason): string {
  switch (kind) {
    case 'noFacility':
      return t('permits.sheetBinding.preview.noFacility');
    case 'noPermit':
      return t('permits.sheetBinding.preview.noPermit');
    case 'headerEmpty':
      return t('permits.sheetBinding.preview.headerEmpty');
    case 'headerUnknown':
      return t('permits.sheetBinding.preview.headerUnknown');
    case 'other':
      return t('permits.sheetBinding.preview.noneOther');
  }
}

export function warningText(kind: WarningKind, args?: PermitPreviewWarning['args']): string {
  switch (kind) {
    case 'inactive':
      return t('permits.sheetBinding.warning.inactive');
    case 'formulasMode':
      return t('permits.sheetBinding.warning.formulasMode');
    case 'notRowsBinding':
      return t('permits.sheetBinding.warning.notRowsBinding');
    case 'documentOtherVersion':
      return t('permits.sheetBinding.warning.documentOtherVersion');
    case 'tableUnavailable':
      return t('permits.sheetBinding.warning.tableUnavailable');
    case 'fieldUnreadable':
      return t('permits.sheetBinding.warning.fieldUnreadable');
    case 'notValidAtPeriodEnd':
      return t('permits.sheetBinding.warning.notValidAtPeriodEnd');
    case 'rowCountUnknown':
      return t('permits.sheetBinding.warning.rowCountUnknown');
    case 'rowsClamped':
      return t('permits.sheetBinding.warning.rowsClamped');
    case 'planFailed':
      return t('permits.sheetBinding.warning.planFailed');
    case 'valueSkipped':
      return t('permits.sheetBinding.warning.valueSkipped');
    case 'rowDeleted':
      return t('permits.sheetBinding.warning.rowDeleted');
    case 'cellNotFromPermit':
      return t('permits.sheetBinding.warning.cellNotFromPermit');
    case 'approvedMonths':
      return args?.count === undefined || args.months === undefined
        ? t('permits.sheetBinding.warning.approvedMonths')
        : t('permits.sheetBinding.warning.approvedMonthsNamed', {
            count: args.count,
            // The server writes the sheets by their names in every language they have: `months` is English, `months@ru` and so on.
            months: args[`months@${language()}`] ?? args.months,
          });
    case 'firstMonthHeld':
      return t('permits.sheetBinding.warning.firstMonthHeld', { count: args?.count ?? '', month: args?.month ?? '' });
    case 'sheetLocked':
      return t('permits.sheetBinding.warning.sheetLocked');
    case 'periodUnknown':
      return t('permits.sheetBinding.warning.periodUnknown');
    case 'periodClosed':
      return t('permits.sheetBinding.warning.periodClosed');
    case 'other':
      return t('permits.sheetBinding.warning.other');
  }
}