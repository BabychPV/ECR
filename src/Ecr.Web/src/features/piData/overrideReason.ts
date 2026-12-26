import { cellChangeReasonText } from '@/features/audit/cellChangeReason';
import { t } from '@/shared/i18n';

/** What the server writes as the reason when it marks numbers of people itself (`CreateCellBindingsHandler.ManualReason`). */
const EnteredBeforeBinding = 'Entered before the cell was bound to PI';

/** The same for a field mapping made into a binding (`ConvertLegacyMapsHandler.ManualReason`). */
const KeptOnConversion = 'Kept on conversion from field mapping to PI binding';

/** The reason of a manual value for reading: the text of a person as it is, that of the system in the language of the reader. */
export function overrideReasonText(reason: string): string {
  switch (reason) {
    case EnteredBeforeBinding:
      return t('cellSource.reasonBeforeBinding');
    case KeptOnConversion:
      return t('cellSource.reasonKeptOnConversion');
    default:
      return cellChangeReasonText(reason) ?? reason;
  }
}

/** The reason a person starts from when changing a manual value: that of a person. The sentence of the system is not theirs to save. */
export function reasonToEdit(reason: string): string {
  return overrideReasonText(reason) === reason ? reason : '';
}
