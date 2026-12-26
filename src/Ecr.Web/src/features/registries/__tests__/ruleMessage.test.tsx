import type { JSX } from 'react';
import { useState } from 'react';
import { describe, expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { RegistryDefinitionDto } from '@/api/types';
import { RegistryRules } from '../RegistryConstructor';
import { buildSaveRequest, emptyRule, isComplete, type RuleDraft } from '../definition';
import { draftRules } from '../registryDraft';

/**
 * What a rule says is the only thing the person who breaks it sees. The screen had no field for it, so a rule made here said nothing.
 *
 * Mutations: take the field out of the form - red "typed"; do not ask a new rule for a message - red "not ready"; ask an old rule for it -
 * red "control"; leave `otherMessages` out of `draftRules` - red "another language".
 */
const Definition = { id: 1, code: 'REG', fields: [], relations: [], rules: [], mappings: [] } as unknown as RegistryDefinitionDto;
const New: RuleDraft = { ...emptyRule('Expression'), code: 'POSITIVE', expression: '[VALUE] > 0' };

let current: RuleDraft;

function Stand({ rule, canEdit = true }: { readonly rule: RuleDraft; readonly canEdit?: boolean }): JSX.Element {
  const [shown, setShown] = useState(rule);
  current = shown;

  return (
    <MantineProvider>
      <RegistryRules rules={[shown]} canEdit={canEdit} onChange={(_, next) => setShown(next)} onAdd={() => undefined} />
    </MantineProvider>
  );
}

const message = (): HTMLInputElement => screen.getByRole('textbox', { name: /registries\.rules\.message⟧/ });
const sent = (rule: RuleDraft, language = 'en') => buildSaveRequest(Definition, [rule], [], 'reason', language).rules[0]?.messageL10n;

describe('the message of a rule', () => {
  it('is typed on the screen and goes with the rule', () => {
    render(<Stand rule={New} />);
    fireEvent.change(message(), { target: { value: 'The value is zero. Enter a value above zero.' } });

    expect(sent(current)).toEqual({ values: { en: 'The value is zero. Enter a value above zero.' } });
    expect(isComplete(current)).toBe(true);
  });

  it('a new rule without one is not ready, and the form says so at the message, not at the condition', () => {
    render(<Stand rule={New} />);

    expect(isComplete(current)).toBe(false);
    expect(screen.getByText(/registries\.rules\.messageRequired/)).toBeDefined();
    expect(screen.queryByText(/registries\.ruleIncomplete/)).toBeNull();
  });

  it('control: a rule that was saved without one can still be saved, and nobody edits it without the right', () => {
    render(<Stand rule={{ ...New, id: 7 }} canEdit={false} />);

    expect(isComplete(current)).toBe(true);
    expect(message().disabled).toBe(true);
    expect(screen.queryByText(/registries\.rules\.messageRequired/)).toBeNull();
  });

  it('stays in a draft that is continued in another language', () => {
    const draft = buildSaveRequest(Definition, [{ ...New, message: 'Enter a value.' }], [], 'reason', 'en') as unknown as Parameters<typeof draftRules>[0];
    const [rule] = draftRules(draft, 'ru', []);

    expect(isComplete(rule!)).toBe(true);
    expect(sent(rule!, 'ru')).toEqual({ values: { en: 'Enter a value.' } });
    expect(sent({ ...rule!, message: 'Second' }, 'ru')).toEqual({ values: { en: 'Enter a value.', ru: 'Second' } });
  });
});
