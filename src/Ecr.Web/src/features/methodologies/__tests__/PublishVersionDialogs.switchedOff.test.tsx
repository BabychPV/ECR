import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { MethodologyPublicationDiff } from '@/api/types';
import { formatPeriodKey } from '@/shared/format';
import { testTheme } from '@/test/render';
import { PublishVersionDialogs } from '../PublishVersionDialogs';

/** fx-binding-change-marks-months: a binding added switched off - which one, because of which months, and where to switch it on. */
function show(switchedOffBindings: MethodologyPublicationDiff['switchedOffBindings']): void {
  const diff: MethodologyPublicationDiff = {
    methodologyVersionId: 50,
    previousVersionId: null,
    numeric: { before: 'Strict', after: 'Strict', isChanged: false },
    calendar: { before: 'Actual', after: 'Actual', isChanged: false },
    changes: [],
    warnings: [],
    switchedOffBindings,
  } as MethodologyPublicationDiff;
  const nothing = (): void => undefined;
  render(
    <MantineProvider theme={testTheme}>
      <PublishVersionDialogs
        methodologyId={5}
        publishing={null}
        publishReason=""
        publishEffectiveFrom=""
        publishDiff={diff}
        publishLoading={false}
        isPending={false}
        onReason={nothing}
        onEffectiveFrom={nothing}
        onClosePublishing={nothing}
        onCloseDiff={nothing}
        onPublish={nothing}
      />
    </MantineProvider>,
  );
}

const Binding = {
  outputCode: 'OUT_A', tableCode: 'T1', columnCode: 'C1', inUse: false, monthCount: 30, examples: '',
  months: [{ documentId: 100, periodKey: 209901 }],
};

describe('PublishVersionDialogs: bindings added switched off', () => {
  it('links to the months and to the bindings, and says how many months are not listed', async () => {
    show([Binding]);

    expect(await screen.findByText('⟦methodologies.switchedOffApproved (output=OUT_A, column=T1.C1, count=30)⟧')).toBeTruthy();
    const month = screen.getByRole('link', { name: `⟦methodologies.switchedOffMonth (document=100, period=${formatPeriodKey(209901)})⟧` });
    expect(month.getAttribute('href')).toBe('/documents/100?periodKey=209901');
    expect(screen.getByText('⟦methodologies.switchedOffMore (count=29)⟧')).toBeTruthy();
    expect(screen.getByRole('link', { name: '⟦methodologies.switchedOffOpenBindings⟧' }).getAttribute('href')).toBe(
      '/admin/methodologies/5/versions',
    );
  });

  it('a sheet in use is not called approved', async () => {
    show([{ ...Binding, inUse: true, monthCount: 1 }]);
    expect(await screen.findByText('⟦methodologies.switchedOffInUse (output=OUT_A, column=T1.C1, count=1)⟧')).toBeTruthy();
    expect(screen.queryByText(/switchedOffMore/)).toBeNull();
  });

  it('an answer without the field (an older server) shows the result as before', async () => {
    show(undefined);
    expect(await screen.findByText('⟦methodologies.diffChanges⟧')).toBeTruthy();
    expect(screen.queryByTestId('publish-switched-off')).toBeNull();
  });
});
