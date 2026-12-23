import type { RefTestStatus, UpdateRefTestNotificationSettingsInput } from '../../../../../graphql/generated';

type State = { status: RefTestStatus; isAnonymized?: boolean };
type NotificationState = State & { invitationSent: boolean; resultsSent: boolean };

export function configurationAvailable(record: State): boolean {
  return !record.isAnonymized && ['PENDING', 'PENDING_APPROVAL', 'REJECTED', 'EXPIRED'].includes(record.status);
}

export function notificationFields(record: NotificationState) {
  const invitations = !record.isAnonymized && record.status === 'PENDING' && !record.invitationSent;
  const results = !record.isAnonymized && record.status !== 'EXPIRED' && !record.resultsSent;
  return { invitations, results, available: invitations || results };
}

type Settings = Pick<UpdateRefTestNotificationSettingsInput, 'sendInvitationsAutomatically' | 'sendResultsAutomatically'>;

export function notificationChanges(current: Settings, draft: Settings, fields: ReturnType<typeof notificationFields>) {
  const changes: Settings = {};
  const invitations = draft.sendInvitationsAutomatically;
  const results = draft.sendResultsAutomatically;
  if (fields.invitations && typeof invitations === 'boolean' && invitations !== current.sendInvitationsAutomatically) {
    changes.sendInvitationsAutomatically = invitations;
  }
  if (fields.results && typeof results === 'boolean' && results !== current.sendResultsAutomatically) {
    changes.sendResultsAutomatically = results;
  }
  return Object.keys(changes).length ? changes : undefined;
}
