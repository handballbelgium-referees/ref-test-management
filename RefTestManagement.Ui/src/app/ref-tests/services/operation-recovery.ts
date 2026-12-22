import { ApolloClient } from '@apollo/client';
import {
  GetOperationStatusDocument,
  GetOperationStatusQuery,
  GetOperationStatusQueryVariables,
} from '../../../../graphql/generated';

export const writes = {
  CreateRefTests: 'create',
  ExtendRefTestTime: 'extension',
  SendRefTestInvitations: 'invitations',
  SendRefTestResults: 'results',
  sendReport: 'report',
} as const;

type Kind = (typeof writes)[keyof typeof writes];
type Pending = Partial<Record<Kind, string>>;
const slot = 'ref-test.pending-operations';
const day = 86_400_000;

function valid(key: string) {
  const age = Date.now() - Number(key.slice(0, 13));
  return /^\d{13}\.[\da-f-]{36}$/i.test(key) && age < day && age >= -300_000;
}

/** One unresolved action per kind in this tab. The key prefix contains its issue time. */
export class OperationRecovery {
  private scope = '';
  private pending: Pending = {};
  private expired = new Set<Kind>();
  private ready = Promise.resolve();
  private storageBlocked = false;
  private generation = 0;
  private expiryTimer?: number;

  constructor(private readonly confirm: (prompt: string) => boolean) {}

  bind(subject: string | null) {
    const generation = ++this.generation;
    this.pending = {};
    this.expired.clear();
    this.scope = '';
    if (!subject) {
      this.persist();
      return;
    }
    this.ready = crypto.subtle.digest('SHA-256', new TextEncoder().encode(subject)).then((digest) => {
      if (generation !== this.generation) return;
      this.scope = new Uint8Array(digest).join('.');
      try {
        const saved = JSON.parse(sessionStorage.getItem(slot) ?? 'null');
        if (saved?.scope === this.scope) {
          for (const kind of Object.values(writes)) {
            const key = saved.pending?.[kind];
            if (typeof key === 'string' && valid(key)) this.pending[kind] = key;
            else if (key) this.expired.add(kind);
          }
        }
      } catch {
        this.storageBlocked = true;
      }
      this.persist();
    });
  }

  private persist() {
    window.clearTimeout(this.expiryTimer);
    const expiries: number[] = [];
    for (const kind of Object.values(writes)) {
      const key = this.pending[kind];
      if (!key) continue;
      if (valid(key)) expiries.push(Number(key.slice(0, 13)) + day);
      else {
        this.expired.add(kind);
        delete this.pending[kind];
      }
    }
    if (expiries.length) {
      this.expiryTimer = window.setTimeout(() => this.persist(), Math.min(...expiries) - Date.now());
    }
    try {
      if (Object.keys(this.pending).length) {
        sessionStorage.setItem(slot, JSON.stringify({ scope: this.scope, pending: this.pending }));
      } else {
        sessionStorage.removeItem(slot);
      }
    } catch {
      this.storageBlocked = true;
    }
  }

  async acquire(kind: Kind, client: ApolloClient): Promise<string> {
    const generation = this.generation;
    await this.ready;
    if (generation !== this.generation) throw new Error('Operation identity changed');
    if (!this.scope) throw new Error('Operation identity unavailable');
    const previous = this.pending[kind];
    if (previous && valid(previous)) {
      const result = await client.query<GetOperationStatusQuery, GetOperationStatusQueryVariables>({
        query: GetOperationStatusDocument,
        fetchPolicy: 'no-cache',
        variables: {
          key: previous, create: kind === 'create', extension: kind === 'extension',
          invitations: kind === 'invitations', results: kind === 'results', report: kind === 'report',
        },
      });
      const status = result.data?.[`${kind}OperationStatus`];
      if (generation !== this.generation) throw new Error('Operation identity changed');
      const active = client.getObservableQueries('active');
      await Promise.all([...active].filter(q => ['GetRefTests', 'GetRefTestById', 'GetRefTestsAllCounts']
        .includes(q.queryName ?? '')).map(q => q.refetch()));
      if (generation !== this.generation || !status) throw new Error('Operation status unavailable');
      if (valid(previous) && status !== 'UNKNOWN' && this.confirm(status === 'COMMITTED' ? 'recover_committed' : 'recover_batch')) {
        return previous;
      }
    }
    if (previous || this.expired.has(kind)) {
      if (!this.confirm('recover_new')) throw new Error('Operation requires reconciliation');
      this.expired.delete(kind);
    }

    const key = Date.now() + '.' + crypto.randomUUID();
    this.pending[kind] = key;
    this.persist();
    if (this.storageBlocked && !this.confirm('recover_storage')) {
      if (previous) this.pending[kind] = previous;
      else delete this.pending[kind];
      throw new Error('Operation storage unavailable');
    }
    return key;
  }

  release(kind: Kind, key: string) {
    if (this.pending[kind] === key) {
      delete this.pending[kind];
      this.persist();
    }
  }
}
