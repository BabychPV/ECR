import { Fragment, useMemo, type JSX, type ReactNode } from 'react';
import { Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { localized } from '@/shared/i18n/localized';
import { methodologyDerivedInputs } from './api';

/**
 * Name of an input column for the script editor: we take `nameL10n` from the "Read by the script" list
 * (`derived-inputs`) by the field code. The same query key as in the requirements panel — the cache is shared, there is no second request.
 * Columns the script does not read are not in the list: there is no name for them, we show only the code.
 */
export function useInputColumnNames(methodologyId: number, versionId: number): ReadonlyMap<string, string> {
  const derived = useQuery({
    queryKey: queryKeys.methodologies.derivedInputs(versionId),
    queryFn: () => methodologyDerivedInputs(methodologyId, versionId),
  });

  return useMemo(() => {
    const names = new Map<string, string>();
    for (const field of derived.data?.fields ?? []) {
      const name = localized(field.nameL10n);
      if (name.length > 0 && name !== field.fieldCode) names.set(field.fieldCode, name);
    }

    return names;
  }, [derived.data]);
}

/**
 * A code is one long word to the browser and holds its column wide: let it break after an underscore (the text itself stays as
 * it is, so copying and searching are unchanged).
 */
function breakableCode(code: string): ReactNode {
  return code.split(/(?<=_)/).map((part, index) => (
    <Fragment key={index}>
      {index > 0 && <wbr />}
      {part}
    </Fragment>
  ));
}

/**
 * ✎ fx-live-leftovers-2 (AC-2): the script field shows the column name (`nameL10n`), the code in small type beside it; without a name (no column with such
 * a code or an older server) — only the code, as before.
 */
export function InputColumnLabel({ code, name }: { code: string; name?: string | undefined }): JSX.Element {
  if (name === undefined || name.length === 0 || name === code) return <>{breakableCode(code)}</>;

  return (
    <>
      {name}{' '}
      <Text span size="xs" c="dimmed">
        ({breakableCode(code)})
      </Text>
    </>
  );
}
