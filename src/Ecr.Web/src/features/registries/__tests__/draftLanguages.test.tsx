import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { RegistryDefinitionDto, SaveRegistryDefinitionDto } from '@/api/types';
import { RegistryFieldForm } from '../RegistryFieldForm';
import { buildSaveRequest, emptyField, isFieldComplete, type FieldDraft } from '../definition';
import { draftNewFields } from '../registryDraft';

/**
 * A draft is written in the language the screen is shown in, but it is one draft: a save in another language must send back what the first
 * one wrote, because the server stores the request as it comes.
 *
 * Mutations: leave `otherNames` out of `draftNewFields` - red "both names"; send the other names without the shown one - red "both names";
 * ask for a name in the shown language again - red "nothing typed".
 */
const Definition = { id: 1, code: 'REG', fields: [], relations: [], rules: [], mappings: [] } as unknown as RegistryDefinitionDto;

type Draft = Parameters<typeof draftNewFields>[0];
const reopened = (request: SaveRegistryDefinitionDto): Draft => request as unknown as Draft;

const inEnglish: FieldDraft = { ...emptyField(), code: 'NOTE', name: 'Remark' };
const savedInEnglish = () => reopened(buildSaveRequest(Definition, [], [inEnglish], 'reason', 'en'));
const names = (fields: readonly FieldDraft[], language: string) =>
  buildSaveRequest(Definition, [], fields, 'reason', language).fields[0]?.nameL10n;

describe('a new field in a draft that is continued in another language', () => {
  it('keeps both names', () => {
    const [field] = draftNewFields(savedInEnglish(), 'ru');

    expect(field?.name).toBe('');
    expect(names([{ ...field!, name: 'Second' }], 'ru')).toEqual({ values: { en: 'Remark', ru: 'Second' } });
  });

  it('can be saved with nothing typed: the first name stays, and the form shows it', () => {
    const [field] = draftNewFields(savedInEnglish(), 'ru');

    expect(isFieldComplete(field!)).toBe(true);
    expect(names([field!], 'ru')).toEqual({ values: { en: 'Remark' } });

    render(
      <MantineProvider>
        <RegistryFieldForm
          definition={Definition}
          draft={field!}
          index={0}
          otherNew={[field!]}
          canEdit
          mayBeRequired
          registryOptions={[]}
          unitOptions={[]}
          onChange={() => undefined}
          onRemove={() => undefined}
        />
      </MantineProvider>,
    );
    expect(screen.queryByText(/registries\.fieldForm\.errName/)).toBeNull();
    expect(screen.getByPlaceholderText('Remark')).toBeDefined();
  });

  it('control: a name that was corrected or cleared in its own language is not the old one', () => {
    const [field] = draftNewFields(savedInEnglish(), 'en');

    expect(names([{ ...field!, name: 'Corrected' }], 'en')).toEqual({ values: { en: 'Corrected' } });
    expect(isFieldComplete({ ...field!, name: ' ' })).toBe(false);
  });
});
