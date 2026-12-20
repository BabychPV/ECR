import type { JSX, ReactNode } from 'react';
import { Group, NumberInput, Text } from '@mantine/core';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { PhaseKey, PhaseLegend, PolicyCalendar, paletteVariables, phaseText, type LaneSpec } from './PolicyCalendar';
import { draftOffsets, saveImpact, sameOffsets, type CalendarBasis, type Phase, type PolicyDraft } from './policyCalendarModel';
import type { PolicyOffsets } from './policyPreviewDates';

type Field = keyof PolicyDraft;

/**
 * Three offset fields: a human label and the colour key of the band phase that the field shifts. Labels are literals in `t()`
 * (guard `EndpointCoverageTests`), so the list is built during render.
 *
 * ✎ project-window (stage 2): the "Year grace" field is gone — how many days after the year end late edits are accepted
 * is now set by the project window (project settings → "Project window"). The policy number stays in the draft and goes into `PUT`
 * unchanged: the server still requires it.
 */
function fields(): readonly { readonly field: Field; readonly label: string; readonly phase: Phase; readonly min?: number }[] {
  return [
    { field: 'openOffsetDays', label: t('periods.policyCalendar.input.open'), phase: 'onTime' },
    { field: 'graceOffsetDays', label: t('periods.policyCalendar.input.late'), phase: 'late', min: 0 },
    { field: 'hardCloseOffsetDays', label: t('periods.policyCalendar.input.locks'), phase: 'locked', min: 0 },
  ];
}

/**
 * ✎ policy-calendar: what will happen if the draft is saved. The warning BEFORE saving is an owner requirement: saving immediately
 * recalculates the month states of EVERY project of the policy, and locked months are not reopened.
 */
function SaveImpact({
  basis,
  offsets,
  projectCode,
}: {
  readonly basis: CalendarBasis;
  readonly offsets: PolicyOffsets;
  readonly projectCode: string | undefined;
}): JSX.Element {
  const rows = saveImpact(basis, offsets);
  const ofProject = basis.source === 'project' && projectCode !== undefined;
  let projectLine: ReactNode = null;

  if (ofProject && !basis.rederives) {
    projectLine = <Text size="xs">{t('periods.policyCalendar.impact.inactive', { project: projectCode })}</Text>;
  } else if (ofProject && rows.length === 0) {
    projectLine = (
      <Text size="xs" c="dimmed" data-policy-impact-none="">
        {t('periods.policyCalendar.impact.none', { project: projectCode })}
      </Text>
    );
  } else if (ofProject) {
    projectLine = (
      <ul className="ecr-polcal-impact" data-policy-impact-rows="">
        {rows.map((row) => (
          <li key={row.periodKey} data-policy-impact-period={row.periodKey}>
            {t('periods.policyCalendar.impact.row', {
              period: formatPeriodKey(row.periodKey, basis.kind),
              from: phaseText(row.from),
              to: phaseText(row.to),
            })}
          </li>
        ))}
      </ul>
    );
  }

  return (
    <section aria-labelledby="policy-impact-title" data-policy-impact="">
      <Text size="sm" fw={600} c="statusWarning" id="policy-impact-title">
        {t('periods.policyCalendar.impact.title')}
      </Text>
      {projectLine}
      <Text size="xs">{t('periods.policyCalendar.impact.others')}</Text>
      {/* ✎ F13 e1 (09.11): locked months stay locked — going back is only via Reopen on the Periods tab. */}
      <Text size="xs" data-policy-preview-locked-stay="">
        {t('periods.policyPreview.lockedStay')}
      </Text>
    </section>
  );
}

/**
 * ✎ policy-calendar (12.12): editor of one policy — heading and legend, three offset fields in one row, the lane
 * calendar and (for an existing policy with a changed draft) a warning about the consequences of saving. The same editor serves a
 * new policy (the code field is in `codeField`).
 */
export function PolicyEditor({
  heading,
  note,
  codeField,
  draft,
  saved,
  onChange,
  basis,
  lanes,
  projectCode,
  impactsProject = true,
  footer,
}: {
  readonly heading: string;
  /** Line under the heading: "Used by …" or "shown on a sample year". */
  readonly note?: ReactNode;
  readonly codeField?: ReactNode;
  readonly draft: PolicyDraft;
  /** Stored offsets; a new policy — `null` (no warning is shown: nobody uses it yet). */
  readonly saved: PolicyOffsets | null;
  readonly onChange: (patch: Partial<PolicyDraft>) => void;
  readonly basis: CalendarBasis;
  readonly lanes: readonly LaneSpec[];
  readonly projectCode: string | undefined;
  /**
   * ✎ project-window: whether the edited policy is the project's OWN policy. If it is used only by a template rule, saving does not move
   * the project's period states, and the "month: was → will be" list is not shown.
   */
  readonly impactsProject?: boolean;
  readonly footer: ReactNode;
}): JSX.Element {
  const offsets = draftOffsets(draft);
  const dirty = saved !== null && !sameOffsets(offsets, saved);

  return (
    <div className="ecr-polcal" style={paletteVariables()} data-policy-editor={saved === null ? 'new' : 'existing'}>
      <Group justify="space-between" align="flex-start" gap="xs">
        <div>
          <Text size="sm" fw={600} data-policy-editor-heading="">
            {heading}
          </Text>
          {note}
        </div>
        <PhaseLegend />
      </Group>

      {codeField}

      <div className="ecr-polcal-inputs">
        {fields().map(({ field, label, phase, min }) => (
          <NumberInput
            key={field}
            size="xs"
            {...(min === undefined ? {} : { min })}
            label={
              <Group gap="xs" wrap="nowrap" component="span">
                <PhaseKey phase={phase} />
                <span>{label}</span>
              </Group>
            }
            value={draft[field] ?? ''}
            onChange={(value) => onChange({ [field]: typeof value === 'number' ? value : null })}
          />
        ))}
      </div>

      {offsets.graceOffsetDays > offsets.hardCloseOffsetDays && (
        <Text size="xs" c="statusWarning" data-policy-preview-invalid="">
          {t('periods.policyPreview.orderInvalid')}
        </Text>
      )}

      <PolicyCalendar basis={basis} offsets={offsets} lanes={lanes} />

      <Group className="ecr-polcal-footer" justify="space-between" align="flex-end" wrap="nowrap" gap="md">
        <div>{dirty && <SaveImpact basis={basis} offsets={offsets} projectCode={impactsProject ? projectCode : undefined} />}</div>
        {footer}
      </Group>
    </div>
  );
}
