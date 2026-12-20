import type { JSX } from 'react';
import type { TemplateVersionSummary } from '@/api/types';
import { formatTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import './ctor.css';

type TemplateVersionStatus = TemplateVersionSummary['status'];

const Stages: readonly TemplateVersionStatus[] = ['Draft', 'Published', 'Deprecated'];

// ⚠ Keys as literals: the catalog guard (`EndpointCoverageTests`) sees only them.
const stageLabel = (status: TemplateVersionStatus): string =>
  status === 'Draft'
    ? t('status.version.Draft')
    : status === 'Published'
      ? t('status.version.Published')
      : t('status.version.Deprecated');

/**
 * The context line of the constructor header (`UI-36`, mockup `editor-head` → `eh-ctx`):
 * the version state, a `Stepper` Draft → Published → Deprecated and the save state in words.
 *
 * ⚠ "Saved HH:MM" is the time of the last SUCCESSFUL write in this session, not
 * an invented one: there is no autosave in the constructor (every form is written by its own
 * button), and the server does not return the version's last change time in the list. Until the
 * first write there is no line at all.
 */
export function VersionStateLine({
  status,
  presentationRevision,
  savedAt,
}: {
  readonly status: TemplateVersionStatus | undefined;
  readonly presentationRevision: number | undefined;
  readonly savedAt: Date | null;
}): JSX.Element | null {
  if (status === undefined && presentationRevision === undefined && savedAt === null) return null;
  const current = status === undefined ? -1 : Stages.indexOf(status);

  return (
    <div className="ecr-ctor-ctx" data-testid="ctor-state">
      {status !== undefined && (
        <>
          <StatusBadge kind="version" state={status} />
          <span
            className="ecr-ctor-stepper"
            role="img"
            aria-label={t('ctor.stepper', {
              state: stageLabel(status),
              no: current + 1,
              total: Stages.length,
            })}
          >
            {Stages.map((stage, index) => (
              <i key={stage} data-done={index <= current} />
            ))}
          </span>
        </>
      )}
      {/* ⚠ Лічильник правок презентаційного шару (кнопка «Appearance» на колонці:
          підпис, порядок, формат, видимість — `ФВ-7.2`). Раніше тут стояло голе `r0`. */}
      {presentationRevision !== undefined && (
        <span data-presentation-revision>{t('version.presentationRevision', { revision: presentationRevision })}</span>
      )}
      {savedAt !== null && (
        <span role="status" data-testid="ctor-saved">
          {t('ctor.saved', { time: formatTime(savedAt, { hour: '2-digit', minute: '2-digit' }) })}
        </span>
      )}
    </div>
  );
}
