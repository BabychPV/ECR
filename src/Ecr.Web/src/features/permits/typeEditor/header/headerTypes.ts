import { ColumnDataTypes } from '../draftModel';
import { dataTypeLabel } from '../labels';

/** Types of a header field: all but the link - a permit has no list of its own in the header (as on the server). */
export function headerTypeOptions(): { value: string; label: string }[] {
  return ColumnDataTypes.filter((type) => type !== 'Lookup').map((type) => ({ value: type, label: dataTypeLabel(type) }));
}
