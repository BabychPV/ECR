import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { RegistryDefinitionDto } from '@/api/types';
import { emptyHeaderFieldDraft, headerFieldBody } from '@/features/templates/headerField';
import { testTheme } from '@/test/render';
import { buildSaveRequest, draftRoleEdits, emptyField } from '../definition';
import { FieldRoleCell } from '../FieldRoleCell';
import { headerRoleOptions, registryRoleOptions } from '../fieldRoles';

/**
 * integ-registry-field-roles (human 22.12): the role of a field is chosen by name, only where it fits the type, and goes to the
 * server only when a person changed it. Mutation proof: send `systemRole` for every field - "nothing changed" goes red.
 */
type Field = RegistryDefinitionDto['fields'][number];

function field(id: number, dataType: string, systemRole: string | null): Field {
  return {
    id, code: `F${String(id)}`, nameL10n: { values: { en: 'x' } }, dataType, isRequired: false, isScopeField: false,
    lookupRegistryDefId: null, unitId: null, systemRole,
  } as Field;
}

const definition = { fields: [field(1, 'String', 'substance.code'), field(2, 'String', null)] } as unknown as RegistryDefinitionDto;

afterEach(cleanup);

describe('roles of registry and header fields', () => {
  it('a role is offered only for a type it fits; the current one is always there', () => {
    const values = (options: { value: string }[]) => options.map((option) => option.value);
    expect(values(registryRoleOptions('String', ''))).toEqual(['', 'substance.code', 'nae.code']);
    expect(values(registryRoleOptions('Decimal', ''))).toEqual(['', 'substance.code']);
    expect(values(registryRoleOptions('Date', ''))).toEqual(['']);
    expect(values(registryRoleOptions('Date', 'nae.code'))).toEqual(['', 'nae.code']);
    expect(values(headerRoleOptions('Lookup', ''))).toEqual(['', 'document.facility']);
  });

  it('nothing changed - no role in the request; a moved role - both fields are in it', () => {
    const plain = buildSaveRequest(definition, [], [], 'r', 'en');
    expect(plain.fields.every((item) => !('systemRole' in item))).toBe(true);

    const moved = buildSaveRequest(definition, [], [], 'r', 'en', {}, {}, { 1: '', 2: 'substance.code' });
    expect(moved.fields.map((item) => item.systemRole)).toEqual(['', 'substance.code']);
    expect(draftRoleEdits(moved.fields, definition)).toEqual({ 1: '', 2: 'substance.code' });
    expect(draftRoleEdits(plain.fields, definition)).toEqual({});

    const added = buildSaveRequest(definition, [], [{ ...emptyField(), code: 'A', name: 'A', systemRole: 'nae.code' }], 'r', 'en');
    expect(added.fields.at(-1)).toMatchObject({ id: null, systemRole: 'nae.code' });
  });

  it('the cell of an existing field: a choice when it can be edited, text otherwise', async () => {
    const onChange = vi.fn();
    const { rerender } = render(
      <MantineProvider theme={testTheme}><FieldRoleCell field={field(2, 'String', null)} edited={undefined} onChange={onChange} /></MantineProvider>,
    );
    fireEvent.click(screen.getByRole('textbox', { name: /fieldRoles\.labelFor/ }));
    fireEvent.click(await screen.findByRole('option', { name: /fieldRoles\.substanceCode/ }));
    expect(onChange).toHaveBeenCalledWith(2, 'substance.code');

    rerender(
      <MantineProvider theme={testTheme}><FieldRoleCell field={field(1, 'String', 'substance.code')} edited={undefined} onChange={undefined} /></MantineProvider>,
    );
    expect(screen.queryByRole('textbox')).toBeNull();
    expect(screen.getByText(/fieldRoles\.substanceCode/)).toBeTruthy();
  });

  it('a header field sends its role, and an empty one removes it', () => {
    expect(headerFieldBody({ ...emptyHeaderFieldDraft(1), systemRole: 'document.facility' }).systemRole).toBe('document.facility');
    expect(headerFieldBody(emptyHeaderFieldDraft(1)).systemRole).toBe('');
  });
});
