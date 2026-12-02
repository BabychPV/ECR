import { useEffect, useRef, useState, type JSX } from 'react';
import { Alert, Anchor, Button, FileInput, Group, List, Modal, Stack, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focus';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { templatesListQuery } from './templateQueries';
import {
  acceptKey,
  acceptOf,
  choicesOf,
  importBlockReasons,
  parseFailureText,
  parsePackageText,
  type DependencyChoice,
  type ImportAccept,
  type ImportBlockReason,
  type ImportPackage,
} from './templateImportModel';
import { PublishBlockersView, TemplateImportReportView } from './TemplateImportReportView';
import { planTemplateImport, type TemplateImportReport } from './templatePackageApi';

/** Звіт, отриманий для певного набору згод. */
interface PlanState {
  readonly key: string;
  readonly report: TemplateImportReport;
}

type Phase = 'pick' | 'review' | 'done';

/**
 * Звіт з відмови `409` (план змінився) чи `422` (блокери): сервер кладе свіжий звіт у розширення відповіді.
 *
 * ⚠ Форма не перевіряється глибоко: це відповідь нашого ж сервера, а відсутній чи зламаний звіт просто лишає людині
 * текст відмови без нового звіту.
 */
export function reportOfProblem(error: unknown): TemplateImportReport | null {
  if (!(error instanceof EcrApiError)) return null;

  const report = error.problem.extensions2?.['report'];

  return typeof report === 'object' && report !== null && 'planHash' in report ? (report as TemplateImportReport) : null;
}

/** Чи це відмова «план імпорту застарів» (`409 ECR-TMPL-0409`). */
export function isPlanStale(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 409 && error.problem.errorCode === 'ECR-TMPL-0409';
}

function blockReasonText(reason: ImportBlockReason): string {
  switch (reason.kind) {
    case 'checking':
      return t('templatePackage.reasonChecking');
    case 'unmet':
      return t('templatePackage.reasonUnmet', { count: reason.unmet.length });
    case 'blockers':
      return t('templatePackage.reasonBlockers', { count: reason.count });
    case 'unchanged':
      return t('templatePackage.reasonUnchanged');
    case 'missingPermissions':
      return t('templatePackage.reasonMissingPermissions', { permissions: reason.permissions.join(', ') });
  }
}

/**
 * «Імпортувати шаблон» (`Template.Import`): файл → сухий прогін → звіт із вибором залежностей → запис чернетки.
 *
 * ⛔ Нічого не відмічено наперед. Кожна зміна вибору знову проганяє сухий прогін із ПОТОЧНИМИ згодами, тож звіт і `planHash`
 * завжди стосуються того, що бачить людина; «Імпортувати» вмикається лише для звіту поточного вибору без блокерів.
 *
 * ⚠ `409` (план змінився між кроками) — не помилка для людини: показується свіжий звіт і просимо підтвердити ще раз.
 *
 * ⚠ Вміст файлу нікуди не надсилається, крім самого запиту імпорту; усі рядки пакета виводяться текстом.
 */
export function TemplateImportDialog({ onClose }: { readonly onClose: () => void }): JSX.Element {
  useReturnFocusOnUnmount();
  const queryClient = useQueryClient();

  const [phase, setPhase] = useState<Phase>('pick');
  const [fileError, setFileError] = useState<string | null>(null);
  const [pkg, setPkg] = useState<ImportPackage | null>(null);
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [plan, setPlan] = useState<PlanState | null>(null);
  const [choices, setChoices] = useState<readonly DependencyChoice[]>([]);
  const [reconfirm, setReconfirm] = useState(false);
  const [planStaleNotice, setPlanStaleNotice] = useState(false);
  const [created, setCreated] = useState<{ report: TemplateImportReport; href: string | null } | null>(null);

  // Лічильник запитів: відповідь на застарілий вибір ігнорується (людина встигла клацнути ще раз).
  const seq = useRef(0);
  const headingRef = useRef<HTMLHeadingElement>(null);

  const currentAccept: ImportAccept = acceptOf(choices, selected);
  const currentKey = acceptKey(currentAccept);

  const planRun = useMutation({
    meta: { handled: true },
    mutationFn: (args: { readonly package: ImportPackage; readonly accept: ImportAccept; readonly seq: number }) =>
      planTemplateImport({ package: args.package, accept: args.accept, planHash: null }, true).then((report) => ({
        report,
        key: acceptKey(args.accept),
        seq: args.seq,
      })),
    onSuccess: (done) => {
      if (done.seq !== seq.current) return;
      setPlan({ key: done.key, report: done.report });
      setChoices(choicesOf(done.report));
      setPhase('review');
    },
  });

  const apply = useMutation({
    meta: { handled: true },
    mutationFn: (args: { readonly package: ImportPackage; readonly accept: ImportAccept; readonly planHash: string }) =>
      planTemplateImport({ package: args.package, accept: args.accept, planHash: args.planHash }, false),
    onSuccess: async (report) => {
      if (report.outcome === 'created') {
        await queryClient.invalidateQueries({ queryKey: queryKeys.templates.all() });
        showDone(t('templatePackage.created', { version: report.template.version }));
      }

      let href: string | null = null;
      if (report.templateVersionId !== undefined && report.templateVersionId !== null) {
        try {
          const templates = await queryClient.fetchQuery({ ...templatesListQuery, staleTime: 0 });
          const found = templates.items.find((item) => item.code === report.template.code);
          if (found !== undefined) {
            href = `/admin/templates/${String(found.id)}/versions/${String(report.templateVersionId)}`;
          }
        } catch {
          href = null; // ⚠ Посилання — зручність: без переліку шаблонів людина знайде чернетку на картці шаблону.
        }
      }

      setCreated({ report, href });
      setPhase('done');
    },
    onError: (error) => {
      // ⛔ 409: план змінився — нічого не записано. Свіжий звіт (для ЦИХ САМИХ згод) і прохання підтвердити ще раз.
      const fresh = reportOfProblem(error);
      if (fresh !== null && (isPlanStale(error) || (error instanceof EcrApiError && error.problem.status === 422))) {
        setPlan({ key: currentKey, report: fresh });
        setChoices(choicesOf(fresh));
        if (isPlanStale(error)) {
          setReconfirm(true);
          setPlanStaleNotice(true);
        }
      }
    },
  });

  // Фокус — на заголовок кроку: читалка оголошує, де людина опинилась (діалог змінює вміст на місці).
  // ⚠ Крім першого кроку: там фокус бере поле файлу (`data-autofocus`).
  useEffect(() => {
    if (phase !== 'pick') headingRef.current?.focus();
  }, [phase]);

  const runPlan = (nextPackage: ImportPackage, nextSelected: ReadonlySet<string>, nextChoices: readonly DependencyChoice[]): void => {
    seq.current += 1;
    setReconfirm(false);
    setPlanStaleNotice(false);
    apply.reset();
    planRun.mutate({ package: nextPackage, accept: acceptOf(nextChoices, nextSelected), seq: seq.current });
  };

  const pickFile = async (file: File | null): Promise<void> => {
    setFileError(null);
    setPkg(null);
    planRun.reset();
    if (file === null) return;

    const parsed = parsePackageText(await file.text(), file.size);
    if (!parsed.ok) {
      setFileError(parseFailureText(parsed.reason));
      return;
    }

    // Новий файл — нова розмова: жодних згод з попереднього.
    const none: ReadonlySet<string> = new Set();
    setPkg(parsed.package);
    setSelected(none);
    setChoices([]);
    setPlan(null);
    runPlan(parsed.package, none, []);
  };

  const toggle = (choice: DependencyChoice): void => {
    if (pkg === null) return;
    const next = new Set(selected);
    if (next.has(choice.key)) next.delete(choice.key);
    else next.add(choice.key);
    setSelected(next);
    runPlan(pkg, next, choices);
  };

  const report = plan?.report ?? null;
  // ФВ-14.26: спінер лише для дії довшої за поріг; подвійний клац стримує `canImport`.
  const applyLoading = usePendingLoading(apply.isPending);
  const reasons = importBlockReasons({
    report,
    reportKey: plan?.key ?? null,
    currentKey,
    pending: planRun.isPending,
    choices,
    selected,
  });
  const unmet = reasons.flatMap((reason) => (reason.kind === 'unmet' ? reason.unmet : []));
  const canImport = reasons.length === 0 && !apply.isPending && pkg !== null && report !== null;

  const doImport = (): void => {
    // ⛔ B149: діалог живе ще ~200 мс після закриття, а подвійний клац не має писати двічі.
    if (!canImport || report === null || pkg === null) return;
    apply.mutate({ package: pkg, accept: currentAccept, planHash: report.planHash });
  };

  const statusLine = planRun.isPending
    ? t('templatePackage.checking')
    : report === null
      ? ''
      : t('templatePackage.planReady', { blockers: report.blockers.length, warnings: report.warnings.length });

  return (
    <Modal
      opened
      onClose={onClose}
      title={t('templatePackage.importTitle')}
      size="xl"
      closeOnClickOutside={!apply.isPending}
      closeOnEscape={!apply.isPending}
      data-tpl-import-dialog=""
    >
      <Stack gap="md">
        <Text
          component="h2"
          size="md"
          fw={600}
          tabIndex={-1}
          ref={headingRef}
          style={{ outline: 'none' }}
          data-tpl-step={phase}
        >
          {phase === 'pick'
            ? t('templatePackage.stepPick')
            : phase === 'review'
              ? t('templatePackage.stepReview')
              : t('templatePackage.stepDone')}
        </Text>

        {/* Оголошення стану (читалка): перевірка плану, готовий звіт. */}
        <div role="status" aria-live="polite" data-tpl-status="">
          {phase !== 'done' && <Text size="xs" c="dimmed">{statusLine}</Text>}
        </div>

        {phase !== 'done' && (
          <FileInput
            label={t('templatePackage.fileLabel')}
            description={t('templatePackage.fileHint')}
            placeholder={t('templatePackage.filePlaceholder')}
            accept=".json,application/json"
            clearable
            clearButtonProps={{ 'aria-label': t('templatePackage.fileClear') }}
            onChange={(file) => void pickFile(file)}
            error={fileError}
            disabled={apply.isPending}
            data-autofocus
            data-tpl-file=""
          />
        )}

        {planRun.error !== null && <ErrorAlert error={planRun.error} />}

        {phase === 'review' && report !== null && (
          <>
            {report.outcome === 'unchanged' && (
              <Alert color="brand" variant="light" data-tpl-unchanged="">
                {t('templatePackage.unchangedPlan')}
              </Alert>
            )}

            {planStaleNotice && (
              <Alert color="statusWarning" variant="light" title={t('templatePackage.staleTitle')} role="alert" data-tpl-stale="">
                {t('templatePackage.staleText')}
              </Alert>
            )}

            <TemplateImportReportView
              report={report}
              choices={choices}
              selected={selected}
              unmet={unmet}
              busy={planRun.isPending || apply.isPending}
              onToggle={toggle}
            />

            {apply.error !== null && !isPlanStale(apply.error) && <ErrorAlert error={apply.error} />}

            {reasons.length > 0 && (
              <List size="sm" spacing="xs" aria-label={t('templatePackage.whyDisabled')} data-tpl-why-disabled="">
                {reasons.map((reason) => (
                  <List.Item key={reason.kind}>{blockReasonText(reason)}</List.Item>
                ))}
              </List>
            )}

            <Group justify="flex-end">
              <Button variant="default" onClick={onClose} disabled={apply.isPending}>
                {t('common.cancel')}
              </Button>
              <Button
                disabled={!canImport}
                loading={applyLoading}
                onClick={doImport}
                aria-describedby={undefined}
                data-tpl-import=""
              >
                {reconfirm ? t('templatePackage.importConfirmAgain') : t('templatePackage.importAction')}
              </Button>
            </Group>
          </>
        )}

        {phase === 'done' && created !== null && (
          <Stack gap="sm" data-tpl-done={created.report.outcome}>
            {created.report.outcome === 'created' ? (
              <Alert color="statusSuccess" variant="light" title={t('templatePackage.doneCreatedTitle')}>
                <Stack gap="xs">
                  <Text size="sm">{t('templatePackage.doneCreated', { code: created.report.template.code, version: created.report.template.version })}</Text>
                  {created.href !== null && (
                    <Anchor component={Link} to={created.href} onClick={onClose} data-tpl-open-draft="">
                      {t('templatePackage.openDraft')}
                    </Anchor>
                  )}
                </Stack>
              </Alert>
            ) : (
              <Alert color="brand" variant="light" title={t('templatePackage.doneUnchangedTitle')}>
                {t('templatePackage.doneUnchanged')}
              </Alert>
            )}

            <PublishBlockersView report={created.report} />

            <Group justify="flex-end">
              <Button onClick={onClose} data-tpl-close="">
                {t('common.close')}
              </Button>
            </Group>
          </Stack>
        )}
      </Stack>
    </Modal>
  );
}
