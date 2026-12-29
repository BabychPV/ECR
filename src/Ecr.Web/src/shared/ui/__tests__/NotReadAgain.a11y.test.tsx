import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { EcrApiError } from '@/api/client';
import { NotReadAgain } from '@/shared/ui/NotReadAgain';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Shell, Themes } from '@/test/__tests__/a11yFixtures';

afterEach(cleanup);

describe('the notice that a page could not be read again (F322)', () => {
  it.each(Themes)('has no blocking violations (%s)', async (scheme) => {
    const error = new EcrApiError({ title: 'Unavailable', status: 503, errorCode: 'ECR-SYS-0503', correlationId: 'c-1' });
    const { container } = render(<Shell colorScheme={scheme}><NotReadAgain error={error} since={Date.now()} onRetry={() => undefined} /></Shell>);

    expect(screen.getAllByRole('alert')).toHaveLength(1);
    const violations = await findViolations(container);
    expect(violations, describeViolations(violations)).toHaveLength(0);
  });
});
