import type { JSX, ReactNode } from 'react';
import { Group, NumberInput, Text } from '@mantine/core';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { PhaseKey, PhaseLegend, PolicyCalendar, paletteVariables, phaseText, type LaneSpec } from './PolicyCalendar';
import { draftOffsets, saveImpact, sameOffsets, type CalendarBasis, type Phase, type PolicyDraft } from './policyCalendarModel';
import type { PolicyOffsets } from './policyPreviewDates';

type Field = keyof PolicyDraft;

/**
 * Три поля зсувів: людський підпис і ключ кольору тієї фази смуги, яку поле зсуває. Підписи — літералами в `t()`
 * (сторож `EndpointCoverageTests`), тому перелік будується під час рендера.
 *
 * ✎ project-window (етап 2): поля «Year grace» більше немає — скільки діб після кінця року приймаються пізні правки,
 * тепер задає вікно проєкту (налаштування проєкту → «Project window»). Число політики лишається в чернетці й іде в `PUT`
 * незмінним: сервер його досі вимагає.
 */
function fields(): readonly { readonly field: Field; readonly label: string; readonly phase: Phase; readonly min?: number }[] {
  return [
    { field: 'openOffsetDays', label: t('periods.policyCalendar.input.open'), phase: 'onTime' },
    { field: 'graceOffsetDays', label: t('periods.policyCalendar.input.late'), phase: 'late', min: 0 },
    { field: 'hardCloseOffsetDays', label: t('periods.policyCalendar.input.locks'), phase: 'locked', min: 0 },
  ];
}

/**
 * ✎ policy-calendar: що станеться, якщо зберегти чернетку. Попередження ДО збереження — вимога власника: збереження одразу
 * перераховує стани місяців КОЖНОГО проєкту політики, а заблоковані місяці назад не відкриваються.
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
      {/* ✎ F13 e1 (09.11): заблоковані місяці лишаються заблокованими — назад веде лише Reopen на вкладці Periods. */}
      <Text size="xs" data-policy-preview-locked-stay="">
        {t('periods.policyPreview.lockedStay')}
      </Text>
    </section>
  );
}

/**
 * ✎ policy-calendar (12.12): редактор однієї політики — заголовок і легенда, три поля зсувів одним рядком, календар
 * доріжок і (для наявної політики зі зміненою чернеткою) попередження про наслідки збереження. Той самий редактор — і для
 * нової політики (поле коду — у `codeField`).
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
  /** Рядок під заголовком: «Used by …» або «показано на зразковому році». */
  readonly note?: ReactNode;
  readonly codeField?: ReactNode;
  readonly draft: PolicyDraft;
  /** Збережені зсуви; нова політика — `null` (попередження не показується: її ще ніхто не використовує). */
  readonly saved: PolicyOffsets | null;
  readonly onChange: (patch: Partial<PolicyDraft>) => void;
  readonly basis: CalendarBasis;
  readonly lanes: readonly LaneSpec[];
  readonly projectCode: string | undefined;
  /**
   * ✎ project-window: чи редагована політика — політика САМОГО проєкту. Якщо її вживає лише правило шаблону, стани
   * періодів проєкту збереження не рухає, і перелік «місяць: було → стане» не показується.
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
