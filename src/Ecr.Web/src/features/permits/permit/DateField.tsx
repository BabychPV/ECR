import { Suspense, type JSX } from 'react';
import { Input, Skeleton } from '@mantine/core';
import { lazyPart } from '@/shared/ui/lazyPart';

// Date field — `@mantine/dates` together with its styles, only via `import()` (route budget, D-132; D15-09: not the native `type="date"`).
const DateOnlyInput = lazyPart(async () => ({
  default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput,
}));

export interface DateFieldProps {
  readonly label: string;
  /** `yyyy-MM-dd`; empty — no date. */
  readonly value: string;
  readonly onChange: (value: string) => void;
  readonly description?: string | undefined;
  readonly error?: string | undefined;
  readonly required?: boolean | undefined;
  readonly disabled?: boolean | undefined;
}

/**
 * Business date field of the permit screen forms: the value is a `yyyy-MM-dd` string, as the server returns and accepts it.
 * `DateOnlyInput` knows neither errors nor `required`, so the asterisk goes into the label and the refusal into a line under the field.
 *
 * ⛔ The skeleton, while the dates chunk loads, has `role="status"`: `aria-label` on a bare `div` is axe serious
 * `aria-prohibited-attr` (PA-U-10, unstable: caught only in the window between the first render and the chunk).
 */
export function DateField({ label, value, onChange, description, error, required, disabled }: DateFieldProps): JSX.Element {
  const shown = required === true ? `${label} *` : label;

  return (
    <div>
      <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" role="status" aria-label={label} />}>
        {disabled === true ? (
          <Input.Wrapper label={shown}>
            <Input readOnly value={value} />
          </Input.Wrapper>
        ) : (
          <DateOnlyInput label={shown} description={description} value={value} onChange={onChange} />
        )}
      </Suspense>
      {error !== undefined && <Input.Error mt="xs">{error}</Input.Error>}
    </div>
  );
}
