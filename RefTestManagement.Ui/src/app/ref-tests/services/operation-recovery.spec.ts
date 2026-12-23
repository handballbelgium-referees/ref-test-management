import { HttpHeaders } from '@angular/common/http';
import { ApolloClient, ApolloLink, InMemoryCache } from '@apollo/client';
import { parse } from 'graphql';
import { firstValueFrom, of, throwError } from 'rxjs';
import { afterEach, expect, it, vi } from 'vitest';
import { operationIdLink } from './operation-id';
import { OperationRecovery, writes } from './operation-recovery';

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
});

function page(name: keyof typeof writes, options: {
  actor?: string;
  status?: string;
  accept?: boolean;
  loss?: 'transport' | 'graphql';
} = {}) {
  const confirm = vi.fn(() => options.accept ?? true);
  const warn = vi.fn();
  const recovery = new OperationRecovery(confirm);
  recovery.bind(options.actor ?? 'operator-one');
  const keys: string[] = [];
  const kind = writes[name];
  const transport = new ApolloLink(op => {
    if (op.operationName === 'GetOperationStatus') {
      expect(op.variables[kind]).toBe(true);
      if (options.status === 'denied') return throwError(() => new Error('Forbidden'));
      return of({ data: { [kind + 'OperationStatus']: options.status ?? 'COMMITTED' } });
    }
    const headers = op.getContext()['headers'];
    if (!(headers instanceof HttpHeaders)) throw new Error('Missing headers');
    keys.push(headers.get('Idempotency-Key') ?? '');
    if (options.loss === 'transport') return throwError(() => new Error('lost'));
    if (options.loss === 'graphql') return of({ errors: [{ message: 'ambiguous' }] });
    return of({ data: { ok: true } });
  });
  const link = ApolloLink.from([operationIdLink(recovery, warn), transport]);
  const client = new ApolloClient({ link, cache: new InMemoryCache() });
  const send = () => firstValueFrom(ApolloLink.execute(link, {
    query: parse('mutation ' + name + ' { ok }'),
    variables: { input: { email: 'private@example.invalid', id: 'private-target', answer: 'private-answer' } },
  }, { client }));
  return { send, keys, confirm, warn, recovery };
}

it.each(Object.keys(writes) as (keyof typeof writes)[])('recovers %s across a reload only after confirmation', async name => {
  const first = page(name, { loss: 'transport' });
  await expect(first.send()).rejects.toThrow('lost');
  expect(first.warn).toHaveBeenCalledOnce();
  const storage = JSON.stringify(sessionStorage);
  expect(storage).toContain(first.keys[0]);
  expect(storage).not.toMatch(/private|operator-one/);
  const batch = name === 'SendRefTestInvitations' || name === 'SendRefTestResults';
  const next = page(name, { status: batch ? 'BATCH_REVIEW' : 'COMMITTED' });
  expect(next.keys).toHaveLength(0);
  await next.send();
  expect(next.confirm).toHaveBeenCalledWith(batch ? 'recover_batch' : 'recover_committed');
  expect(next.keys).toEqual(first.keys);
  expect(sessionStorage.length).toBe(0);
  await next.send();
  expect(next.keys[1]).not.toBe(first.keys[0]);
});

it.each(['UNKNOWN', 'denied', 'COMMITTED'])('keeps the original key on %s and no confirmation', async status => {
  const first = page('ExtendRefTestTime', { loss: 'graphql' });
  await first.send();
  expect(first.warn).toHaveBeenCalledOnce();
  const next = page('ExtendRefTestTime', { status, accept: false });
  await expect(next.send()).rejects.toThrow();
  expect(next.keys).toHaveLength(0);
  expect(JSON.stringify(sessionStorage)).toContain(first.keys[0]);
});

it('purges pending records on actor change and logout', async () => {
  const first = page('CreateRefTests', { loss: 'graphql' });
  await first.send();
  const next = page('CreateRefTests', { actor: 'operator-two', loss: 'graphql' });
  await next.send();
  expect(next.confirm).not.toHaveBeenCalled();
  expect(JSON.stringify(sessionStorage)).not.toContain(first.keys[0]);
  next.recovery.bind(null);
  expect(sessionStorage.length).toBe(0);
});

it('requires reconciliation after 24 hours and never retries the expired key', async () => {
  const first = page('sendReport', { loss: 'graphql' });
  await first.send();
  vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 86_400_000);
  const next = page('sendReport', { accept: false });
  await expect(next.send()).rejects.toThrow();
  expect(next.confirm).toHaveBeenCalledWith('recover_new');
  expect(next.keys).toHaveLength(0);
  expect(sessionStorage.length).toBe(0);
});

it('warns before dispatch when tab storage is unavailable', async () => {
  vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('blocked'); });
  const next = page('SendRefTestResults', { accept: false });
  await expect(next.send()).rejects.toThrow();
  expect(next.confirm).toHaveBeenCalledWith('recover_storage');
  expect(next.keys).toHaveLength(0);
});

it('stops an operation awaiting identity binding when the account changes', async () => {
  const first = page('SendRefTestInvitations');
  const pending = first.send();
  first.recovery.bind('another');
  await expect(pending).rejects.toThrow('identity changed');
  expect(first.keys).toEqual([]);
});
