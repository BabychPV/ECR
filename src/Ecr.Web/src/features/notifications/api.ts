import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * Notification channel. ⛔ There is no secret here and never will be — only `hasSecret`.
 *
 * ⚠ `transportFromConfiguration` — `true` for email: the server, port, TLS and
 * sender address are set by the application settings, and the channel has no
 * fields for them (decision 2026-09-20). The screen must say this in words, not leave an
 * empty place.
 *
 * ⚠ `transportConfigured` — whether the channel has anything to deliver with: email — whether the process
 * SMTP is configured (empty `Smtp:Host` → `false`), Teams — the same as `hasSecret`.
 */
export type NotificationChannel = components['schemas']['NotificationChannelView'];
/** What the channel actually stores: recipients and signature. */
export type NotificationChannelSettings = components['schemas']['NotificationChannelSettings'];
/**
 * What `POST`/`PUT` accepts. ⛔ `host`/`port`/`useTls`/`from` are named in the schema
 * exactly so that they are rejected: `422 ECR-REQ-0422`
 * (`notificationChannelTransportFromConfiguration`). Do not send.
 */
export type NotificationChannelSettingsInput = components['schemas']['NotificationChannelSettingsInput'];
type CreateNotificationChannelBody = components['schemas']['CreateNotificationChannelRequest'];
type UpdateNotificationChannelBody = components['schemas']['UpdateNotificationChannelRequest'];
/** `ok: false` — the channel's answer, not a request error; `messageKey` — the catalog key, if the reason is known. */
type NotificationTestResult = components['schemas']['NotificationTestResult'];

/*
 * ⛔ Addresses are written out in full, not assembled from a helper — the same technique
 * as `features/units/api.ts`: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…`
 * with the method next to it.
 *
 * ⚠ The `/admin/notifications` screen (decision 2.3 of directive №15) does NOT exist yet — the module
 * has a single consumer for now, its own test. This is said deliberately: a comment that
 * promises a nonexistent screen costs more than a missing one.
 */

function json(body: unknown): RequestInit {
  return { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) };
}

/**
 * React Query cache key for {@link listNotificationChannels}.
 *
 * ⛔ A single shared key, not one definition per consumer: `ChannelsPanel`,
 * `RulesMatrixPanel` and anyone else who reads the channel list must
 * invalidate EXACTLY the same cache entry the others read. Before the fix
 * `ChannelsPanel` read and invalidated `['notification-channels']`, while
 * `RulesMatrixPanel` used its own `['notifications', 'channels']`: a different CONTENT of the
 * key means a different React Query cache entry (matching by array content, not
 * by reference, does not help here — the content was different). A channel mutation in
 * `ChannelsPanel` (create/edit/delete) invalidated only its own
 * entry, and `RulesMatrixPanel` stayed with old data until something else
 * forced a remount (for example, `F5`).
 */
export const NotificationChannelsKey = ['notifications', 'channels'] as const;

export function listNotificationChannels(): Promise<NotificationChannel[]> {
  return apiFetch<NotificationChannel[]>('/api/v1/notifications/channels');
}

export function createNotificationChannel(body: CreateNotificationChannelBody): Promise<NotificationChannel> {
  return apiFetch<NotificationChannel>('/api/v1/notifications/channels', { method: 'POST', ...json(body) });
}

export function updateNotificationChannel(
  id: number,
  body: UpdateNotificationChannelBody,
): Promise<NotificationChannel> {
  return apiFetch<NotificationChannel>(`/api/v1/notifications/channels/${id}`, { method: 'PUT', ...json(body) });
}

/** Deletes the channel together with its rules; the delivery log stays. */
export function deleteNotificationChannel(id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/notifications/channels/${id}`, { method: 'DELETE' });
}

/**
 * Replaces the secret (SMTP password or Teams webhook URL); `null` — removes it.
 * A disallowed webhook host gives `422 ECR-REQ-0422` (`webhookUrlNotAllowed`).
 */
export function replaceNotificationChannelSecret(id: number, secret: string | null): Promise<NotificationChannel> {
  return apiFetch<NotificationChannel>(`/api/v1/notifications/channels/${id}/secret`, {
    method: 'PUT',
    ...json({ secret }),
  });
}

export function testNotificationChannel(id: number): Promise<NotificationTestResult> {
  return apiFetch<NotificationTestResult>(`/api/v1/notifications/channels/${id}/test`, { method: 'POST' });
}

/** A cell of the "event × channel" matrix. */
export type NotificationRule = components['schemas']['NotificationRuleView'];
/** `eventKinds` — ALL event kinds; a cell without a rule is empty, not absent. */
export type NotificationRuleMatrix = components['schemas']['NotificationRuleMatrix'];
/** A delivery log row. ⛔ Neither a secret nor the message body is here. */
export type NotificationDelivery = components['schemas']['NotificationDeliveryView'];
export type NotificationDeliveryPage = components['schemas']['PagedResultOfNotificationDeliveryView'];

/**
 * React Query cache key for {@link getNotificationRules}.
 *
 * ⚠ Shared for the same reason as {@link NotificationChannelsKey}: the rules matrix and the
 * templates panel (`NotificationTemplatesPanel`, "who receives") read the same matrix, and saving the
 * matrix must refresh exactly the cache entry from which the templates panel takes its recipients.
 */
export const NotificationRulesKey = ['notifications', 'rules'] as const;

export function getNotificationRules(): Promise<NotificationRuleMatrix> {
  return apiFetch<NotificationRuleMatrix>('/api/v1/notifications/rules');
}

/**
 * Replaces the matrix entirely: a cell that is not in `rules` disappears.
 * Idempotent — the same matrix twice gives the same state.
 */
export function replaceNotificationRules(rules: NotificationRule[]): Promise<NotificationRuleMatrix> {
  return apiFetch<NotificationRuleMatrix>('/api/v1/notifications/rules', { method: 'PUT', ...json({ rules }) });
}

/** Outcome of a delivery attempt — exactly the values of the server enum. */
type NotificationDeliveryStatus = NonNullable<NotificationDelivery['status']>;

/** Optional log narrowing; a field without a value means "any". */
interface NotificationDeliveryFilter {
  channelId?: number;
  status?: NotificationDeliveryStatus;
}

/**
 * Delivery log, newest first; `limit` — 1..200.
 * Filters narrow the REQUEST: the page stays full, not trimmed after the selection.
 * An unknown `status` is rejected by the server with `422 ECR-REQ-0422`, rather than silently showing everything.
 */
export function listNotificationDeliveries(
  limit = 50,
  cursor: string | null = null,
  filter: NotificationDeliveryFilter = {},
): Promise<NotificationDeliveryPage> {
  return apiFetch<NotificationDeliveryPage>(
    `/api/v1/notifications/deliveries?limit=${String(limit)}` +
      (cursor === null ? '' : `&cursor=${encodeURIComponent(cursor)}`) +
      (filter.channelId === undefined ? '' : `&channelId=${String(filter.channelId)}`) +
      (filter.status === undefined ? '' : `&status=${encodeURIComponent(filter.status)}`),
  );
}

/**
 * SMTP settings set by the administrator (`D-263`). ⛔ There is no password here and never will be — only `hasPassword`.
 * `source` says where the transport currently comes from: `database`, `configuration` (process, `Smtp:*`) or `none`.
 */
export type SmtpSettings = components['schemas']['SmtpSettingsView'];
/** What `PUT` accepts. An empty `password` — do not change the stored one. */
export type SmtpSettingsInput = components['schemas']['SmtpSettingsInput'];

/** React Query cache key for the SMTP settings. */
export const SmtpSettingsKey = ['notifications', 'smtp'] as const;

export function getSmtpSettings(): Promise<SmtpSettings> {
  return apiFetch<SmtpSettings>('/api/v1/notifications/smtp');
}

export function saveSmtpSettings(body: SmtpSettingsInput): Promise<SmtpSettings> {
  return apiFetch<SmtpSettings>('/api/v1/notifications/smtp', { method: 'PUT', ...json(body) });
}

/** A test email to `to` via the effective settings; `ok: false` — an answer, not a request error. */
export function testSmtpSettings(to: string): Promise<NotificationTestResult> {
  return apiFetch<NotificationTestResult>('/api/v1/notifications/smtp/test', { method: 'POST', ...json({ to }) });
}

/** A row of the administrative catalog list: the reference and the language value as is in the database (`null` — none). */
export type UiStringRawRow = components['schemas']['UiStringRawRow'];
type UiStringListResponse = components['schemas']['UiStringListResponse'];
type UiStringRevisionResponse = components['schemas']['UiStringRevisionResponse'];
type SetUiStringRequest = components['schemas']['SetUiStringRequest'];

/**
 * Cache key of the raw language list. ⚠ The `['ui-strings']` prefix is the same one that invalidates the
 * strings editor (`UiStringsPage`): editing a template there and here is one and the same catalog string.
 */
export const notificationTemplateStringsKey = (lang: string) => ['ui-strings', 'raw', lang] as const;

/**
 * Language strings WITHOUT substitution by the default language (`System.ManageLocalization`).
 *
 * ⛔ Not the catalog `GET /ui-strings/{lang}`: there a missing translation is already replaced by English and
 * looks like a translation — a template that has no Kazakh version would show as "filled in".
 */
export function listUiStringsRaw(lang: string): Promise<UiStringListResponse> {
  return apiFetch<UiStringListResponse>(`/api/v1/ui-strings?lang=${encodeURIComponent(lang)}`);
}

/**
 * Writes the notification template text (a catalog string). An empty value for a translation language means "remove the
 * translation" (the message will go in the default language). Placeholders that do not match the reference are
 * rejected by the server with `422` (`placeholderMismatch`).
 *
 * ⚠ The `Private` scope: notification templates are seen only by someone who is signed in (`D-114`).
 */
export function setNotificationTemplateString(
  lang: string,
  key: string,
  value: string,
): Promise<UiStringRevisionResponse> {
  return apiFetch<UiStringRevisionResponse>(`/api/v1/ui-strings/${encodeURIComponent(lang)}/${encodeURIComponent(key)}`, {
    method: 'PUT',
    ...json({ value, scope: 'Private' } satisfies SetUiStringRequest),
  });
}
