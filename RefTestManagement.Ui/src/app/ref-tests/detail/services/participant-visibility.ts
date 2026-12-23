import type { GetRefTestByIdQuery } from '../../../../../graphql/generated';

type RefTest = Extract<GetRefTestByIdQuery['refTest'], { __typename: 'RefTest' }>;

type Projection = {
  isAnonymized?: boolean | null;
  firstName?: string;
  lastName?: string;
  name?: string;
  email?: string;
  rejectionReason?: string | null;
};

/** Classify the transport projection before Apollo can fill omissions from an older read. */
export function participantVisibility(record: Projection): 'masked' | 'uncertain' | 'ordinary' {
  const identityMasked = record.firstName === '***' && record.lastName === '***' && record.name === '*** ***';
  if (record.isAnonymized === true && identityMasked && record.email === '***' && record.rejectionReason === null) {
    return 'masked';
  }
  return record.isAnonymized === true || record.email === '***' || identityMasked ? 'uncertain' : 'ordinary';
}

export function completeParticipant(record: RefTest, id: string): boolean {
  return !!id && record.id === id && record.isAnonymized === false &&
    typeof record.editRevision === 'string' && !!record.editRevision.trim() &&
    typeof record.firstName === 'string' && typeof record.lastName === 'string' &&
    typeof record.email === 'string' && typeof record.name === 'string' &&
    typeof record.invitationSent === 'boolean' &&
    ['PENDING', 'PENDING_APPROVAL', 'REJECTED', 'EXPIRED', 'IN_PROGRESS', 'COMPLETED'].includes(record.status);
}

// Uncached network responses can be labelled complete even if the server omitted fields.
export function completeEdit(record: RefTest, skipQuestions: boolean): boolean {
  return typeof record.editRevision === 'string' && record.editRevision.length > 0 &&
    typeof record.isAnonymized === 'boolean' && !!record.status &&
    typeof record.invitationSent === 'boolean' && typeof record.resultsSent === 'boolean' &&
    typeof record.sendInvitationsAutomatically === 'boolean' &&
    typeof record.sendResultsAutomatically === 'boolean' &&
    (record.delivery === null || (record.delivery?.invitation !== undefined && record.delivery?.result !== undefined)) &&
    (record.title === null || (!!record.title?.id && typeof record.title.value === 'string')) &&
    Number.isInteger(record.maxTimeInMinutes) && Number.isInteger(record.numberOfQuestions) &&
    (skipQuestions || record.questions === null || (Array.isArray(record.questions) &&
      record.questions.every(question => question === null || (question?.id && question.number))));
}
