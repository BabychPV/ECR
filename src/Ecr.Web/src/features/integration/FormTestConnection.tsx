import type { JSX } from 'react';
import { Button } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { testConnectionFromBody, type TestConnectionBody } from './dataSourceApi';
import { runSourceTest, useSourceTestRunning } from './sourceTest';

/**
 * "Test connection" by the values of the UNSAVED form (DESIGN §13.1): stores nothing.
 *
 * ⛔ There is no reason (source-test-hang, 2026-12-09): the button sends exactly ONE request at once, the progress and result — in the notification
 * `source-test-<code>` (`sourceTest.tsx`), not a banner in the form: a closed form does not lose the result.
 * ⚠ The body is assembled by the form owner at the moment of the press (`build`), not as an outside snapshot: the password lives only in the draft.
 */
export function FormTestConnection({
  build,
  code,
  disabled,
  sourceName,
  onEnterPassword,
}: {
  /** Request body: the form knows its fields. */
  readonly build: () => TestConnectionBody;
  /** Connection code (in a new one — what is typed): the "check already running" key and the notification id. */
  readonly code: string;
  readonly disabled: boolean;
  /** Substituted into the heading and into `{dataSource}` of the refusal texts. */
  readonly sourceName: string;
  readonly onEnterPassword: () => void;
}): JSX.Element {
  const running = useSourceTestRunning(code);
  // ФВ-14.26: the spinner only after a threshold; a repeated press is closed by `disabled` at once (the probe goes to a foreign system).
  const loading = usePendingLoading(running);

  return (
    <Button
      variant="default"
      disabled={disabled || running}
      loading={loading}
      onClick={() => {
        void runSourceTest({
          code,
          name: sourceName,
          request: (signal) => testConnectionFromBody(build(), signal),
          onEnterPassword,
        });
      }}
      data-form-test-run=""
    >
      {t('sources.testConnection')}
    </Button>
  );
}
