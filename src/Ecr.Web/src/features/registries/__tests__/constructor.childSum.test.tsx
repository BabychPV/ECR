import { useState, type JSX } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { chooseOption } from '@/test/mantineSelect';
import { RegistryRules } from '../RegistryConstructor';
import { emptyRule, isComplete, type RuleDraft, type SumForms } from '../definition';
import { draftRules } from '../registryDraft';

const text = (en: string) => ({ values: { en } });
const field = (code: string, dataType: string, lookupRegistryDefId: number | null = null) => ({ code, dataType, lookupRegistryDefId, nameL10n: text(code) });
const Part = { id: 2, code: 'PART', nameL10n: text('Parts'), fields: [field('PARENT', 'Lookup', 1), field('SHARE', 'Decimal'), field('NOTE', 'String')] };
// Points at the registry of the rule too, but is not a part of it.
const Mention = { id: 3, code: 'MENTION', nameL10n: text('Mentions'), fields: [field('ABOUT', 'Lookup', 1), field('AMOUNT', 'Decimal')] };
const relation = (kind: string, fieldCode: string) => ({ kind, fieldCode, targetRegistryDefId: 1, targetRegistryCode: 'WHOLE', linkKind: null, linkCount: null });
let registries: readonly { readonly code: string }[] = [Part, Mention];

vi.mock('@/api/client', async (original) => ({
  ...(await original<typeof import('@/api/client')>()),
  apiFetch: vi.fn((path: string) => {
    if (path === '/api/v1/registries') return Promise.resolve(registries);
    if (path === '/api/v1/registries/PART/definition') return Promise.resolve({ ...Part, relations: [relation('Composition', 'PARENT')] });
    if (path === '/api/v1/registries/MENTION/definition') return Promise.resolve({ ...Mention, relations: [relation('Cascade', 'ABOUT')] });
    return Promise.reject(new Error(`unexpected ${path}`));
  }),
}));

/**
 * The server writes the condition of a "sum of children" rule from its parameters (`RegistryRuleCompiler.PrepareAsync`), so a condition typed
 * by hand was replaced without a word. The screen shows it read-only and offers the number that people do change.
 *
 * Mutations: make the condition editable again - red "read-only"; send the typed `0,75` as it is - red "tolerance";
 * drop the tolerance from `isComplete` - red "not a number"; treat every rule as made from parameters - red "own condition";
 * offer every registry that points here - red "only the parts"; take the values out of the condition - red "lost".
 */
const ChildSum: RuleDraft = {
  ...emptyRule('Expression'),
  id: 7,
  code: 'SUM',
  expression: "ABS(REGSUM('PART', ROW.PARENT = THIS, ROW.SHARE) - 100) <= 0.5 OR REGCOUNT('PART', ROW.PARENT = THIS) = 0",
  severity: 'Warning',
  parametersJson: '{"template":"childSum","child":"PART","field":"SHARE","target":100,"tolerance":0.5}',
};

let current: RuleDraft;

/** What the server says the limit of an incomplete sum is read of. */
const Read = { child: 'PART', field: 'SHARE', target: '100' };

function Stand({ rule, canEdit = true, limitOf = null }: {
  readonly rule: RuleDraft;
  readonly canEdit?: boolean;
  readonly limitOf?: typeof Read | null;
}): JSX.Element {
  const [shown, setShown] = useState(rule);
  const [forms, setForms] = useState<SumForms>({});
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false } } }));
  current = shown;

  return (
    <QueryClientProvider client={client}>
      <MantineProvider>
        <RegistryRules
          rules={[shown]}
          sums={{ registryId: 1, limitOf, forms, onChange: (index, values) => setForms(values === null ? {} : { [index]: values }) }}
          canEdit={canEdit}
          onChange={(_, next) => setShown(next)}
          onAdd={() => undefined}
        />
      </MantineProvider>
    </QueryClientProvider>
  );
}

const expression = (): HTMLInputElement => screen.getByRole('textbox', { name: /registries\.expression/ });
const tolerance = (): HTMLInputElement => screen.getByRole('textbox', { name: /registries\.rules\.tolerance/ });
const parameters = (): unknown => JSON.parse(current.parametersJson ?? 'null');

describe('a rule made from its parameters', () => {
  it('shows the condition read-only and says why', () => {
    render(<Stand rule={ChildSum} />);

    expect(expression().readOnly).toBe(true);
    expect(expression().value).toBe(ChildSum.expression);
    expect(screen.getByText(/registries\.rules\.fromParameters/)).toBeDefined();
  });

  it('writes the tolerance into the parameters as the server reads it, and leaves the others', () => {
    render(<Stand rule={ChildSum} />);
    expect(tolerance().value).toBe('0.5');
    fireEvent.change(tolerance(), { target: { value: '0,75' } });

    expect(parameters()).toEqual({ template: 'childSum', child: 'PART', field: 'SHARE', target: 100, tolerance: '0.75' });
    expect(current.expression).toBe(ChildSum.expression);
    expect(isComplete(current)).toBe(true);
  });

  it.each(['', 'abc', '-1', '1,234'])('does not let "%s" be saved: not a number the server would read the same way', (typed) => {
    render(<Stand rule={ChildSum} />);
    fireEvent.change(tolerance(), { target: { value: typed } });

    expect(tolerance().value).toBe(typed);
    expect(isComplete(current)).toBe(false);
    expect(screen.getByText(/registries\.rules\.badTolerance/)).toBeDefined();
  });

  it('counts a missing tolerance as zero, as the server does', () => {
    render(<Stand rule={{ ...ChildSum, parametersJson: '{"template":"childSum","child":"PART","field":"SHARE","target":100}' }} />);

    expect(tolerance().value).toBe('0');
    expect(isComplete(current)).toBe(true);
  });

  it('offers nothing to change without the right to edit', () => {
    render(<Stand rule={ChildSum} canEdit={false} />);

    expect(expression().disabled).toBe(true);
    expect(tolerance().disabled).toBe(true);
    expect(screen.getByText(/registries\.rules\.fromParametersRead/)).toBeDefined();
  });

  it.each([null, '{"field":"SHARE"}', 'not json'])('control: a rule with its own condition stays editable (%s)', (parametersJson) => {
    render(<Stand rule={{ ...ChildSum, parametersJson }} />);
    fireEvent.change(expression(), { target: { value: '[SHARE] > 0' } });

    expect(current.expression).toBe('[SHARE] > 0');
    expect(screen.queryByRole('textbox', { name: /registries\.rules\.tolerance/ })).toBeNull();
  });
});

/**
 * Mutations: take the field out - red "writes"; keep `''` in the parameters - red "empty"; drop the limit from `isComplete` - red "does not let".
 */
describe('the sum below which the parts are probably incomplete', () => {
  const limit = (): HTMLInputElement => screen.getByRole('textbox', { name: /registries\.rules\.incompleteBelow/ });

  it.each<readonly [string, RuleDraft, typeof Read | null]>([
    ['no sum of the registry', ChildSum, null],
    ['another target', { ...ChildSum, parametersJson: ChildSum.parametersJson!.replace('100', '1') }, Read],
    ['another field', { ...ChildSum, parametersJson: ChildSum.parametersJson!.replace('SHARE', 'AMOUNT') }, Read],
  ])('is not offered where nothing reads it: %s, and a stored one stays', (_, rule, limitOf) => {
    const kept = { ...rule, parametersJson: rule.parametersJson!.replace('0.5', '0.5,"incompleteBelow":0.9') };
    render(<Stand rule={kept} limitOf={limitOf} />);

    expect(screen.queryByRole('textbox', { name: /registries\.rules\.incompleteBelow/ })).toBeNull();
    fireEvent.change(tolerance(), { target: { value: '0.75' } });
    expect(parameters()).toMatchObject({ tolerance: '0.75', incompleteBelow: 0.9 });
    expect(isComplete(current)).toBe(true);
  });

  it('is shown without the hint when it stops the save, although nothing reads it', () => {
    render(<Stand rule={{ ...ChildSum, parametersJson: ChildSum.parametersJson!.replace('100', '1').replace('0.5', '0.5,"incompleteBelow":90') }} />);

    expect(isComplete(current)).toBe(false);
    expect(limit().value).toBe('90');
    expect(screen.getByText(/registries\.rules\.badIncompleteBelow/)).toBeDefined();
    expect(screen.queryByText(/registries\.rules\.incompleteBelowHint/)).toBeNull();
  });

  it('writes the limit into the parameters, and an empty field takes it out again', () => {
    render(<Stand rule={ChildSum} limitOf={Read} />);
    expect(limit().value).toBe('');
    fireEvent.change(limit(), { target: { value: '92,5' } });

    expect(parameters()).toEqual({ template: 'childSum', child: 'PART', field: 'SHARE', target: 100, tolerance: 0.5, incompleteBelow: '92.5' });
    expect(isComplete(current)).toBe(true);

    fireEvent.change(limit(), { target: { value: '' } });
    expect(parameters()).toEqual(JSON.parse(ChildSum.parametersJson!));
    expect(isComplete(current)).toBe(true);
  });

  it.each(['abc', '0', '-1', '100', '101'])('does not let "%s" be saved and says the bounds', (typed) => {
    render(<Stand rule={ChildSum} limitOf={Read} />);
    fireEvent.change(limit(), { target: { value: typed } });

    expect(isComplete(current)).toBe(false);
    expect(screen.getByText(/registries\.rules\.badIncompleteBelow/)).toBeDefined();
  });

  it('control: offers nothing to change without the right to edit', () => {
    render(<Stand rule={ChildSum} limitOf={Read} canEdit={false} />);

    expect(limit().disabled).toBe(true);
  });
});

describe('a draft from before the parameters were sent back', () => {
  const published = { ...ChildSum, id: 7, messageL10n: text('sum'), parametersJson: ChildSum.parametersJson ?? null };
  const restored = (expression: string) =>
    draftRules({ rules: [{ ...published, expression, parametersJson: null }] } as unknown as Parameters<typeof draftRules>[0], 'en', [published])[0]?.parametersJson;

  it('has those of the rule in force, as the server will, if the condition is the same', () => {
    expect(restored(ChildSum.expression)).toBe(ChildSum.parametersJson);
    expect(restored('[SHARE] > 0')).toBeNull();
  });
});

describe('choosing what a rule adds up', () => {
  const chooser = () => screen.getByRole('button', { name: /registries\.rules\.chooseSum/ });
  const box = (key: string): HTMLInputElement => screen.getByRole('textbox', { name: new RegExp(`registries\\.rules\\.${key}⟧$`) });
  const apply = (): HTMLButtonElement => screen.getByRole('button', { name: /registries\.rules\.setSum/ });

  it('says that a rule has lost its parameters, and does not guess them from the condition', async () => {
    render(<Stand rule={{ ...ChildSum, parametersJson: null }} />);
    expect(screen.getByText(/registries\.rules\.lostParameters/)).toBeDefined();
    fireEvent.click(chooser());

    await screen.findByRole('textbox', { name: /registries\.rules\.child⟧$/ });
    expect(['child', 'childField', 'target', 'tolerance'].map((key) => box(key).value)).toEqual(['', '', '', '']);
    expect(apply().disabled).toBe(true);
  });

  it('control: another condition has lost nothing', () => {
    render(<Stand rule={{ ...ChildSum, parametersJson: null, expression: '[SHARE] > 0' }} />);

    expect(screen.queryByText(/registries\.rules\.lostParameters/)).toBeNull();
  });

  it('a new rule gets its parameters from the definitions and can be saved without a condition', async () => {
    render(<Stand rule={{ ...emptyRule('Expression'), code: 'SUM', message: 'Correct the shares.' }} />);
    fireEvent.click(chooser());
    await screen.findByRole('textbox', { name: /registries\.rules\.child⟧$/ });
    await chooseOption(box('child'), /PART/);
    await chooseOption(box('childField'), /SHARE/);
    fireEvent.change(box('target'), { target: { value: '100' } });
    fireEvent.change(box('tolerance'), { target: { value: '0,5' } });
    fireEvent.click(apply());

    expect(parameters()).toEqual({ template: 'childSum', child: 'PART', field: 'SHARE', target: '100', tolerance: '0.5' });
    expect(isComplete(current)).toBe(true);
    expect(expression().readOnly).toBe(true);
  });

  it('offers only the parts of the registry and only their numbers', async () => {
    render(<Stand rule={{ ...emptyRule('Expression'), code: 'SUM' }} />);
    fireEvent.click(chooser());
    fireEvent.click(await screen.findByRole('textbox', { name: /registries\.rules\.child⟧$/ }));
    expect((await screen.findAllByRole('option')).map((option) => option.textContent)).toEqual(['Parts (PART)']);
    fireEvent.click(screen.getByRole('option', { name: /PART/ }));
    fireEvent.click(box('childField'));

    expect(await screen.findByRole('option', { name: /SHARE/ })).toBeDefined();
    expect(screen.queryByRole('option', { name: /NOTE/ })).toBeNull();
  });

  it('says what to do when no registry is a part of this one', async () => {
    registries = [Mention];
    render(<Stand rule={{ ...emptyRule('Expression'), code: 'SUM' }} />);
    fireEvent.click(chooser());

    expect(await screen.findByText(/registries\.rules\.noPartsHint/)).toBeDefined();
    registries = [Part, Mention];
  });
});
