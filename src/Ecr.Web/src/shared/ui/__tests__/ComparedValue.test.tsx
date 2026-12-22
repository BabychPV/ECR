import { describe, expect, it } from 'vitest';
import { screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithMantine } from '@/test/render';
import { ComparedValue, sentenceWithValues } from '../ComparedValue';

const Long = 'Remark on the measured value '.repeat(11).trim();

describe('ComparedValue: a value is never cut so that it reads as another one', () => {
  it('a number of any length of the storage is shown whole, without an ellipsis', () => {
    renderWithMantine(<ComparedValue text="-123456789012345678.1234567890123456" />);

    expect(screen.getByText('-123456789012345678.1234567890123456').hasAttribute('data-short')).toBe(true);
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('a long text ends with an ellipsis, has the full text in the tooltip and opens by the keyboard', async () => {
    renderWithMantine(<ComparedValue text={Long} against="short" />);

    const value = screen.getByRole('button');
    expect(value.textContent?.endsWith('…')).toBe(true);
    expect(Long.startsWith((value.textContent ?? '').slice(0, -1))).toBe(true);
    expect(value.getAttribute('title')).toBe(Long);
    expect(value.getAttribute('aria-expanded')).toBe('false');

    await userEvent.tab();
    expect(document.activeElement).toBe(value);
    await userEvent.keyboard('{Enter}');
    expect(value.textContent).toBe(Long);
    expect(value.getAttribute('aria-expanded')).toBe('true');
  });

  it('two long texts with the same beginning are both shown in full: shortened they would look equal', () => {
    renderWithMantine(
      <>
        <ComparedValue text={`${Long} A`} against={`${Long} B`} />
        <ComparedValue text={`${Long} B`} against={`${Long} A`} />
      </>,
    );

    expect(screen.queryByRole('button')).toBeNull();
    expect(screen.getByText(`${Long} A`)).toBeTruthy();
    expect(screen.getByText(`${Long} B`)).toBeTruthy();
  });

  it('the order of the values in a sentence is up to the language', () => {
    renderWithMantine(<p>{sentenceWithValues(([yours, theirs]) => `theirs ${theirs}, yours ${yours}.`, ['22', '11'])}</p>);

    expect(screen.getByText((_, node) => node?.tagName === 'P' && node.textContent === 'theirs 11, yours 22.')).toBeTruthy();
  });
});
