import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import { renderWithMantine } from '@/test/render';
import { DataTable } from '@/shared/ui/DataTable/DataTable';

/**
 * ✎ DOCUX (UI review 27.11): on Projects a visible caption «Projects» stood under the table — the same name as in the page
 * heading, it read like a forgotten row. `captionHidden` keeps `<caption>` for the screen reader (table name) but hides it from the screen.
 */
afterEach(() => cleanup());

function mount(captionHidden?: boolean): void {
  renderWithMantine(
    <DataTable<{ id: string }>
      caption="Projects"
      captionHidden={captionHidden}
      columns={[{ key: 'id', label: 'Id' }]}
      rows={[{ id: 'a' }]}
      rowKey={(row) => row.id}
    />,
  );
}

describe('DataTable: підпис таблиці', () => {
  it('captionHidden — підпис є для читалки (назва таблиці), але візуально прихований', () => {
    mount(true);
    expect(screen.getByRole('table', { name: 'Projects' })).toBeTruthy();
    expect(document.querySelector('caption')?.classList.contains('mantine-visually-hidden')).toBe(true);
  });

  it('за замовчуванням підпис видимий, як і доти', () => {
    mount();
    expect(document.querySelector('caption')?.classList.contains('mantine-visually-hidden')).toBe(false);
  });
});
