import { act, render, screen } from '@testing-library/react';
import type { JSX } from 'react';
import { describe, expect, it } from 'vitest';
import { publishDocumentMenuItems, useDocumentMenuItems } from '../documentMenuItems';

/**
 * ✎ perf-live-doc96 (бюджет D-132): пункти «More» лінивого хоста доходять до рядка дій через сховище; хост пішов — пунктів немає.
 * Мутація: `publishDocumentMenuItems` не будить слухачів → червоний (пункт не з'являється).
 */
function Reader(): JSX.Element {
  const items = useDocumentMenuItems();
  return <div data-testid="items">{items}</div>;
}

describe('documentMenuItems', () => {
  it('опубліковані пункти видно читачеві; null — порожньо', () => {
    render(<Reader />);
    expect(screen.getByTestId('items').textContent).toBe('');

    act(() => publishDocumentMenuItems([<span key="a">History</span>, null, <span key="b">Delete</span>]));
    expect(screen.getByTestId('items').textContent).toBe('HistoryDelete');

    act(() => publishDocumentMenuItems(null));
    expect(screen.getByTestId('items').textContent).toBe('');
  });
});
