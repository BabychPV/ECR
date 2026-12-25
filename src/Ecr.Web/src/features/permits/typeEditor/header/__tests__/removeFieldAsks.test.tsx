import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithQuery } from '@/test/render';
import { column, permitType } from '../../__tests__/fixtures';
import { draftOf, type TypeDraft } from '../../draftModel';
import { TypeEditorContext, type TypeEditorApi } from '../../editorContext';
import { HeaderPanel } from '../HeaderPanel';

/** A tester's finding: «Remove field…» promised a question by its «…» and removed the field at once. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => [key, ...Object.values(params ?? {})].join(' '),
}));

afterEach(cleanup);

/** Two made-up types never published: a plain field, and one the system uses. */
const plain = permitType({ status: 'Draft', version: 0, headerFields: [column('Ref'), column('Remark', { nameL10n: { en: 'Remark of the shift' } })] });
const used = permitType({ status: 'Draft', version: 0, headerFields: [column('Place', { nameL10n: { en: 'Place of work' }, systemRole: 'permit.location' }), column('Ref')] });

it.each([
  ['a field without a role', plain, 'Remark', 'Remark of the shift', false],
  ['a field the system uses', used, 'Place', 'Place of work', true],
] as const)('%s: the question names it and what goes with it, Cancel keeps it, the button removes it', async (_, type, code, name, hasRole) => {
  const user = userEvent.setup();
  let draft: TypeDraft = draftOf(type);
  const apply = vi.fn((change: (now: TypeDraft) => TypeDraft) => { draft = change(draft); });
  const onSelect = vi.fn();
  const api = { code: type.code, type, draft, editable: true, apply } as unknown as TypeEditorApi;
  renderWithQuery(
    <TypeEditorContext.Provider value={api}>
      <HeaderPanel editable selectedCode={code} onSelect={onSelect} adding={null} onAdding={vi.fn()} />
    </TypeEditorContext.Provider>,
  );
  const remove = screen.getByRole('button', { name: 'permits.editor.header.inspector.remove' });

  await user.click(remove);
  expect(apply).not.toHaveBeenCalled();
  const asked = await screen.findByRole('dialog');
  expect(asked.textContent).toContain(name);
  expect(asked.textContent?.includes('permits.editor.header.remove.role')).toBe(hasRole);
  await user.click(within(asked).getByRole('button', { name: 'common.cancel' }));
  expect(apply).not.toHaveBeenCalled();

  await user.click(remove);
  await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'permits.editor.header.remove.verb' }));
  expect(draft.headerFields.map((field) => field.code)).toEqual(['Ref']);
  expect(onSelect).toHaveBeenCalledWith(null);
});
