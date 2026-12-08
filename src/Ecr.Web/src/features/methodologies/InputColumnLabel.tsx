import { useMemo, type JSX } from 'react';
import { Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { localized } from '@/shared/i18n/localized';
import { methodologyDerivedInputs } from './api';

/**
 * Назва вхідної колонки для редактора скрипту: беремо `nameL10n` з переліку «Read by the script»
 * (`derived-inputs`) за кодом поля. Той самий ключ запиту, що й у панелі вимог, — кеш спільний, другого запиту немає.
 * Колонки, яких скрипт не читає, у переліку немає: для них назви нема, показуємо лише код.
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
 * ✎ fx-live-leftovers-2 (AC-2): поле скрипта — назвою колонки (`nameL10n`), код дрібно поруч; без назви (колонки з таким
 * кодом немає або старіший сервер) — лише код, як доти.
 */
export function InputColumnLabel({ code, name }: { code: string; name?: string | undefined }): JSX.Element {
  if (name === undefined || name.length === 0 || name === code) return <>{code}</>;

  return (
    <>
      {name}{' '}
      <Text span size="xs" c="dimmed">
        ({code})
      </Text>
    </>
  );
}
