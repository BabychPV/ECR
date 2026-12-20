import { useMemo, type JSX } from 'react';
import { Alert, Button, Group, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { ExpressionEditor } from '@/features/expressions/ExpressionEditor';
import type { ExpressionPlacement } from '@/features/expressions/api';
import type { TemplateStructureDto } from '@/api/types';
import { type FormulaBlocker, type FormulaDraft, whyCannotSaveFormula } from './formula';

/**
 * The column or row formula form — the next vertical slice of template structure
 * authoring (`W5.3`), modelled on `SheetEditor.tsx` (W5.0).
 *
 * ⛔ The expression editor is not a new input field but the already existing `ExpressionEditor`
 * (`ФВ-9.15a`, `D-113`): the same component that methodology formulas already use
 * (`MethodologyVersionsPage`). Monaco, hints from the function
 * catalog and the `POST /expressions/validate` check while typing are here
 * identical — and must be identical: the rule "what a correct
 * formula looks like" is one for the whole system, not separate for every place where a formula
 * can be written.
 *
 * ⚠ The dialect is NOT chosen here — unlike the methodology
 * (`MethodologyVersionsPage`, where the dialect is also fixed, just another one).
 * A COLUMN OR ROW formula of a table refers to cells (`[Jan]`), while the
 * `Methodology` dialect does not allow cell references at all (`02b` §3.4,
 * `allowsCellRefs`) — the choice here is always one, and a switch would only let a person
 * choose a value that fails the check anyway.
 */
export function FormulaEditor({
  draft,
  templateVersionId,
  structure,
  disabled,
  saving,
  onChange,
  onSubmit,
  onCancel,
}: {
  draft: FormulaDraft;
  templateVersionId: number;
  /** The version structure — for column and row hints after `[`. */
  structure?: TemplateStructureDto | undefined;
  disabled: boolean;
  saving: boolean;
  onChange: (next: FormulaDraft) => void;
  onSubmit: () => void;
  onCancel: () => void;
}): JSX.Element {
  const blocker = whyCannotSaveFormula(draft);

  // ⛔ The placement is memoized — the same as in the two other callers
  // (`ExpressionsPage.tsx`, `MethodologyVersionsPage.tsx`), and for the same
  // reason named in `ExpressionEditor.tsx` itself: BOTH its asynchronous
  // effects — the language composition (`GET /expressions/metadata`) and the check on input
  // (`POST /expressions/validate`) — keep `placement` in the dependency
  // list, i.e. compare BY REFERENCE. An object literal in the component body is
  // a new reference on EVERY re-render, and a re-render here is given not only by typing the formula:
  // any neighbouring form field that lifts the parent state
  // restarts both effects and sends two extra requests on every key
  // press. The `ValidateDelay` delay does not save from it — it is counted
  // anew, and does not absorb the repeat.
  //
  // ⚠ The dependencies are SCALARS from the draft, not `draft` itself: the draft too
  // is recreated on every expression text change (`onChange` returns
  // `{ ...draft, expression }`), and a dependency on it would bring back exactly the
  // same defect, just with an extra `useMemo` around it.
  const { tableDefId, scope, target } = draft;
  const placement = useMemo<ExpressionPlacement>(
    () => ({
      templateVersionId,
      tableDefId,
      ...(scope === 'Column' ? { columnDefId: Number(target) } : { rowKey: target }),
    }),
    [templateVersionId, tableDefId, scope, target],
  );

  return (
    <Stack gap="sm">
      <Text size="sm" c="dimmed">
        {draft.scope === 'Column' ? t('formulas.targetColumn') : t('formulas.targetRow')}
      </Text>

      <ExpressionEditor
        value={draft.expression}
        onChange={(expression) => onChange({ ...draft, expression })}
        dialect="Template"
        placement={placement}
        structure={structure}
        ariaLabel={t('formulas.expression')}
        height="140px"
      />

      {blocker !== null && <Alert color="statusWarning">{blockerLabel(blocker)}</Alert>}

      <Group>
        <Button variant="default" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
        <Button disabled={disabled || blocker !== null} loading={saving} onClick={onSubmit}>
          {t('formulas.save')}
        </Button>
      </Group>
    </Stack>
  );
}

/** The label of the reason why saving is not possible yet. */
function blockerLabel(blocker: FormulaBlocker): string {
  switch (blocker) {
    case 'Expression':
      return t('formulas.errExpression');
    default:
      return blocker;
  }
}
