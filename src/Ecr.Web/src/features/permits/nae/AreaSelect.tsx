import type { JSX } from 'react';
import { Select } from '@mantine/core';
import { codeOf, useRegistryChoice } from '@/features/registries/rc812/useRegistryChoice';
import { SystemRegistryRole, systemRegistryCode, useSystemRegistryCodes } from '@/features/registries/systemRegistryCodes';
import { t } from '@/shared/i18n';

export interface AreaSelectProps {
  readonly label: string;
  readonly value: string;
  readonly onChange: (code: string) => void;
  readonly description?: string | undefined;
  readonly error?: string | JSX.Element | undefined;
  /** Attribute for e2e/tests on the select itself. */
  readonly 'data-nae-area'?: string | undefined;
}

/**
 * District choice from a list. The empty option - "no district". A value that is not in the registry (data from the times when the district
 * was entered as text) stays visible as a separate option, so the form does not silently replace it.
 */
export function AreaSelect({ label, value, onChange, description, error, ...rest }: AreaSelectProps): JSX.Element {
  // The "Air permit areas" registry (Offshore / Onshore): the NAE node district is chosen from it, not typed (human 04.11).
  // ✎ no-hardcode-templates PR9: by the `air.area` role — the code is given by the server.
  const systemCodes = useSystemRegistryCodes();
  const areas = useRegistryChoice(systemRegistryCode(systemCodes.data, SystemRegistryRole.AirArea), null, value, codeOf);
  const listed = areas.options;
  const data = [
    { value: '', label: t('permits.nae.manual.areaNone') },
    ...listed,
    ...(value !== '' && !listed.some((option) => option.value === value) ? [{ value, label: value }] : []),
  ];

  return (
    <Select
      allowDeselect={false}
      label={label}
      description={description}
      error={error}
      value={value}
      data={[...data, ...areas.part]}
      disabled={areas.all.isPending}
      onChange={(next) => {
        if (next === null) return;
        areas.keep(next);
        onChange(next);
      }}
      {...areas.search}
      {...rest}
    />
  );
}