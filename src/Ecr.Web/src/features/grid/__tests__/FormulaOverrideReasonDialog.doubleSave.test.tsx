import { useState, type JSX } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { fireEvent, screen } from '@testing-library/react';
import { renderKeepMounted } from '@/test/closedDialogProbe';
import FormulaOverrideReasonDialog from '../FormulaOverrideReasonDialog';

/**
 * B149: the reason for a manual value (D-461): "Save" hands over the reason exactly once (probe: CLOSED, base 826f654e4).
 *
 * The dialog itself sends no request: it hands the reason to the grid (`onSave`), and the grid (`DocumentGrid`) removes it from the tree with
 * the same click (`setOverrideRequest(null)` -> `{overrideRequest !== null && …}`). React state in a discrete event is
 * applied synchronously, so the second click of a double click lands on an already detached button.
 *
 * The test holds this: if the owner left the dialog in the tree, the second click would hand over the reason again, so it goes red.
 */

describe('B149: FormulaOverrideReasonDialog — причина віддається один раз', () => {
  it('подвійний клік «Save»: onSave один раз, діалог знято з дерева', () => {
    const onSave = vi.fn();

    function Host(): JSX.Element | null {
      const [open, setOpen] = useState(true);

      return open ? (
        <FormulaOverrideReasonDialog
          count={1}
          initialReason=""
          onSave={(reason) => {
            setOpen(false);
            onSave(reason);
          }}
          onCancel={() => setOpen(false)}
        />
      ) : null;
    }

    renderKeepMounted(<Host />);
    fireEvent.change(screen.getByRole('textbox'), { target: { value: 'Meter replaced, value from the act' } });
    const save = document.querySelector<HTMLButtonElement>('[data-formula-override-save]');
    if (save === null) throw new Error('кнопки «Save» немає');

    fireEvent.click(save);
    fireEvent.click(save);

    expect(save.isConnected).toBe(false);
    expect(onSave).toHaveBeenCalledTimes(1);
    expect(onSave).toHaveBeenCalledWith('Meter replaced, value from the act');
  });
});
