import { t } from '@/shared/i18n';

/**
 * Human labels of template structure enum values (X-16, fourth UX round):
 * the column data type, the kind and row forming method, the kind and class of change in
 * version comparison, the kind and behaviour of the period access rule.
 *
 * ⛔ Before this the screens printed the enum value as is — `Decimal`, `Fixed`,
 * `Breaking`, `EditablePeriodOnly`: a word from the developer's code, the same for
 * any interface language.
 *
 * ⚠ The keys are literals in every branch, not a template with the value: this is how the
 * catalog guard (`EndpointCoverageTests`) sees them and requires a seed row — the same
 * choice as in `UsageKindLabel`.
 *
 * ⚠ An unknown value (a new enum member on the server before the client) —
 * the value itself, not empty: a person must see WHAT is there.
 */

/** Column / field data type (`CellDataType`). */
export function dataTypeLabel(value: string): string {
  switch (value) {
    case 'String':
      return t('enum.dataType.String');
    case 'Int':
      return t('enum.dataType.Int');
    case 'Decimal':
      return t('enum.dataType.Decimal');
    case 'Bool':
      return t('enum.dataType.Bool');
    case 'Date':
      return t('enum.dataType.Date');
    case 'Lookup':
      return t('enum.dataType.Lookup');
    case 'Unit':
      return t('enum.dataType.Unit');
    case 'Formula':
      return t('enum.dataType.Formula');
    case 'Calculated':
      return t('enum.dataType.Calculated');
    default:
      return value;
  }
}

/** The table row forming method (`TableRowMode`). */
export function rowModeLabel(value: string): string {
  switch (value) {
    case 'Fixed':
      return t('tableDef.rowModeFixed');
    case 'Dynamic':
      return t('tableDef.rowModeDynamic');
    case 'Mixed':
      return t('tableDef.rowModeMixed');
    default:
      return value;
  }
}

/** The table layout (`TableLayoutKind`). */
export function layoutKindLabel(value: string): string {
  switch (value) {
    case 'MonthsInColumns':
      return t('tableDef.layoutMonthsInColumns');
    case 'MonthsInRows':
      return t('tableDef.layoutMonthsInRows');
    case 'Static':
      return t('tableDef.layoutStatic');
    case 'PerPeriodInstance':
      return t('tableDef.layoutPerPeriodInstance');
    default:
      return value;
  }
}

/** Row kind (`RowKind`). */
export function rowKindLabel(value: string): string {
  switch (value) {
    case 'Group':
      return t('enum.rowKind.Group');
    case 'Item':
      return t('enum.rowKind.Item');
    case 'Balance':
      return t('enum.rowKind.Balance');
    case 'Note':
      return t('enum.rowKind.Note');
    case 'Header':
      return t('enum.rowKind.Header');
    default:
      return value;
  }
}

/** Change kind in version comparison (`TemplateChangeDto.kind`). */
export function diffKindLabel(value: string): string {
  switch (value) {
    case 'Added':
      return t('enum.diffKind.Added');
    case 'Removed':
      return t('enum.diffKind.Removed');
    case 'Modified':
      return t('enum.diffKind.Modified');
    case 'Presentation':
      return t('enum.diffKind.Presentation');
    default:
      return value;
  }
}

/**
 * A value in "Was / Becomes" of the version comparison (`TemplateChangeDto.oldValue` / `newValue`).
 *
 * The server sends words of the code for the data type, the required mark and the total (`DiffTemplateVersionsHandler`). An added or removed
 * element has its own code there: it is left alone, also when it is spelled like one of these words.
 */
export function diffValueLabel(kind: string, value: string): string {
  if (kind === 'Modified') {
    switch (value) {
      case 'optional':
        return t('version.diffOptional');
      case 'required':
        return t('columns.required');
      default:
        return dataTypeLabel(value);
    }
  }
  if (kind === 'Presentation') {
    switch (value) {
      case 'total shown':
        return t('columns.showTotal');
      case 'no total':
        return t('columns.noTotal');
      default:
        return value;
    }
  }
  return value;
}

/** Change risk class (`ChangeClass`). */
export function changeClassLabel(value: string): string {
  switch (value) {
    case 'Safe':
      return t('enum.changeClass.Safe');
    case 'Presentation':
      return t('enum.changeClass.Presentation');
    case 'Guarded':
      return t('enum.changeClass.Guarded');
    case 'Breaking':
      return t('enum.changeClass.Breaking');
    default:
      return value;
  }
}

/** Period access rule kind (`PeriodAccessRuleKind`). */
export function periodRuleKindLabel(value: string): string {
  switch (value) {
    case 'AlwaysReadOnly':
      return t('enum.periodRuleKind.AlwaysReadOnly');
    case 'HeaderRows':
      return t('enum.periodRuleKind.HeaderRows');
    case 'EditablePeriodOnly':
      return t('enum.periodRuleKind.EditablePeriodOnly');
    case 'RelativeWindow':
      return t('enum.periodRuleKind.RelativeWindow');
    case 'SourceWindow':
      return t('enum.periodRuleKind.SourceWindow');
    case 'Expression':
      return t('enum.periodRuleKind.Expression');
    default:
      return value;
  }
}

/** Behaviour outside the access window (`OutOfWindowBehavior`). */
export function outOfWindowLabel(value: string): string {
  switch (value) {
    case 'ReadOnly':
      return t('enum.outOfWindow.ReadOnly');
    case 'Warn':
      return t('enum.outOfWindow.Warn');
    case 'AllowWithConfirmation':
      return t('enum.outOfWindow.AllowWithConfirmation');
    case 'Hide':
      return t('enum.outOfWindow.Hide');
    default:
      return value;
  }
}
