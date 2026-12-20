import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ReactNode } from 'react';
import { PageHeader } from '@/shared/ui/PageHeader';
import { PageDescriptionContext } from '@/shared/ui/pageDescription';

/**
 * UI-11: the explanatory line under the page title (`KIT.md` §6.4 `subtitle`).
 *
 * What is proven: (1) the route's explanation comes via context and stands AFTER
 * the title; (2) the prop beats the context, `null` removes the explanation; (3) without
 * context and prop the markup has no explanation (`D15-06`); (4) focus stays on
 * the title - the explanation does not intercept it.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string) => `text of ${key}`,
}));

afterEach(cleanup);

function show(node: ReactNode, routeKey?: string): void {
  render(
    <MantineProvider>
      <PageDescriptionContext.Provider value={routeKey}>{node}</PageDescriptionContext.Provider>
    </MantineProvider>,
  );
}

describe('PageHeader: пояснення екрана (UI-11)', () => {
  it('пояснення маршруту — під заголовком, фокус лишається на заголовку', () => {
    show(<PageHeader title="Jobs" />, 'nav.jobs.description');

    const heading = screen.getByRole('heading', { name: 'Jobs' });
    const description = screen.getByTestId('page-description');
    expect(description.textContent).toBe('text of nav.jobs.description');
    // ⚠ Order in the markup = reading order: the name first, then the explanation.
    expect(heading.compareDocumentPosition(description) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(document.activeElement).toBe(heading);
  });

  it('проп перемагає маршрут; null прибирає пояснення', () => {
    show(<PageHeader title="Jobs" description="Own words" />, 'nav.jobs.description');
    expect(screen.getByTestId('page-description').textContent).toBe('Own words');
    cleanup();

    show(<PageHeader title="Jobs" description={null} />, 'nav.jobs.description');
    expect(screen.queryByTestId('page-description')).toBeNull();
  });

  it('без маршруту й пропа пояснення немає зовсім (D15-06)', () => {
    show(<PageHeader title="Jobs" />);
    expect(screen.queryByTestId('page-description')).toBeNull();
  });

  // ✎ DOCUX (UI review 27.11, Permit types): the explanation is truncated to two lines - the full text is in the hint.
  it('обрізане пояснення — повністю в підказці (title)', () => {
    const long = 'A type says what a permit contains: its fields and its tables with columns. Add a type here and its permits work everywhere.';
    show(<PageHeader title="Permit types" description={long} />);
    expect(screen.getByTestId('page-description').getAttribute('title')).toBe(long);
  });

  // ✎ C-14 (P-1206-FULL-UI-PASS): on a page with tabs (`reserveDescriptionLines`) the explanation takes two lines -
  // otherwise the tab strip jumped when a tab had a shorter explanation; on other pages the height follows the content.
  // Mutation (local): remove `mih` in `PageHeader` - the first case is red. The height of the strip itself is measured by e2e
  // `menusHeader.spec.ts` (jsdom does not lay out).
  it('C-14: з вкладками коротке пояснення займає висоту двох рядків', () => {
    show(<PageHeader title="Security" description="Short." reserveDescriptionLines />);
    expect(screen.getByTestId('page-description').style.minHeight).toBe(
      'calc(2 * var(--mantine-line-height-sm) * var(--mantine-font-size-sm))',
    );
  });

  it('без вкладок однорядкове пояснення не тримає порожнього другого рядка', () => {
    show(<PageHeader title="Units" description="Short." />);
    expect(screen.getByTestId('page-description').style.minHeight).toBe('');
  });
});
