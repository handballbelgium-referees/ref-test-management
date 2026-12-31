import {
  GetRefTestsQuery,
  RefTestResetType,
  RefTestStatus,
  SortEnumType,
} from '../../../../../graphql/generated';

export type SortField =
  | 'title'
  | 'completedAt'
  | 'startedAt'
  | 'scheduledAt'
  | 'email'
  | 'questionScore'
  | 'answerScore'
  | 'percentage'
  | 'status'
  | 'numberOfQuestions'
  | 'invitationSent'
  | 'resultsSent'
  | 'maxTimeInMinutes';

export interface IRefTestFilter {
  status?: RefTestStatus;
  invitationSent?: boolean;
  resultsSent?: boolean;
  isAnonymized?: boolean;
  titleValue?: string;
  language?: string;
  searchTerm: string;
  sortField: SortField;
  sortDirection: SortEnumType;
  minQuestionScore?: number;
  maxQuestionScore?: number;
  minAnswerScore?: number;
  maxAnswerScore?: number;
  percentageRange?: 'low' | 'medium' | 'high';
  minQuestions?: number;
  maxQuestions?: number;
  minMaxTimeInMinutes?: number;
  maxMaxTimeInMinutes?: number;
  startedAfter?: string;
  startedBefore?: string;
  completedAfter?: string;
  completedBefore?: string;
  scheduledAfter?: string;
  scheduledBefore?: string;
  pagingInfo: IPagingInfo;
}

export type RefTestNode = NonNullable<
  NonNullable<NonNullable<GetRefTestsQuery['refTests']>['edges']>[number]
>['node'];

export type PerformanceFilter = Pick<IRefTestFilter,
  'minQuestionScore' | 'maxQuestionScore' | 'minAnswerScore' | 'maxAnswerScore' |
  'percentageRange' | 'minQuestions' | 'maxQuestions' | 'minMaxTimeInMinutes' | 'maxMaxTimeInMinutes'>;

const resultFields = [
  'minQuestionScore', 'maxQuestionScore', 'minAnswerScore', 'maxAnswerScore', 'percentageRange',
  'resultsSent', 'language', 'isAnonymized',
] as const;

/** A permission change must also remove grade restrictions from counts, sorting and pagination. */
export function authorizedListFilter(filter: IRefTestFilter, canViewResults: boolean): IRefTestFilter {
  if (canViewResults) return filter;
  const restrictedSort = ['questionScore', 'answerScore', 'percentage', 'resultsSent'].includes(filter.sortField);
  if (!restrictedSort && resultFields.every(field => filter[field] === undefined)) return filter;
  const allowed = { ...filter, pagingInfo: { first: filter.pagingInfo.first } };
  for (const field of resultFields) delete allowed[field];
  if (restrictedSort) {
    allowed.sortField = 'completedAt';
    allowed.sortDirection = 'DESC';
  }
  return allowed;
}

export interface IReportResult {
  success: boolean;
  refTestCount: number;
  errorCode?: string | null;
}

/** Reuse the identifier after a transport failure only for the same set of recipients. */
export class ResultEmailRequest {
  private pending?: { targets: string; id: string };

  idFor(ids: readonly string[]): string {
    const targets = JSON.stringify([...ids].sort());
    if (this.pending?.targets !== targets) this.pending = { targets, id: crypto.randomUUID() };
    return this.pending.id;
  }

  clear(): void {
    this.pending = undefined;
  }
}

export interface IParticipantInfo {
  name: string;
  email: string;
}

export interface IPagingInfo {
  first: number;
  after?: string;
}

export interface IResetOptions {
  resetType: RefTestResetType;
  regenerateToken: boolean;
}
