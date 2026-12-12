import { useSyncExternalStore, type ReactNode } from 'react';
import { Button, Group, Stack, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { EcrApiError, isTransportErrorCode } from '@/api/client';
import { formatCount, formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps } from '@/shared/ui/notify';
import { logSuppressedDetail, problemText } from '@/shared/ui/problemText';
import { CredentialsStateKeys } from './credentialsStates';
import type { DataSourceTestResult } from './dataSourceApi';

/**
 * Перевірка з'єднання без діалогу (defect-2026-12-09-source-test-hang, «Доповнення» і п. 4 виправлення).
 *
 * ⛔ Вікна з причиною більше немає: кнопка одразу шле ОДИН запит, а хід і результат — у штатному сповіщенні
 * (`@mantine/notifications`) з id `source-test-<code>`. Сповіщення живе в кореневому `<Notifications/>` застосунку,
 * а стан «йде перевірка» — у цьому модулі, а не в компоненті: закрита картка чи перехід на інший екран не губить ні
 * запит, ні результат.
 *
 * ⚠ Роль. Mantine 7.15 `Notification` ставить `role: "alert"` ПІСЛЯ `...others` (`Notification.mjs`), тож свою роль
 * (`status`) через пропи сповіщення не передати — і для сповіщення ходу, і для результату лишається `alert`. Фокус
 * сповіщення не забирає (жодного `autoFocus`/`data-autofocus` у контейнері), кнопка «Отменить» досяжна Tab-ом.
 */

/** Серверний дедлайн перевірки: `Sources:TestTimeoutSeconds` (типово 90 с) валідація конфігурації обмежує 90 с. */
export const SourceTestServerCapSeconds = 90;

/**
 * Клієнтський тайм-аут запиту: серверна межа + 15 с на мережу й чергу. Сервер, що завис попри власний дедлайн,
 * не тримає кнопку вічно.
 */
export const SourceTestClientTimeoutSeconds = SourceTestServerCapSeconds + 15;

/** Id сповіщення перевірки з'єднання: одне на з'єднання, хід і результат — оновленням того самого. */
export function sourceTestNotificationId(code: string): string {
  return `source-test-${code}`;
}

/**
 * Чим закінчилася проба з'єднання.
 *
 * ⛔ `failed` — це `200` із `ok: false`: канал відповів, і відповідь — відмова джерела, а не збій запиту в нас.
 */
export type TestOutcome =
  | { readonly kind: 'ok'; readonly entities: number; readonly note: string | null }
  | { readonly kind: 'failed'; readonly reason: string | null; readonly key: string | null };

/** Причина, коли сервер не назвав ключа: та сама, що в категорії `other`. */
const FallbackFailureKey = 'integration.test.failed.other';

/** Ключ відмови за серверним дедлайном перевірки; текст має параметр `{seconds}`. */
const TimeoutKey = 'integration.test.timeout';

/**
 * Відповідь сервера → те, що показати.
 *
 * ⛔ Причина відмови — ЛИШЕ з каталогу за `messageKey`. Поле `error` несе категорію (`auth`, `unreachable`, `tls`,
 * `timeout`, …), а не текст винятку (S3 аудиту безпеки), і людині його сирим не показуємо. Ключа немає — загальна
 * причина «other».
 */
export function outcomeOf(result: DataSourceTestResult, sourceName?: string): TestOutcome {
  // ⚠ b14 source-test-flert (AC-2): успіх із ключем — з'єднання ціле, а каталогу сутностей у джерела немає.
  const named = result.messageKey ?? '';
  const fallback = result.ok ? null : FallbackFailureKey;
  const key = named.length > 0 ? named : fallback;

  return result.ok
    ? { kind: 'ok', entities: result.entities, note: key === null ? null : textOf(key, result, sourceName) }
    : { kind: 'failed', reason: key === null ? null : textOf(key, result, sourceName), key: named.length > 0 ? named : null };
}

/** Текст за ключем: `{seconds}` — лише для тайм-ауту, `{dataSource}` (текст `connectFailedNoRetry`) — для решти. */
function textOf(key: string, result: DataSourceTestResult, sourceName: string | undefined): string {
  if (key === TimeoutKey) {
    return t('integration.test.timeout', { seconds: formatNumber(result.timeoutSeconds ?? SourceTestServerCapSeconds) });
  }

  return t(key, sourceName === undefined ? undefined : { dataSource: sourceName });
}

/** Код «стан не дозволяє дію» (`ErrorCodes.JobStateConflict`): на цьому виклику — проба вже йде на сервері. */
const TestRunningCode = 'ECR-JOB-0409';

/** Ключ 429 паузи цілі після відмов входу поспіль; у `t(...)` — літералами (сторож каталогу). */
const TargetPausedKey = 'err.ECR-REQ-0429.sourceTestTargetPaused';

/** `429` → текст з каталогу (ключ із відмови, інакше ліміт проб); `null` — відмова не про ліміт. */
export function throttledText(error: unknown): string | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 429) return null;
  const key = error.problem.extensions2?.['messageKey'];

  return t(key === TargetPausedKey ? 'err.ECR-REQ-0429.sourceTestTargetPaused' : 'err.ECR-REQ-0429.tooManySourceTests');
}

/* ------------------------------------------------------------------------------------------------------------ */

/** Перевірки, що йдуть зараз: код з'єднання → контролер скасування. */
const running = new Map<string, AbortController>();
const listeners = new Set<() => void>();

function emit(): void {
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Чи йде перевірка саме цього з'єднання (кнопка в стані loading — лише для нього). */
export function useSourceTestRunning(code: string): boolean {
  return useSyncExternalStore(
    subscribe,
    () => running.has(code),
    () => false,
  );
}

export interface SourceTestRun {
  /** Код з'єднання: ключ «вже йде» і частина id сповіщення. */
  readonly code: string;
  /** Назва з'єднання для заголовка й тексту `connectFailedNoRetry`. */
  readonly name: string;
  /** Сам запит; `signal` скасовується кнопкою «Отменить» і клієнтським тайм-аутом. */
  readonly request: (signal: AbortSignal) => Promise<DataSourceTestResult>;
  /** Для «пароль не читається / відхилено»: відкрити правку з'єднання, щоб ввести пароль заново. */
  readonly onEnterPassword?: (() => void) | undefined;
}

/** Чим скінчилася перевірка — для `data-source-test-result` (e2e і знімки не залежать від мови). */
type ResultKind = 'ok' | 'failed' | 'timeout' | 'aborted' | 'running' | 'throttled' | 'error';

interface Shown {
  readonly kind: ResultKind;
  readonly color: string;
  readonly title: string;
  readonly message: ReactNode;
  readonly autoClose: number | false;
}

/**
 * Запускає перевірку з'єднання й веде її сповіщення.
 *
 * ⛔ Поки перевірка цього з'єднання йде, повторний виклик нового запиту НЕ шле (сервер однаково відповів би 409),
 * а сповіщення ходу вже на екрані.
 *
 * ⚠ Тайм-аут — власним `setTimeout`, а не `AbortSignal.timeout`: той живе на внутрішньому таймері середовища, і
 * перевірити його без справжніх 105 с неможливо. Після скасування чи тайм-ауту пізня відповідь ігнорується.
 */
export function runSourceTest({ code, name, request, onEnterPassword }: SourceTestRun): Promise<void> {
  if (running.has(code)) return Promise.resolve();

  const id = sourceTestNotificationId(code);
  const controller = new AbortController();
  let settled = false;
  let timer: ReturnType<typeof setTimeout> | undefined;

  running.set(code, controller);
  emit();

  const finish = (shown: Shown): void => {
    if (settled) return;
    settled = true;
    clearTimeout(timer);
    running.delete(code);
    emit();

    notifications.update({
      id,
      loading: false,
      color: shown.color,
      title: shown.title,
      message: (
        <div data-source-test={code} data-source-test-result={shown.kind}>
          {shown.message}
        </div>
      ),
      autoClose: shown.autoClose,
      withCloseButton: true,
      closeButtonProps: notificationCloseButtonProps,
    });
  };

  const stop = (): void => {
    if (settled) return;
    controller.abort();
    finish({ kind: 'aborted', color: 'statusWarning', title: t('sources.testTitle', { name }), message: t('sources.testAborted'), autoClose: false });
  };

  timer = setTimeout(() => {
    if (settled) return;
    controller.abort();
    finish(failedShown('timeout', t('integration.test.timeout', { seconds: formatNumber(SourceTestClientTimeoutSeconds) })));
  }, SourceTestClientTimeoutSeconds * 1000);

  // ⚠ Спершу прибрати результат минулої перевірки з тим самим id: `notifications.show` з наявним id нічого не робить
  // (`notifications.store.mjs`), і новий хід лишився б під старим «Источник ответил».
  notifications.hide(id);
  notifications.show({
    id,
    loading: true,
    autoClose: false,
    withCloseButton: false,
    title: t('sources.testTitle', { name }),
    message: (
      <Stack gap="xs" align="flex-start" data-source-test={code}>
        <Text size="sm">{t('sources.testWaiting')}</Text>
        <Button variant="default" size="xs" onClick={stop} data-source-test-stop="">
          {t('sources.testStop')}
        </Button>
      </Stack>
    ),
  });

  const enterPassword =
    onEnterPassword === undefined
      ? undefined
      : () => {
          notifications.hide(id);
          onEnterPassword();
        };

  return request(controller.signal).then(
    (result) => finish(resultShown(outcomeOf(result, name), enterPassword)),
    (error: unknown) => finish(errorShown(error)),
  );
}

function failedShown(kind: ResultKind, message: ReactNode): Shown {
  return { kind, color: 'statusError', title: t('sources.testFailed'), message, autoClose: false };
}

function resultShown(outcome: TestOutcome, onEnterPassword: (() => void) | undefined): Shown {
  if (outcome.kind === 'ok') {
    return {
      kind: 'ok',
      color: 'statusSuccess',
      title: t('sources.testOk'),
      message: outcome.note ?? formatCount(outcome.entities, 'sources.testEntities'),
      autoClose: 6000,
    };
  }

  const reason = outcome.reason ?? '';
  // Єдина дія при «не читається / відхилено» — ввести пароль заново.
  const withPassword = onEnterPassword !== undefined && outcome.key !== null && outcome.key in CredentialsStateKeys;

  return failedShown(
    outcome.key === TimeoutKey ? 'timeout' : 'failed',
    withPassword ? (
      <Stack gap="xs" align="flex-start" data-test-outcome="failed">
        {reason.length > 0 && <Text size="sm">{reason}</Text>}
        <Group gap="xs">
          <Button variant="default" size="xs" onClick={onEnterPassword} data-enter-password="">
            {t('sources.changePassword')}
          </Button>
        </Group>
      </Stack>
    ) : (
      reason
    ),
  );
}

/**
 * Відмова запиту.
 *
 * ⚠ `ECR-JOB-0409` — проба цього з'єднання вже йде на сервері (за КОДОМ, не статусом: `409` проксі — збій).
 * `429` — ліміт проб / пауза цілі. Решта — як `showApiError`: подробиця, лише локалізована сервером, інакше назва з
 * кодом сервера.
 */
function errorShown(error: unknown): Shown {
  if (error instanceof EcrApiError && error.problem.errorCode === TestRunningCode) {
    return {
      kind: 'running',
      color: 'statusWarning',
      title: t('sources.testRunning'),
      message: problemText(error).detail ?? '',
      autoClose: false,
    };
  }

  const throttled = throttledText(error);
  if (throttled !== null) {
    return { kind: 'throttled', color: 'statusWarning', title: t('sources.testFailed'), message: throttled, autoClose: false };
  }

  const shown = problemText(error);
  logSuppressedDetail(shown);
  const code = shown.code === null || isTransportErrorCode(shown.code) ? null : shown.code;

  return failedShown('error', shown.detail ?? (code === null ? shown.title : `${shown.title} · ${code}`));
}
