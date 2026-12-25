import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ListPartNote } from '../ListPartNote';
import { listPartOption, listPartText } from '../listPart';

describe('a list that is a part', () => {
  it('says nothing about a whole list', () => {
    render(
      <MantineProvider>
        <ListPartNote part={null} />
        <ListPartNote part={undefined} />
      </MantineProvider>,
    );

    expect(screen.queryByRole('note')).toBeNull();
    expect(listPartOption(null)).toEqual([]);
  });

  it('names the shown and the total, or that there are more', () => {
    expect(listPartText({ shown: 50, total: 120 })).toContain('common.listPart');
    expect(listPartText({ shown: 50, total: 120 })).not.toContain('common.listPartNarrow');
    expect(listPartText({ shown: 50, total: null })).toContain('common.shownSoFar');
  });

  it('is a note under a list and an item of a select that cannot be chosen', () => {
    render(
      <MantineProvider>
        <ListPartNote part={{ shown: 50, total: 120 }} narrow />
      </MantineProvider>,
    );

    expect(screen.getByRole('note').textContent).toContain('common.listPartNarrow');
    const [option] = listPartOption({ shown: 50, total: null });
    expect(option?.disabled).toBe(true);
    expect(option?.label).toContain('common.listPartNarrow');
  });
});
