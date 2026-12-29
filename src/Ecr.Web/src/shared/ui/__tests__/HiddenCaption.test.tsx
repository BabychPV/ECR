import { describe, expect, it } from 'vitest';
import { screen } from '@testing-library/react';
import { VisuallyHidden } from '@mantine/core';
import { renderWithMantine } from '@/test/render';
import { HiddenCaption } from '../HiddenCaption';

describe('HiddenCaption', () => {
  it('names the table by a text with the styles of Mantine', () => {
    renderWithMantine(
      <>
        <table>
          <HiddenCaption>Projects</HiddenCaption>
        </table>
        <VisuallyHidden data-testid="sample">x</VisuallyHidden>
      </>,
    );
    expect(screen.getByRole('table', { name: 'Projects' })).toBeTruthy();
    expect(screen.getByText('Projects').className).toBe(screen.getByTestId('sample').className);
  });
});
