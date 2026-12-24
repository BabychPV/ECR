import type { ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { MantineProvider } from '@mantine/core';
import type { PermitTypeColumn } from '../src/features/permits/api/types';
import { permitColumns } from '../src/features/permits/list/PermitsListColumns';
import { makePermit } from '../src/features/permits/list/__tests__/permitFixture';
import { HeaderFieldsTable } from '../src/features/permits/typeEditor/header/HeaderFieldsTable';
import { DataTable } from '../src/shared/ui/DataTable';
import { MemoryRouter } from 'react-router-dom';
import '../src/features/permits/typeEditor/header/headerEditor.css';

/** Parts of screens with made-up data, drawn by the browser of a spec (`import('/e2e/scenes.tsx')`): for what only a real layout shows. */
const role = (code: string, name: string) => ({ code, name, dataType: 'String', required: false });
const field = (code: string, name: string, over: Partial<PermitTypeColumn> = {}): PermitTypeColumn => ({
  code, nameL10n: { en: name }, dataType: 'String', required: false, key: false, group: null, order: 1, choices: null, listRegistryCode: null, listScope: null,
  precision: null, scale: null, siblingTableCode: null, systemRole: null, unitId: null, ...over,
});

const scenes: Readonly<Record<string, () => ReactNode>> = {
  /** As wide as the page leaves it: 440 px beside the open inspector at 1366, 790 px without it. */
  usedAs: () => (
    <>
      {[440, 790].map((width) => (
        <div key={width} style={{ width, marginBottom: 16 }}>
          <HeaderFieldsTable
            columns={[
              field('Rep_300', 'Goes to the quarterly report', { dataType: 'Bool', systemRole: 'r1' }),
              field('Closed_On', 'Closed on', { dataType: 'Date', systemRole: 'r2' }),
              field('Note', 'Note'),
            ]}
            roles={[role('r1', 'Column of the quarterly report'), role('r2', 'Actual end date')]}
            selectedCode={width === 440 ? 'Note' : null}
            compact={width === 440}
            isNew={() => true}
            onSelect={() => undefined}
            onChangeRole={() => undefined}
          />
        </div>
      ))}
    </>
  ),
  /** The list of permits, 1070 px at 1366 beside the open menu. */
  permits: () => (
    <MemoryRouter>
      <div style={{ width: 1070 }}>
        <DataTable
          caption="Permits"
          columns={permitColumns(() => undefined)}
          rows={[makePermit(1, { rowCount: 46, tableCount: 3, usedInDocumentCount: 12, updatedByDisplayName: 'Aleksandra Konstantinopolskaya' }), makePermit(2, { rowCount: 12345, tableCount: 12, number: 'PRM-000-2026-000002' })]}
          rowKey={(item) => String(item.id)}
        />
      </div>
    </MemoryRouter>
  ),
};

export function show(name: string): void {
  const root = document.createElement('div');
  document.body.replaceChildren(root);
  createRoot(root).render(<MantineProvider>{scenes[name]?.()}</MantineProvider>);
}
