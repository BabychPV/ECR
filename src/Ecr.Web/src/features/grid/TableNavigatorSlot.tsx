import { lazy, Suspense, type JSX } from 'react';
import { t } from '@/shared/i18n';
import { tableName, type TableNavigatorProps } from './tableNavigatorParts';
import './tableNavigator.css';
import { loadTwice } from '@/shared/ui/partFailures';

const load = () => import('./TableNavigator');

/** The panel in its place and of its width, empty: what stands while its content is being loaded. */
function EmptyPanel({ id, hidden = false }: TableNavigatorProps): JSX.Element {
  return <nav id={id} className="ecr-tnav" aria-label={t('grid.tree.label')} hidden={hidden} aria-busy="true" data-testid="table-navigator" />;
}

/** The content could not be loaded, twice: the names alone, so that a person still gets to every table of the sheet. */
function PlainList({ id, items, hidden = false, selectedTableInstanceId, onSelect }: TableNavigatorProps): JSX.Element {
  return (
    <nav id={id} className="ecr-tnav" aria-label={t('grid.tree.label')} hidden={hidden} data-testid="table-navigator">
      {items.map(({ table }) => (
        <button
          key={table.tableInstanceId}
          type="button"
          className="ecr-tnav-item"
          aria-current={table.tableInstanceId === selectedTableInstanceId}
          onClick={() => {
            onSelect(table.tableInstanceId);
          }}
        >
          <span className="ecr-tnav-name">{tableName(table)}</span>
        </button>
      ))}
    </nav>
  );
}

// ⛔ Grid chunk budget (PSS-20): the list stands beside the table and is asked for with the workspace, before the rows are.
const Panel = lazy(() =>
  loadTwice(load).then(
    (module) => ({ default: module.TableNavigator }),
    () => ({ default: PlainList }),
  ),
);

/** The list of the tables of a sheet (`TableNavigator`). */
export function TableNavigator(props: TableNavigatorProps): JSX.Element {
  return (
    <Suspense fallback={<EmptyPanel {...props} />}>
      <Panel {...props} />
    </Suspense>
  );
}
