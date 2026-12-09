import type { JSX } from 'react';
import { Button } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { testConnectionFromBody, type TestConnectionBody } from './dataSourceApi';
import { runSourceTest, useSourceTestRunning } from './sourceTest';

/**
 * «Test connection» за значеннями НЕЗБЕРЕЖЕНОЇ форми (DESIGN §13.1): нічого не зберігає.
 *
 * ⛔ Причини немає (source-test-hang, 2026-12-09): кнопка одразу шле ОДИН запит, хід і результат — у сповіщенні
 * `source-test-<code>` (`sourceTest.tsx`), а не банером у формі: закрита форма результату не губить.
 * ⚠ Тіло збирає власник форми в момент натиску (`build`), а не ззовні знімком: пароль живе лише в чернетці.
 */
export function FormTestConnection({
  build,
  code,
  disabled,
  sourceName,
  onEnterPassword,
}: {
  /** Тіло запиту: форма знає свої поля. */
  readonly build: () => TestConnectionBody;
  /** Код з'єднання (у новому — те, що вписано): ключ «перевірка вже йде» і id сповіщення. */
  readonly code: string;
  readonly disabled: boolean;
  /** Підставляється в заголовок і в `{dataSource}` текстів відмов. */
  readonly sourceName: string;
  readonly onEnterPassword: () => void;
}): JSX.Element {
  const running = useSourceTestRunning(code);
  // ФВ-14.26: спінер лише після порогу; повторний натиск закриває `disabled` одразу (проба — до чужої системи).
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
