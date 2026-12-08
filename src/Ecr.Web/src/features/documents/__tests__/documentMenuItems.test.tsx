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

  // ⛔ Мутаційний доказ: прибери `if (next === signature) return;` у `publishDocumentMenuItems` — читач будиться на КОЖНУ
  // публікацію тих самих пунктів (коло «хост → рядок дій → хост», CI 48158453094).
  it('ті самі видимі пункти (нові елементи) читача не будять; змінений пункт — будить, і читач бере свіжі елементи', () => {
    let renders = 0;
    function Counting(): JSX.Element {
      renders += 1;
      const items = useDocumentMenuItems();
      return <div data-testid="counted">{items}</div>;
    }
    render(<Counting />);
    act(() => publishDocumentMenuItems([<button key="h" type="button" disabled={false}>History</button>]));
    const afterFirst = renders;

    for (let i = 0; i < 5; i += 1) {
      act(() => publishDocumentMenuItems([<button key="h" type="button" disabled={false} onClick={() => undefined}>History</button>]));
    }
    expect(renders).toBe(afterFirst);

    act(() => publishDocumentMenuItems([<button key="h" type="button" disabled>History</button>]));
    expect(renders).toBe(afterFirst + 1);
    expect(screen.getByTestId('counted').querySelector('button')?.disabled).toBe(true);
    act(() => publishDocumentMenuItems(null));
  });
});
