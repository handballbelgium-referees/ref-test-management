import { CombinedGraphQLErrors } from '@apollo/client/errors';

export type EditField = 'updateRefTestConfiguration' | 'updateRefTestNotificationSettings';
export type EditData = Partial<Record<EditField, {
  refTest: { id: string; editRevision: string } | null;
  errors: { message: string; __typename?: string }[] | null;
}>>;
export type EditOutcome = 'success' | 'conflict' | 'rejected' | 'unknown';

const validation = {
  INVALID_QUESTION_SELECTION: 'ref_tests.detail.edit_configuration.invalid_set',
  INVALID_DURATION: 'duration_limit',
  AMBIGUOUS_TITLE: 'ref_tests.create.form.title.ambiguous',
};

/** Only a single resolver error without contradictory data proves a decision. */
export function editFailure(field: EditField, error: unknown): { outcome: EditOutcome; message?: string } {
  if (CombinedGraphQLErrors.is(error) && error.errors.length === 1 &&
      (!error.data || Object.entries(error.data).every(([key, value]) => key === field && value === null))) {
    const { path, extensions } = error.errors[0];
    const code = extensions?.['code'];
    if (!path || (path.length === 1 && path[0] === field)) {
      if (code === 'CONCURRENT_MODIFICATION') return { outcome: 'conflict', message: 'ref_tests.detail.review_edit' };
      if (field === 'updateRefTestConfiguration' && typeof code === 'string' && Object.hasOwn(validation, code)) {
        return { outcome: 'rejected', message: validation[code as keyof typeof validation] };
      }
    }
  }
  return { outcome: 'unknown' };
}

export function editPayload(field: EditField, data: EditData | null | undefined, id: string): EditOutcome {
  const payload = data?.[field];
  if (!payload) return 'unknown';
  const { refTest, errors } = payload;
  if (refTest?.id === id && refTest.editRevision?.trim() && (errors === null || errors?.length === 0)) {
    return 'success';
  }
  if (refTest === null && errors?.length === 1) {
    const type = errors[0]?.__typename;
    if (type === 'RefTestNotFoundError' ||
        (field === 'updateRefTestConfiguration' && type === 'InvalidRefTestStatusError')) return 'rejected';
  }
  return 'unknown';
}
