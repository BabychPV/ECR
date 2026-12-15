import type { JSX } from 'react';
import { Badge, Group, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { summarize, useTableStatus } from '@/features/documents/api';
import { t } from '@/shared/i18n';
import { Hint } from '@/shared/ui/Hint';
import { requestIssuesTab } from './notices/useOpenStatus';
import type { IssueSummary } from './issues/documentIssuesModel';
import { issueErrorsKey } from './issues/issueErrorsKey';

/** Який документ і за який період підсумовувати. */
interface SheetFillSummaryProps {
  /** Документ. */
  documentId: number;

  /** Період; екземпляри таблиць існують окремо на кожен (`R-A6`). */
  periodKey: number;
}

/**
 * «Tables filled completely: 68 of 91» над деревом аркушів і позначка помилок
 * (`BE-10`).
 *
 * ✎ `U-06`: до цього коміту тут стояв ГОЛИЙ дріб, без жодного слова, і
 * причина була процесна — новий ключ каталогу означав би правку
 * `09-seed.sql`, яку тоді тримав інший відкритий PR. Причина відпала, а
 * борг лишався, і коштував він рівно того, чого й мав: на документі,
 * заповненому на ~90 %, головний показник читався як «не введено нічого».
 * Дріб рахує ТАБЛИЦІ, ЗАПОВНЕНІ ПОВНІСТЮ, — таблиця з 710 заповненими
 * комірками з 774 у чисельник не потрапляє взагалі, і без цих слів «0 / 91»
 * не можна прочитати правильно навіть здогадом. Тому підпис називає не
 * «заповненість», а саме те, що рахується: `document.tablesFilledInDocument`.
 *
 * ⛔ Позначка помилок НЕ малюється, доки документ не перевіряли. Сірий стан і
 * зелений — різні відповіді: «не знаємо» і «порушень немає». Показати друге
 * замість першого — та сама неправда, що й `A7-28`.
 *
 * ✎ fx-issues-counters-1215 (людина, live b74: червона «!» біля «fully filled: 0» без пояснення): позначка — кнопка з
 * назвою («24 errors in document»), підказкою (документ і цей аркуш, помилки й попередження — той самий підсумок, що
 * Issues) і веде в Issues.
 */
export function SheetFillSummary({ documentId, periodKey }: SheetFillSummaryProps): JSX.Element | null {
  const status = useTableStatus(documentId, periodKey);
  // ✎ integ-fx-grid-freshness AC-2 (тестер A-02): помилки з моделі Issues (кладе інспектор) — те саме число, що бачить людина
  // в Issues; сирий `errorCount` таблиць — лише доки моделі немає (інспектор чи перевірка ще вантажаться).
  const model = useQuery<IssueSummary | null>({ queryKey: issueErrorsKey(documentId, periodKey), enabled: false }).data;

  if (status.data === undefined) {
    return null;
  }

  const summary = summarize(status.data);
  // Не перевіряли (`null`) — позначки немає й за моделлю: «не знаємо» не стає «є помилки».
  const hasErrors = model == null ? summary.hasErrors === true : summary.hasErrors !== null && model.document.errors > 0;

  // ⚠ `R-13`: заповнювати нічого (усе формульне, закрите чи без рядків) —
  // дріб «0 of 0» нічого не каже, і його не показано; позначка помилок, якщо
  // вона є, лишається.
  if (summary.total === 0 && !hasErrors) {
    return null;
  }

  const label = model == null ? t('document.issueErrors.unknown') : t('document.issueErrors.chip', { count: model.document.errors });
  const hint =
    model == null
      ? t('document.issueErrors.unknownHint')
      : t('document.issueErrors.hint', {
          errors: model.document.errors,
          warnings: model.document.warnings,
          sheetErrors: model.sheet.errors,
          sheetWarnings: model.sheet.warnings,
        });

  return (
    <Group gap="xs" data-testid="sheet-fill-summary">
      {summary.total > 0 && (
        // ✎ UI-15: дрібний підпис у рядку прогресу шапки (макет `.dp-l`), не заголовок.
        // ✎ 12.11 (U3): поруч із «повністю» — скільки таблиць мають дані, і підказка, що означає «повністю»
        // (кожна вхідна комірка, необовʼязкові теж): «0 of 49» на документі з даними читалося як «нічого не введено».
        <Hint label={t('document.tablesFilledHint')} focusable>
          <Text size="xs" c="dimmed" data-testid="sheet-fill-count">
            {t('document.tablesFilledInDocument', {
              withData: summary.withData,
              filled: summary.filled,
              total: summary.total,
            })}
          </Text>
        </Hint>
      )}

      {hasErrors && (
        <Hint label={hint}>
          <Badge
            component="button"
            type="button"
            size="sm"
            color="statusError"
            variant="light"
            tt="none"
            style={{ cursor: 'pointer' }}
            onClick={requestIssuesTab}
            data-testid="sheet-fill-error-dot"
            data-issue-errors={model == null ? undefined : model.document.errors}
          >
            {`! ${label}`}
          </Badge>
        </Hint>
      )}
    </Group>
  );
}
