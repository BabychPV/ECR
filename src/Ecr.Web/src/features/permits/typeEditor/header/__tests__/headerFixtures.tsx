import { useState, type JSX } from 'react';
import { vi } from 'vitest';
import { withForms } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import type { PermitTypeColumn } from '../../../api/types';
import { HeaderEditor, type HeaderEditorProps } from '../HeaderEditor';
import type { HeaderRoleDef, HeaderRoleGroup } from '../headerRoles';

/*
 * Invented data only. The role names and sentences below are fixtures of the tests, written like the real texts
 * the screen receives through props; the screen's own texts come from the real seed file.
 */
export const Texts: Record<string, string> = {
  'fx.role.alpha': 'Permit number',
  'fx.role.beta': 'Actual end date',
  'fx.role.gamma': 'Issue date',
  'fx.role.delta': 'Location',
  'fx.role.col1': 'Column One',
  'fx.role.col2': 'Column Two',
  'fx.group.cols': 'Fixed flag columns ({used} of {total} used)',
  'fx.group.note': 'Only for these existing columns.',
  'fx.impact.beta1': 'After publishing, the validity periods of all {count} permits come from the new field.',
  'fx.impact.beta2': 'Results that depend on these periods are marked “out of date”.',
  'fx.impact.col': 'The report column of the same name shows the new field.',
};

export const Roles: readonly HeaderRoleDef[] = [
  { code: 'r.alpha', name: Texts['fx.role.alpha']!, dataType: 'String', required: true },
  { code: 'r.beta', name: Texts['fx.role.beta']!, dataType: 'Date', required: true, impact: (count) => [fakeT('fx.impact.beta1', { count }), fakeT('fx.impact.beta2', { count })] },
  { code: 'r.gamma', name: Texts['fx.role.gamma']!, dataType: 'Date', required: false },
  { code: 'r.delta', name: Texts['fx.role.delta']!, dataType: 'String', required: false },
  { code: 'r.col1', name: Texts['fx.role.col1']!, dataType: 'Bool', required: false, group: 'cols', impact: (count) => [fakeT('fx.impact.col', { count })] },
  { code: 'r.col2', name: Texts['fx.role.col2']!, dataType: 'Bool', required: false, group: 'cols', impact: (count) => [fakeT('fx.impact.col', { count })] },
];

export const Groups: readonly HeaderRoleGroup[] = [{ code: 'cols', title: (used, total) => fakeT('fx.group.cols', { used, total }), note: Texts['fx.group.note'] }];

export function field(code: string, name: string, dataType: string, over: Partial<PermitTypeColumn> = {}): PermitTypeColumn {
  return {
    code,
    nameL10n: { en: name },
    dataType,
    required: false,
    key: false,
    group: null,
    order: 1,
    choices: null,
    listRegistryCode: null,
    listScope: null,
    precision: null,
    scale: null,
    siblingTableCode: null,
    systemRole: null,
    unitId: null,
    ...over,
  };
}

/** Nine invented fields as in the approved wireframe. */
export function nineFields(): PermitTypeColumn[] {
  return [
    field('Ref_No', 'Reference number', 'String', { key: true, required: true, systemRole: 'r.alpha' }),
    field('Place', 'Place', 'String', { systemRole: 'r.delta' }),
    field('Issued', 'Issued on', 'Date', { systemRole: 'r.gamma' }),
    field('Closed', 'Closed on', 'Date', { systemRole: 'r.beta' }),
    field('Extended', 'Extended until', 'Date'),
    field('Note', 'Contact note', 'String', { required: true }),
    field('Rep_A', 'Goes to report A', 'Bool', { systemRole: 'r.col1' }),
    field('Rep_B', 'Goes to report B', 'Bool', { systemRole: 'r.col2' }),
    field('Rep_New', 'Goes to the new report', 'Bool'),
  ];
}

/** What the published version had: each role on the field that holds it in `nineFields`. */
export const Published: Record<string, string> = {
  'r.alpha': 'Ref_No',
  'r.beta': 'Closed',
  'r.gamma': 'Issued',
  'r.delta': 'Place',
  'r.col1': 'Rep_A',
  'r.col2': 'Rep_B',
};

export function manyFields(count: number): PermitTypeColumn[] {
  const kinds = ['String', 'Date', 'Bool', 'Int'];
  return Array.from({ length: count }, (_, index) =>
    field(`F_${index + 1}`, `Invented field number ${index + 1}`, kinds[index % kinds.length]!, index === 0 ? { key: true, required: true } : {}),
  );
}

/** The real texts of the seed plus the fixtures above, as the project's `t`. */
export function fakeT(key: string, params?: Record<string, string | number>): string {
  const text = Texts[key] ?? Catalog[key] ?? `⟦${key}⟧`;
  return withForms(text, params ?? {}, 'en').replace(/\{(\w+)\}/g, (match, name: string) => (params !== undefined && name in params ? String(params[name]) : match));
}

export interface HarnessProps extends Partial<Omit<HeaderEditorProps, 'columns' | 'onChange'>> {
  readonly initial: PermitTypeColumn[];
  readonly onChanged?: ((next: PermitTypeColumn[]) => void) | undefined;
}

/** A host that keeps the list, as the real owner of the draft does. */
export function Harness({ initial, onChanged, ...rest }: HarnessProps): JSX.Element {
  const [columns, setColumns] = useState(initial);
  const [selected, setSelected] = useState<string | null>(rest.selectedCode ?? null);
  return (
    <HeaderEditor
      roles={Roles}
      groups={Groups}
      publishedRoles={Published}
      permitCount={42}
      {...rest}
      columns={columns}
      selectedCode={selected}
      onSelect={setSelected}
      onChange={(next) => {
        setColumns(next);
        onChanged?.(next);
      }}
    />
  );
}

export const noop = vi.fn();
