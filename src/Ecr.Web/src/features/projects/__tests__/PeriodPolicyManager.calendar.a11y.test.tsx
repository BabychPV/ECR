import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import type { PeriodCalendarDto } from '@/api/types';
import { Catalog, Shell, Themes } from '@/test/__tests__/a11yFixtures';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { loadCatalog } from '@/shared/i18n';
import { PeriodPolicyManager } from '../PeriodPolicyManager';

/**
 * ✎ policy-calendar (12.12): редактор політики з календарем доріжок в обох темах — без блокуючих порушень axe: кнопки
 * доріжок з `aria-expanded`, смуги `role="img"` з датами в `aria-label`, підписані поля зсувів, легенда-список,
 * попередження про збереження. Коди — нейтральні зразки.
 */
const Std = { id: 7, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 60 };

const calendar = {
  projectId: 5,
  periodKind: 'Monthly',
  currentPeriodMode: 'Auto',
  timeZoneId: 'Asia/Atyrau',
  policy: Std,
  projectYearGraceOffsetDays: 45,
  periods: Array.from({ length: 12 }, (_, index) => {
    const month = index + 1;
    const mm = String(month).padStart(2, '0');
    return {
      id: month,
      periodKey: 202600 + month,
      year: 2026,
      sequence: month,
      state: month < 10 ? 'Closed' : month === 10 ? 'Grace' : 'Open',
      isCurrent: month === 12,
      periodEnd: `2026-${mm}-${String(new Date(Date.UTC(2026, month, 0)).getUTCDate())}`,
      startsAt: `2026-${mm}-01T00:00:00+05:00`,
      graceEndsAt: null,
      endsAt: `2026-${mm}-01T00:00:00+05:00`,
      reopenedUntil: null,
    };
  }),
} as unknown as PeriodCalendarDto;

const Templates = [
  { templateId: 1, templateCode: 'EMI', templateNameL10n: { values: { en: 'Emissions' } }, isPrimary: true, yearEditWindow: false },
  { templateId: 2, templateCode: 'WAT', templateNameL10n: { values: { en: 'Water balance' } }, isPrimary: false, yearEditWindow: true },
];

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true });
  vi.setSystemTime(new Date('2026-12-12T06:00:00Z'));
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (url.includes('/period-policies')) return json([Std]);
      if (url.includes('/templates')) return json(Templates);
      return json(null);
    }),
  );
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('Календар політики — доступність', { timeout: 120_000 }, () => {
  for (const colorScheme of Themes) {
    it(`${colorScheme}: редактор з доріжками й попередженням без порушень`, async () => {
      await loadCatalog('en', 'private');
      render(
        <Shell colorScheme={colorScheme}>
          <main>
            <PeriodPolicyManager calendar={calendar} projectCode="PRJ" />
          </main>
        </Shell>,
      );
      fireEvent.click(screen.getByRole('button', { name: 'Manage policies' }));
      await screen.findByRole('button', { name: 'Water balance (WAT)' });

      // Змінена чернетка — щоб у скан потрапило й попередження про збереження.
      fireEvent.change(screen.getByRole('textbox', { name: 'Locks after period end' }), { target: { value: '40' } });
      await screen.findByText('If you save now');

      const violations = await findViolations(document.body);
      expect(violations, describeViolations(violations)).toHaveLength(0);
    });
  }
});
