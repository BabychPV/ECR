import { useMemo, type JSX } from 'react';
import { Alert, Button, Group, Input, NumberInput, Select, Stack, Switch, TextInput } from '@mantine/core';
import type { TemplateStructureDto, ValidationSeverity } from '@/api/types';
import { ExpressionEditor } from '@/features/expressions/ExpressionEditor';
import type { ExpressionPlacement } from '@/features/expressions/api';
import { t } from '@/shared/i18n';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import {
  ValidationScopes,
  whyCannotSaveValidationRule,
  type ValidationRuleBlocker,
  type ValidationRuleDraft,
} from './validationRule';

/**
 * Форма правила валідації таблиці (W5.4, продовження `ФВ-2.1` на
 * `ValidationRule`) — modelled on `SheetEditor`.
 *
 * ⚠ The form decides nothing about the version state. Whether editing is allowed is told by the server
 * (`isEditable` in the version structure), and rejected by the domain (`ECR-TMPL-0409`); here is
 * only `disabled`.
 */
export function ValidationRuleEditor({
  draft,
  templateVersionId,
  tableDefId,
  structure,
  disabled,
  saving,
  onChange,
  onSubmit,
  onCancel,
}: {
  draft: ValidationRuleDraft;
  /** The version and the rule table — the context of the expression check and hints. */
  templateVersionId: number;
  tableDefId: number;
  structure?: TemplateStructureDto | undefined;
  disabled: boolean;
  saving: boolean;
  onChange: (next: ValidationRuleDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
}): JSX.Element {
  const blocker = whyCannotSaveValidationRule(draft);

  // ⚠ Memoized: the editor re-requests the language composition and the check on every placement
  // change BY REFERENCE (`FormulaEditor.placementIdentity.test.tsx`).
  const { columnDefId } = draft;
  const placement = useMemo<ExpressionPlacement>(
    () => ({
      templateVersionId,
      tableDefId,
      isRule: true,
      ...(columnDefId === null ? {} : { columnDefId }),
    }),
    [templateVersionId, tableDefId, columnDefId],
  );

  const severities: readonly ValidationSeverity[] = ['Info', 'Warning', 'Error'];

  return (
    <Stack gap="sm">
      <TextInput
        label={t('validationRules.code')}
        description={t('validationRules.codeHint')}
        value={draft.code}
        disabled={disabled || !draft.isNew}
        onChange={(event) => onChange({ ...draft, code: event.currentTarget.value })}
      />

      {/* ✎ B-09 (P-1206-FULL-UI-PASS): Mantine `Select` instead of the native `<select>` — like the other designer fields. */}
      <Select
        allowDeselect={false}
        label={t('validationRules.severity')}
        description={t('validationRules.severityHint')}
        data={severities}
        disabled={disabled}
        value={draft.severity}
        onChange={(value) => {
          if (value !== null) onChange({ ...draft, severity: value as ValidationSeverity });
        }}
      />

      <Select
        allowDeselect={false}
        label={t('validationRules.scope')}
        description={t('validationRules.scopeHint')}
        data={ValidationScopes.map((scope) => ({ value: String(scope.value), label: scope.label }))}
        disabled={disabled}
        value={String(draft.scope)}
        onChange={(value) => {
          if (value !== null) onChange({ ...draft, scope: Number(value) });
        }}
      />

      <NumberInput
        label={t('validationRules.columnDefId')}
        description={t('validationRules.columnDefIdHint')}
        disabled={disabled}
        value={draft.columnDefId ?? ''}
        onChange={(value) =>
          onChange({ ...draft, columnDefId: typeof value === 'number' ? value : null })
        }
      />

      {/*
        ⛔ Той самий редактор виразів, що й у формул (`ФВ-9.15a`), а не голе
        a text field: the rule predicate is written in the same template language, and
        without the editor it had neither column hints after `[` nor
        error underlining before saving.

        ⚠ `labelElement="div"`: the Monaco field is not a labelled form element,
        its accessible name is the editor's own `ariaLabel`.
      */}
      <Input.Wrapper
        label={t('validationRules.expression')}
        description={t('validationRules.expressionHint')}
        labelElement="div"
      >
        <ExpressionEditor
          value={draft.expression}
          onChange={(expression) => onChange({ ...draft, expression })}
          dialect="Template"
          placement={placement}
          structure={structure}
          readOnly={disabled}
          ariaLabel={t('validationRules.expression')}
          height="80px"
        />
      </Input.Wrapper>

      <LocalizedInput
        label={t('validationRules.message')}
        description={t('validationRules.messageHint')}
        value={draft.messageL10n}
        onChange={(messageL10n) => onChange({ ...draft, messageL10n })}
      />

      <Switch
        label={t('validationRules.isActive')}
        description={t('validationRules.isActiveHint')}
        disabled={disabled}
        checked={draft.isActive}
        onChange={(event) => onChange({ ...draft, isActive: event.currentTarget.checked })}
      />

      {blocker !== null && <Alert color="statusWarning">{blockerLabel(blocker)}</Alert>}

      <Group>
        <Button variant="default" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        <Button disabled={disabled || blocker !== null} loading={saving} onClick={onSubmit}>
          {t('validationRules.save')}
        </Button>
      </Group>
    </Stack>
  );
}

/** The label of the reason why saving is not possible yet. */
function blockerLabel(blocker: ValidationRuleBlocker): string {
  switch (blocker) {
    case 'CodeEmpty':
      return t('validationRules.errCode');
    case 'CodeInvalid':
      return t('validationRules.errCodeInvalid');
    case 'Expression':
      return t('validationRules.errExpression');
    case 'Message':
      return t('validationRules.errMessage');
    default:
      return blocker;
  }
}
