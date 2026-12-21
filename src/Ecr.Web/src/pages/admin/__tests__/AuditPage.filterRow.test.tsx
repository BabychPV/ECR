import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { testTheme } from '@/test/render';
import { t } from '@/shared/i18n';

/**
 * `U-21`: in the log filter rows all fields have the SAME structure.
 *
 * ⛔ What it was. The row is aligned `align="end"`; «By user» and «Row key» had
 * a `description` under the label, «Origin» and «Column» did not. A field with an explanation is
 * taller, so the labels sat at two levels and the row read as shifted. The same
 * defect was in the header («From», «To» - without, «Document» - with an explanation) and the row of
 * the structure changes tab («Entity type» - without, «By user» - with).
 *
 * ⛔ The subject is STRUCTURE, not pixels. A snapshot would catch the font and theme; the structure
 * «label + field, no explanation under the label» is exactly the condition under which the row
 * stands on one line in both themes.
 *
 * ⛔ **Mutation proof.** Put back `description={t('audit.authorHint')}`
 * on any field (in `AuditPage` or `StructureChangesPanel`) - the
 * «no field has an explanation under the label» check of the corresponding tab goes red. Remove
 * `aria-describedby` - «the explanation is reachable from the field» goes red: moving the text
 * from under the label and losing it for the screen reader would be a different defect.
 */
function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      // ⚠ `permissions: []` - the same response goes to `/auth/me` too: without the field `can()` crashed as soon as the request
      // arrived (A1-02: lazy date fields extended the test exactly enough for it to arrive).
      new Response(JSON.stringify({ items: [], nextCursor: null, totalCount: null, permissions: [] }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
    ),
  );
}

function show(search: string): HTMLElement {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[`/admin/audit${search}`]}>
        <QueryClientProvider client={client}>
          <AuditPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  ).container;
}

/** All input field wrappers on screen, except hidden ones (`display: none`). */
function visibleFields(root: HTMLElement): HTMLElement[] {
  return [...root.querySelectorAll<HTMLElement>('.mantine-InputWrapper-root')].filter(
    (field) => field.style.display !== 'none',
  );
}

/**
 * The VISIBLE structure of a field: there is a label and NO explanation in the flow between the label and the field.
 *
 * ⚠ An explanation outside the flow (`position: absolute`, `readerOnlyDescription`)
 * adds no height - it is for the screen reader, and it is what gives the field `aria-describedby`.
 */
function shape(field: HTMLElement): string {
  const label = field.querySelector('.mantine-InputWrapper-label')?.textContent ?? '∅';
  const description = field.querySelector<HTMLElement>('.mantine-InputWrapper-description');
  const inFlow = description !== null && description.style.position !== 'absolute';

  return `${label}:${inFlow ? 'з поясненням' : 'підпис+поле'}`;
}

/**
 * The text referenced by the `aria-describedby` of the field with this label.
 *
 * ⛔ Not decoration: the first version of the fix set its own `aria-describedby`,
 * and Mantine silently overwrote it with its own `undefined` - this very helper is what
 * caught it.
 */
function describedBy(label: string): string {
  const input = screen.getByLabelText(label);
  const ids = (input.getAttribute('aria-describedby') ?? '').split(/\s+/).filter(Boolean);

  return ids.map((id) => document.getElementById(id)?.textContent ?? '').join(' ');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 60_000;

describe('U-21: ряди фільтрів журналу стоять на одній лінії', () => {
  it(
    'журнал комірок: жодне поле не має пояснення під підписом',
    async () => {
      mockFetch();
      const root = show('?from=2026-01-01&to=2026-01-08');

      await screen.findByLabelText(t('audit.author'), {}, { timeout: 30_000 });
      // A1-02: date fields are lazy (`DateOnlyField`); the row is measured when they are already in place.
      await screen.findByLabelText(t('audit.from'), {}, { timeout: 30_000 });

      const shapes = visibleFields(root).map(shape);

      // ⚠ First - that the fields were found at all: an empty list would pass the
      // check below and prove nothing.
      expect(shapes.length).toBeGreaterThanOrEqual(7);
      expect(shapes.filter((s) => !s.endsWith('підпис+поле'))).toStrictEqual([]);
    },
    SlowEnvTimeout,
  );

  it(
    'журнал комірок: пояснення досяжне з поля, до якого воно належить',
    async () => {
      mockFetch();
      show('?from=2026-01-01&to=2026-01-08');

      await screen.findByLabelText(t('audit.author'), {}, { timeout: 30_000 });

      expect(describedBy(t('audit.author'))).toBe(t('audit.authorHint'));
      expect(describedBy(t('audit.rowKey'))).toBe(t('audit.cellHint'));
      expect(describedBy(t('audit.columnDefId'))).toBe(t('audit.cellHint'));
      expect(describedBy(t('audit.document'))).toBe(t('audit.documentHint'));

      // ⚠ The visible text is under the row, and hidden from the screen reader: it already
      // received it through the field, so it need not be read twice.
      const hints = document.querySelector<HTMLElement>('[data-filter-hints="true"]');
      expect(hints?.getAttribute('aria-hidden')).toBe('true');
      expect(hints?.textContent).toContain(t('audit.cellHint'));
    },
    SlowEnvTimeout,
  );

  it(
    'структурні зміни: та сама будова ряду і те саме пояснення',
    async () => {
      mockFetch();
      const root = show('?view=structure&from=2026-01-01&to=2026-01-08');

      await screen.findByLabelText(t('audit.author'), {}, { timeout: 30_000 });
      // A1-02: date fields are lazy (`DateOnlyField`); the row is measured when they are already in place.
      await screen.findByLabelText(t('audit.from'), {}, { timeout: 30_000 });

      const shapes = visibleFields(root).map(shape);

      expect(shapes.length).toBeGreaterThanOrEqual(4);
      expect(shapes.filter((s) => !s.endsWith('підпис+поле'))).toStrictEqual([]);
      expect(describedBy(t('audit.author'))).toBe(t('audit.authorHint'));
    },
    SlowEnvTimeout,
  );
});
