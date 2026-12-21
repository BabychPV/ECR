import { describe, it, expect } from 'vitest';
import { consistencyFindingText } from '@/features/consistency/consistencyFindingText';

/**
 * ✎ fx-live-leftovers AC-3 (integ-row-label-messages): a ROW_INPUTS_COMPLETE_NO_RESULT finding recorded before the server
 * fix carries in `row` a person's row key (GUID, 32 hex) — the screen does not show it (the mark "added by a user"), while the row number
 * from the server and the short template code stay as is. Mutation: remove `humanRowKeyParams` — the text has 32 hex again.
 */
const Guid = 'f9f64b62a1c24d8e9b7a0c3d5e6f7a8b';

const envelope = (row: string): string =>
  JSON.stringify({ k: 'consistency.finding.ROW_INPUTS_COMPLETE_NO_RESULT', p: { documentId: '96', period: '202601', table: 'T1', row, methodology: 'M' } });

describe('consistencyFindingText: ключ рядка', () => {
  it('GUID рядка людини не потрапляє в текст', () => {
    const { text } = consistencyFindingText(envelope(Guid));

    expect(text).not.toContain(Guid);
    expect(text).toContain('row=⟦row.addedByUser⟧');
  });

  it('номер від сервера й код шаблону — без змін', () => {
    expect(consistencyFindingText(envelope('3')).text).toContain('row=3');
    expect(consistencyFindingText(envelope('LTD-A02')).text).toContain('row=LTD-A02');
  });
});
