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
 * Connection check without a dialog (defect-2026-12-09-source-test-hang, "Addendum" and item 4 of the fix).
 *
 * ⛔ There is no reason window any more: the button sends exactly ONE request at once, and the progress and result are in a standard notification
 * (`@mantine/notifications`) with id `source-test-<code>`. The notification lives in the app's root `<Notifications/>`,
 * and the "check in progress" state is in this module, not in the component: a closed card or navigating to another screen loses neither
 * the request nor the result.
 *
 * ⚠ Role. Mantine 7.15 `Notification` sets `role: "alert"` AFTER `...others` (`Notification.mjs`), so our own role
 * (`status`) cannot be passed via notification props — and both the progress notification and the result keep `alert`. The notification
 * does not take focus (no `autoFocus`/`data-autofocus` in the container), the "Cancel" button is reachable with Tab.
 */

/** Server check deadline: `Sources:TestTimeoutSeconds` (default 90 s), configuration validation limits it to 90 s. */
export const SourceTestServerCapSeconds = 90;

/**
 * Client request timeout: the server limit + 15 s for network and queue. A server that hung despite its own deadline
 * does not hold the button forever.
 */
export const SourceTestClientTimeoutSeconds = SourceTestServerCapSeconds + 15;

/** Id of the connection check notification: one per connection, progress and result — by updating the same one. */
export function sourceTestNotificationId(code: string): string {
  return `source-test-${code}`;
}

/**
 * How the connection probe ended.
 *
 * ⛔ `failed` is a `200` with `ok: false`: the channel answered, and the answer is a refusal of the source, not a failure of our request.
 */
export type TestOutcome =
  | { readonly kind: 'ok'; readonly entities: number; readonly note: string | null }
  | { readonly kind: 'failed'; readonly reason: string | null; readonly key: string | null };

/** Reason when the server did not name a key: the same as in the `other` category. */
const FallbackFailureKey = 'integration.test.failed.other';

/** Key of the refusal by the server check deadline; the text has the parameter `{seconds}`. */
const TimeoutKey = 'integration.test.timeout';

/**
 * Server response → what to show.
 *
 * ⛔ The refusal reason — ONLY from the catalog by `messageKey`. The `error` field carries a category (`auth`, `unreachable`, `tls`,
 * `timeout`, …), not the exception text (security audit S3), and we do not show it raw to the person. No key — the general
 * reason "other".
 */
export function outcomeOf(result: DataSourceTestResult, sourceName?: string): TestOutcome {
  // ⚠ b14 source-test-flert (AC-2): success with a key — the connection is intact, but the source has no entity catalog.
  const named = result.messageKey ?? '';
  const fallback = result.ok ? null : FallbackFailureKey;
  const key = named.length > 0 ? named : fallback;

  return result.ok
    ? { kind: 'ok', entities: result.entities, note: key === null ? null : textOf(key, result, sourceName) }
    : { kind: 'failed', reason: key === null ? null : textOf(key, result, sourceName), key: named.length > 0 ? named : null };
}

/** Text by key: `{seconds}` — only for the timeout, `{dataSource}` (the `connectFailedNoRetry` text) — for the rest. */
function textOf(key: string, result: DataSourceTestResult, sourceName: string | undefined): string {
  if (key === TimeoutKey) {
    return t('integration.test.timeout', { seconds: formatNumber(result.timeoutSeconds ?? SourceTestServerCapSeconds) });
  }

  return t(key, sourceName === undefined ? undefined : { dataSource: sourceName });
}

/** Code "state does not allow the action" (`ErrorCodes.JobStateConflict`): on this call — a probe is already running on the server. */
const TestRunningCode = 'ECR-JOB-0409';

/** Key of the 429 target pause after consecutive sign-in failures; in `t(...)` — literals (catalog guard). */
const TargetPausedKey = 'err.ECR-REQ-0429.sourceTestTargetPaused';

/** `429` → catalog text (the key from the refusal, otherwise the probe limit); `null` — the refusal is not about the limit. */
export function throttledText(error: unknown): string | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 429) return null;
  const key = error.problem.extensions2?.['messageKey'];

  return t(key === TargetPausedKey ? 'err.ECR-REQ-0429.sourceTestTargetPaused' : 'err.ECR-REQ-0429.tooManySourceTests');
}

/* ------------------------------------------------------------------------------------------------------------ */

/** Checks running now: connection code → cancellation controller. */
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

/** Whether a check of exactly this connection is running (the button in the loading state — only for it). */
export function useSourceTestRunning(code: string): boolean {
  return useSyncExternalStore(
    subscribe,
    () => running.has(code),
    () => false,
  );
}

export interface SourceTestRun {
  /** Connection code: the "already running" key and part of the notification id. */
  readonly code: string;
  /** Connection name for the heading and the `connectFailedNoRetry` text. */
  readonly name: string;
  /** The request itself; `signal` is cancelled by the "Cancel" button and the client timeout. */
  readonly request: (signal: AbortSignal) => Promise<DataSourceTestResult>;
  /** For "password is not read / rejected": open the connection edit to enter the password again. */
  readonly onEnterPassword?: (() => void) | undefined;
}

/** How the check ended — for `data-source-test-result` (e2e and screenshots do not depend on the language). */
type ResultKind = 'ok' | 'failed' | 'timeout' | 'aborted' | 'running' | 'throttled' | 'error';

interface Shown {
  readonly kind: ResultKind;
  readonly color: string;
  readonly title: string;
  readonly message: ReactNode;
  readonly autoClose: number | false;
}

/**
 * Starts a connection check and drives its notification.
 *
 * ⛔ While a check of this connection is running, a repeated call does NOT send a new request (the server would answer 409 anyway),
 * and the progress notification is already on screen.
 *
 * ⚠ The timeout is a custom `setTimeout`, not `AbortSignal.timeout`: the latter lives on the environment's internal timer, and
 * it cannot be tested without a real 105 s. After cancellation or timeout a late response is ignored.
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

  // ⚠ First remove the result of the previous check with the same id: `notifications.show` with an existing id does nothing
  // (`notifications.store.mjs`), and the new progress would stay under the old "Source responded".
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
  // The only action on "not read / rejected" — enter the password again.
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
 * Request refusal.
 *
 * ⚠ `ECR-JOB-0409` — a probe of this connection is already running on the server (by CODE, not status: a proxy `409` is a failure).
 * `429` — probe limit / target pause. The rest — as `showApiError`: a detail, only if localized by the server, otherwise the name with
 * the server code.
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
