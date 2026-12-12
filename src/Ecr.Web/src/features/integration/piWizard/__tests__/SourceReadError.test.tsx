import { describe, expect, it, vi } from 'vitest';
import { fireEvent, screen } from '@testing-library/react';
import { EcrApiError } from '@/api/client';
import { renderWithQuery } from '@/test/render';
import { SourceReadError } from '../SourceReadError';

/** 503 `SourceReadGate` (#1137): «зайнято, спробуйте за мить» з кнопкою повтору; самоповтору немає. */
function problem(status: number): EcrApiError {
  return new EcrApiError({ title: 'x', status, errorCode: status === 503 ? 'ECR-INT-0503' : 'ECR-INT-0404', correlationId: 'c-1' } as never);
}

describe('SourceReadError', () => {
  it('503 — попередження «джерело зайняте», повтор лише кнопкою', () => {
    const retry = vi.fn();
    renderWithQuery(<SourceReadError error={problem(503)} onRetry={retry} />);
    expect(document.querySelector('[data-wizard-source-busy]')).not.toBeNull();
    expect(screen.getByText(/piWizard\.sourceBusy/)).toBeTruthy();
    expect(retry).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole('button'));
    expect(retry).toHaveBeenCalledTimes(1);
  });

  it('інша помилка — звичайний ErrorAlert, без «зайнято»', () => {
    renderWithQuery(<SourceReadError error={problem(500)} onRetry={() => undefined} />);
    expect(document.querySelector('[data-wizard-source-busy]')).toBeNull();
    expect(screen.getByRole('alert')).toBeTruthy();
  });
});
