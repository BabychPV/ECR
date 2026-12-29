import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import type { JSX } from 'react';
import { MemoryRouter } from 'react-router-dom';
import { Checkbox, MantineProvider, TextInput } from '@mantine/core';
import { FilterBar, FilterInline, FilterRow } from '@/shared/ui/FilterBar';
import { testTheme } from '@/test/render';

/**
 * `FilterRow` / `FilterInline` - one structure of the filter row across the whole application.
 *
 * ⛔ The alignment condition itself is checked: the row puts the bottom edges of the fields on
 * one line (`align-items: flex-end`), and the `FilterInline` box has EXACTLY
 * the height of its row's field - then the checkbox sits on the field's middle line, not
 * on its floor ("Late edits only", "Clear filters", "Unresolved only" -
 * live stand, 2026-10-06). A height that does not match the field is exactly that
 * defect, so it is compared with the height `controls.css` gives a field of `xs` and `sm`
 * (`--ecr-ctl-height`); in the browser it is measured by `e2e/filterRowGeometry.spec.ts`.
 */

function show(node: JSX.Element): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/list?q=x']}>{node}</MemoryRouter>
    </MantineProvider>,
  );
}

/** The height of the `FilterInline` box that contains the node. */
function inlineHeight(node: HTMLElement): string {
  const box = node.closest<HTMLElement>('[data-filter-inline]');
  expect(box, 'вузол не в FilterInline').not.toBeNull();

  return box?.style.height ?? '';
}

afterEach(cleanup);

describe('FilterRow', () => {
  it('ряд вирівнює за нижньою межею, коробка FilterInline — висотою поля xs', () => {
    show(
      <FilterRow data-testid="row">
        <TextInput size="xs" label="Rule" />
        <FilterInline>
          <Checkbox label="Unresolved only" />
        </FilterInline>
      </FilterRow>,
    );

    const row = screen.getByTestId('row');
    expect(row.style.getPropertyValue('--group-align')).toBe('flex-end');
    expect(row.getAttribute('data-filter-row')).toBe('xs');
    expect(inlineHeight(screen.getByLabelText('Unresolved only'))).toBe('var(--ecr-ctl-height)');
  });

  it('висота коробки йде за розміром ряду (md), а не стала', () => {
    show(
      <FilterRow size="md">
        <TextInput size="md" label="Job id" />
        <FilterInline>
          <Checkbox label="Only my jobs" />
        </FilterInline>
      </FilterRow>,
    );

    expect(inlineHeight(screen.getByLabelText('Only my jobs'))).toContain('2.625rem');
  });

  it('кнопка скидання FilterBar стоїть у коробці висотою поля його ряду (sm)', () => {
    show(<FilterBar search={{ label: 'Search' }} clearLabel="Clear filters" />);

    expect(inlineHeight(screen.getByRole('button', { name: 'Clear filters' }))).toBe('var(--ecr-ctl-height)');
  });
});
