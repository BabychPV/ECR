import { lazy, Suspense, type JSX } from 'react';
import { Anchor, Button, Group, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { localized, type LocalizedText } from '@/shared/i18n/localized';
import { useRestartJob } from './api';

/*
 * Поля фонової задачі, що прийшли з `BE-08`: спроба, причина провалу,
 * кореляція, документ, автор. Один модуль на картку задачі й перелік — дві
 * копії правила «коли показувати спробу» розійшлися б при першій правці.
 */

// ⚠ Лінивий імпорт — з тієї ж причини, що й в `AsyncBoundary`: `CopyButton`
// потрібен лише провалам, і статичний імпорт додав би його кожному рендеру.
const CorrelationCopy = lazy(() => import('@/shared/ui/CorrelationCopy'));

/**
 * Підпис спроби, або `null`, коли показувати нічого.
 *
 * ⛔ Перша спроба (і `null` — задача ще не стартувала) — це норма, не подія:
 * «спроба 1 з 4» на кожному рядку перетворила б сигнал про ретрай на шум.
 * `maxAttempts` = `null` (стан не з журналу, а в переліку поля немає зовсім) —
 * «спроба N» без «з M»: вигадана межа гірша за відсутню.
 */
export function attemptText(
  attempt: number | null | undefined,
  maxAttempts: number | null | undefined,
): string | null {
  if (attempt === null || attempt === undefined || attempt < 2) return null;

  return maxAttempts === null || maxAttempts === undefined
    ? t('jobs.attempt', { n: attempt })
    : t('jobs.attemptOf', { n: attempt, max: maxAttempts });
}

export function JobAttempt({
  attempt,
  maxAttempts,
}: {
  readonly attempt?: number | null | undefined;
  readonly maxAttempts?: number | null | undefined;
}): JSX.Element | null {
  const text = attemptText(attempt, maxAttempts);

  if (text === null) return null;

  return (
    <Text size="xs" c="dimmed" data-job-attempt="">
      {text}
    </Text>
  );
}

/** Ключ каталогу для коду помилки — той самий вигляд, що в `problemText`. */
function errorKey(code: string): string {
  return `err.${code}`;
}

/**
 * Причина провалу: код через каталог і кореляція з кнопкою копіювання.
 *
 * ⚠ `errorCode` = `null` у провалі — не «помилки немає», а «прибирання на
 * старті позначило задачу Failed, причину не записано». Порожнеча тут
 * читалася б як збій екрана.
 */
export function JobFailure({
  state,
  errorCode,
  correlationId,
  error,
}: {
  readonly state: string;
  readonly errorCode?: string | null | undefined;
  readonly correlationId?: string | null | undefined;
  /**
   * ✎ C-02b: текст `itg.JobProgress.Error` (прибирання на старті пише причину БЕЗ коду). «Причину не записано» —
   * лише коли порожні і код, і текст. Поле є лише в `JobStatus`; перелік (`JobSummary`) його не несе.
   */
  readonly error?: string | null | undefined;
}): JSX.Element | null {
  if (state !== 'Failed') return null;

  const hasCode = errorCode !== null && errorCode !== undefined && errorCode !== '';
  const hasError = error !== null && error !== undefined && error.trim() !== '';
  const hasCorrelation =
    correlationId !== null && correlationId !== undefined && correlationId !== '';

  return (
    <Stack gap="xs" data-job-failure="">
      <Text size="sm" c="statusError">
        {hasCode ? t(errorKey(errorCode)) : hasError ? error : t('jobs.failureUnrecorded')}
      </Text>

      {hasCorrelation && (
        <Group gap="xs" wrap="nowrap">
          <Text size="xs" c="dimmed" ff="monospace">
            {correlationId}
          </Text>
          <Suspense fallback={null}>
            <CorrelationCopy value={correlationId} label={t('jobs.copyCorrelation')} />
          </Suspense>
        </Group>
      )}
    </Stack>
  );
}

/** Поля задачі, з яких складається ім'я її документа (`JobSummary`; `JobStatus` назви не несе). */
export interface JobDocumentFields {
  readonly documentId?: number | null | undefined;
  readonly documentKey?: string | null | undefined;
  readonly documentNameL10n?: LocalizedText | null | undefined;
}

/**
 * ✎ AC-7: ім'я документа задачі — так само, як у переліку документів: людська назва, інакше бізнес-ключ.
 * «Document 96» (`jobs.openDocument`) лишається лише запасним варіантом: старий сервер або видалений документ.
 * `null` — задача не документна.
 */
export function jobDocumentName(job: JobDocumentFields): string | null {
  if (job.documentId === null || job.documentId === undefined) return null;

  const name = localized(job.documentNameL10n);
  if (name.length > 0) return name;

  const key = job.documentKey ?? '';

  // ✎ fx-admin-polish-2 AC-5: без назви й ключа документ видалений - той самий підпис, що в Audit («Document #N (deleted)»).
  return key.length > 0 ? key : t('audit.documentGone', { id: job.documentId });
}

/**
 * Посилання на документ задачі.
 *
 * ⛔ Адресу будує викликач (шар `pages`): `features` не імпортують `app`, тож
 * реєстр маршрутів сюди не доходить — лише функція id → адреса.
 *
 * ✎ AC-7: підпис — ім'я документа (`jobDocumentName`), перед ним код проєкту, коли він відомий
 * («LAND-TEST · P1-V9-0001»), а не «Document 96».
 */
export function JobDocumentLink({
  job,
  projectCode,
  documentHrefOf,
  onNavigate,
}: {
  readonly job: JobDocumentFields;
  readonly projectCode?: string | null | undefined;
  readonly documentHrefOf: (id: number) => string;
  /** Перехід на документ (шухляда «My tasks» закривається). */
  readonly onNavigate?: (() => void) | undefined;
}): JSX.Element | null {
  const name = jobDocumentName(job);
  if (name === null || job.documentId === null || job.documentId === undefined) return null;

  const label = projectCode === null || projectCode === undefined || projectCode === '' ? name : `${projectCode} · ${name}`;

  return (
    <Anchor component={Link} to={documentHrefOf(job.documentId)} size="xs" onClick={onNavigate} data-job-document="">
      {label}
    </Anchor>
  );
}

/** Хто поставив задачу; `null` — системна (розклад, прибирання). */
export function jobAuthor(name: string | null | undefined): string {
  return name === null || name === undefined || name === '' ? t('jobs.system') : name;
}

/**
 * Право скасувати чи повторити ЧУЖУ або системну задачу (S-2 аудиту 2026-11, `D-496`) — те саме, що
 * `CancelJobHandler.ForeignJobPermission` на сервері. `System.ViewHealth` дає лише перегляд.
 */
export const ForeignJobPermission = 'System.RunJob';

/**
 * Чи задача — власна для цього користувача. Системна (`createdByUserId` — `null`) не є власною нікому;
 * невідомий користувач (профіль ще летить) — теж: кнопка з'явиться, коли профіль прийде.
 */
export function isOwnJobOf(
  createdByUserId: number | null | undefined,
  userId: number | undefined,
): boolean {
  return createdByUserId !== null && createdByUserId !== undefined && createdByUserId === userId;
}

/**
 * Чи показувати «Повторити» (UX-09, директива №11, T10 #40): лише `Failed`,
 * і лише власнику ВЛАСНОЇ задачі АБО праву `System.RunJob` (S-2, `D-496`).
 *
 * ⛔ Чиста функція, окремо від компонента, саме заради мутаційного доказу:
 * «чужа задача без RunJob» і «не-Failed стан» перевіряються без монтування
 * дерева й без заглушки мережі під `/restart`.
 */
export function canRestartJob(
  state: string,
  isOwnJob: boolean,
  hasRunJob: boolean,
): boolean {
  return state === 'Failed' && (isOwnJob || hasRunJob);
}

/**
 * Кнопка «Повторити» для проваленої задачі (UX-09, директива №11, T10 #40).
 *
 * ⛔ Показ не порівнює `createdByUserId` із сеансом — але вже НЕ тому, що
 * поля немає: комітом `a08ac58b` (22.09.2026) `createdByUserId` додано і до
 * `JobStatus`, і до `JobSummary` (сервер прямо в контракті: «видимість та
 * сама, що й `createdByDisplayName` — клієнт вирішує показ „Повторити“»).
 * Порівняння лишили ВИКЛИКАЧУ свідомо, а не через технічну неможливість:
 * обидва наявні місця виклику вже знають власність із власного контексту
 * без порівняння id — у шухляді «My tasks» перелік звужено сервером до
 * `mine=true` (`Q-156`, `MyTasksDrawer.tsx` передає `isOwnJob` буквально
 * `true`), а `/admin/jobs` показує й чужі задачі, тож порівнює сам
 * (`isOwnJobOf` із сеансом) і передає `hasRunJob` з профілю: після S-2
 * (`D-496`) `System.ViewHealth` цього екрана дає лише перегляд. Сервер
 * (`RestartJobHandler`) усе одно перевіряє власника заново під час запиту —
 * `403` (`err.ECR-AUTH-0403.jobNotYours`), якщо виклик (чи майбутній третій
 * викликач, який передасть прапорець неправильно) помилиться.
 *
 * ⚠ Підтвердження не питається: сервер сам відхилить непровалену задачу
 * `409`-ю (порядок 404 → 403 → 409), і друге запитання «справді повторити?»
 * після кнопки, яка вже каже «повторити», було б зайвим кроком.
 */
export function JobRetry({
  jobId,
  state,
  isOwnJob,
  hasRunJob,
  onRestarted,
}: {
  readonly jobId: string;
  readonly state: string;
  readonly isOwnJob: boolean;
  /** Чи має користувач `System.RunJob` — право на чужу чи системну задачу (S-2). */
  readonly hasRunJob: boolean;
  readonly onRestarted?: () => void;
}): JSX.Element | null {
  const restart = useRestartJob(onRestarted);

  if (!canRestartJob(state, isOwnJob, hasRunJob)) return null;

  return (
    <Button
      variant="default"
      loading={restart.isPending}
      onClick={() => restart.mutate(jobId)}
      data-job-retry=""
    >
      {restart.isPending ? t('jobs.restarting') : t('jobs.restart')}
    </Button>
  );
}

/**
 * Посилання на файл результату задачі (UX-09).
 *
 * ⛔ `resultUrl` — уже ГОТОВИЙ відносний шлях API
 * (`GET /api/v1/documents/{id}/export/{exportId}`), а НЕ значення, з якого
 * тут щось збирається з `message` чи інших полів: сервер заповнює його лише
 * для завершеного експорту документа читачеві з `Document.Export`
 * (`JobStatus.ResultUrl`/`JobSummary.ResultUrl`), інакше — `null`. Складати
 * адресу самостійно означало б повторити цю перевірку на клієнті й розійтися
 * з нею при першій же зміні формату відповіді.
 *
 * ⚠ Звичайний `<a href>` (через `Anchor`), а не `Link` react-router і не
 * `fetch`+`blob`: та сама причина, що в `ExportButton` — автентифікація на
 * cookie, і навігація тим самим походженням несе її сама.
 *
 * ✎ `V-10`: текст — `jobs.resultDownload` («Download the file»), а не
 * `document.exportReady` («Download the workbook»). Результатом експорту
 * буває й ZIP-архів CSV, і JSON, а формату тут не видно (є лише готова
 * адреса), тож підпис не має обіцяти книгу Excel.
 */
export function JobResultLink({
  resultUrl,
}: {
  readonly resultUrl?: string | null | undefined;
}): JSX.Element | null {
  if (resultUrl === null || resultUrl === undefined || resultUrl === '') return null;

  return (
    <Anchor href={resultUrl} size="xs" download data-job-result="">
      {t('jobs.resultDownload')}
    </Anchor>
  );
}
