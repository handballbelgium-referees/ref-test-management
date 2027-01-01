import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { Subject } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';
import type { MailboxReviewAction } from '../../../graphql/generated';
import { Permissions } from '../auth/models/permissions';
import { StaffSession } from '../auth/services/staff-session';
import { MailboxReview } from './mailbox-review';
import { MailboxReviewData, type MailboxReviewPreview } from './mailbox-review-data';

const grant = Permissions.Privacy.ReviewMailbox;
const address = 'fixture@example.invalid';
const proposal: MailboxReviewPreview = {
  availableActions: ['RECORD_DISPUTE', 'RETAIN', 'CLEAR'],
  raisedAtUtc: '2028-02-29T23:15:00Z', reviewDueAtUtc: '2029-02-28T23:15:00Z',
  confirmation: 'fixture-preview',
};

function setup(grants: string[] = [grant]) {
  let owner = new AbortController();
  const suspend = new Subject<void>();
  const retire = new Subject<void>();
  const on = (event: Subject<void>) => (callback: () => void) => {
    const subscription = event.subscribe(callback);
    return () => subscription.unsubscribe();
  };
  const phase = signal('ready');
  const session = {
    viewer: signal<{ grants: string[] } | null>({ grants }), phase,
    locked: () => phase() !== 'ready', fresh: () => phase() === 'ready', verify: vi.fn(),
    get lifetime() { return owner.signal; },
    onSuspend: on(suspend), onRetire: on(retire), onReady: on(new Subject<void>()),
    suspend() {
      suspend.next();
      owner.abort();
      owner = new AbortController();
    },
    retire() {
      phase.set('retired');
      session.viewer.set(null);
      session.suspend();
      retire.next();
    },
  };
  const data = {
    preview: vi.fn<MailboxReviewData['preview']>().mockResolvedValue(proposal),
    apply: vi.fn<MailboxReviewData['apply']>().mockResolvedValue(null),
  };
  TestBed.configureTestingModule({
    imports: [MailboxReview],
    providers: [provideRouter([]), provideTranslateService(), { provide: StaffSession, useValue: session }],
  });
  TestBed.overrideComponent(MailboxReview, { set: { providers: [{ provide: MailboxReviewData, useValue: data }] } });
  const fixture = TestBed.createComponent(MailboxReview);
  const root = fixture.nativeElement as HTMLElement;
  fixture.detectChanges();
  const email = () => root.querySelector<HTMLInputElement>('input[type=email]')!;
  const checks = () => root.querySelectorAll<HTMLInputElement>('input[type=checkbox]');
  const confirm = () => root.querySelector<HTMLButtonElement>('section button:last-child')!;
  const enter = (value: string) => {
    email().value = value;
    email().dispatchEvent(new Event('input'));
    fixture.detectChanges();
  };
  const select = (action: MailboxReviewAction) => {
    const choice = root.querySelector('select')!;
    choice.value = action;
    choice.dispatchEvent(new Event('change'));
    fixture.detectChanges();
  };
  const settle = async () => {
    await fixture.whenStable();
    fixture.detectChanges();
  };
  const preview = async () => {
    const submission = new Event('submit', { cancelable: true });
    root.querySelector('form')!.dispatchEvent(submission);
    expect(submission.defaultPrevented).toBe(true);
    await settle();
  };
  return { data, session, fixture, root, email, enter, select, checks, confirm, preview, settle };
}

describe('MailboxReview', () => {
  it('requires an exact grant even when mounted with broad staff access', () => {
    const { root, data } = setup([Permissions.Superadmin, 'privacy:*', Permissions.Settings.Edit]);
    expect(root.querySelector('form')).toBeNull();
    expect(data.preview).not.toHaveBeenCalled();
  });

  it('only submits an explicit, complete address and never includes it in form navigation', async () => {
    const { enter, email, root, data, preview } = setup();
    expect(root.querySelector('a')?.getAttribute('href')).toBe('/');
    expect(root.querySelector('h1 svg[aria-hidden=true]')).not.toBeNull();
    expect(email().autocomplete).toBe('off');
    expect(email().name).toBe('');
    expect(email().multiple).toBe(false);
    for (const invalid of ['', 'partial', '*@example.invalid', address + ',' + address, address + ';' + address]) {
      enter(invalid);
      await preview();
      expect(root.querySelector('[role=alert]')?.textContent).toContain('mailboxReview.errors.invalidInput');
    }
    enter(address);
    expect(data.preview).not.toHaveBeenCalled();
    await preview();
    expect(data.preview).toHaveBeenCalledExactlyOnceWith(address, 'RECORD_DISPUTE');
    expect(root.textContent).not.toContain(address);
    expect(root.innerHTML).not.toContain(proposal.confirmation);
    expect(root.querySelector('section')?.textContent).toContain('01/03/2028, 00:15');
    expect(document.activeElement).toBe(root.querySelector('h2'));
  });

  it('requires both clear attestations, ignores implicit submission and clears the address after one decision', async () => {
    const { enter, email, select, data, preview, root, fixture, checks, confirm, settle } = setup();
    enter(address);
    select('CLEAR');
    await preview();
    expect(root.textContent).toContain('mailboxReview.effects.clear');
    expect(checks()).toHaveLength(2);
    checks()[0].click();
    fixture.detectChanges();
    expect(confirm().disabled).toBe(true);
    checks()[1].click();
    fixture.detectChanges();
    expect(confirm().disabled).toBe(false);
    await preview();
    expect(data.preview).toHaveBeenCalledOnce();
    expect(data.apply).not.toHaveBeenCalled();
    confirm().click();
    confirm().click();
    await settle();
    expect(data.apply).toHaveBeenCalledExactlyOnceWith(address, 'CLEAR', proposal.confirmation, true, true);
    expect(email().value).toBe('');
    expect(checks()).toHaveLength(0);
    expect(root.querySelector('[role=alert]')?.textContent).toContain('mailboxReview.success');
    expect(document.activeElement).toBe(email());
  });

  it.each(['EXPORT', 'WITHDRAWAL'] as const)('identifies only the interrupted %s request before acknowledgement', async interruption => {
    const { enter, select, data, preview, root, checks, confirm, fixture, settle } = setup();
    data.preview.mockResolvedValue({
      ...proposal, availableActions: ['ACKNOWLEDGE'], interruption, receivedAtUtc: '2028-04-04T10:42:15Z',
    });
    enter(address);
    select('ACKNOWLEDGE');
    await preview();
    const details = root.querySelector('dl')?.textContent;
    expect(details).toContain('mailboxReview.' + interruption.toLowerCase());
    expect(details).toContain('04/04/2028 12:42:15');
    expect(checks()).toHaveLength(1);
    expect(confirm().disabled).toBe(true);
    checks()[0].click();
    fixture.detectChanges();
    confirm().click();
    await settle();
    expect(data.apply).toHaveBeenCalledExactlyOnceWith(address, 'ACKNOWLEDGE', proposal.confirmation, true, false);
  });

  it('removes stale attestations on address or action changes and restores keyboard focus on Escape', async () => {
    const { enter, select, preview, root, data, checks, fixture, settle } = setup();
    enter(address);
    await preview();
    checks()[0].click();
    enter('other@example.invalid');
    expect(checks()).toHaveLength(0);
    await preview();
    expect(checks()[0].checked).toBe(false);
    select('RETAIN');
    expect(checks()).toHaveLength(0);
    await preview();
    expect(root.querySelector('section')?.textContent).toContain('mailboxReview.effects.retain');
    checks()[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    fixture.detectChanges();
    await settle();
    expect(document.activeElement).toBe(root.querySelector('button[type=submit]'));
    expect(root.querySelector('section')).toBeNull();
    expect(data.apply).not.toHaveBeenCalled();
  });

  it('offers only alternative actions on an ineligible lookup and rejects incomplete acknowledgement previews', async () => {
    const { enter, data, preview, select, root } = setup();
    enter(address);
    data.preview.mockResolvedValueOnce({ ...proposal, errorCode: 'NOT_AVAILABLE', availableActions: ['RETAIN'] });
    await preview();
    expect(root.querySelector('li')?.textContent).toContain('mailboxReview.actions.retain');
    expect(root.querySelector('section')).toBeNull();
    select('ACKNOWLEDGE');
    data.preview.mockResolvedValueOnce({ ...proposal, availableActions: ['ACKNOWLEDGE'] });
    await preview();
    expect(root.textContent).toContain('mailboxReview.errors.unavailable');
    expect(root.querySelector('section')).toBeNull();
    expect(root.querySelector('li')).toBeNull();
  });

  it('keeps a verified draft through focus checks but clears on grant replacement, revocation and outage', async () => {
    const { email, enter, preview, session, fixture, checks, root } = setup();
    enter(address);
    await preview();
    checks()[0].click();
    session.phase.set('checking');
    session.suspend();
    fixture.detectChanges();
    session.phase.set('ready');
    fixture.detectChanges();
    expect(checks()[0].checked).toBe(true);
    session.viewer.set({ grants: [grant, Permissions.Settings.Edit] });
    fixture.detectChanges();
    expect(checks()).toHaveLength(0);
    expect(email().value).toBe('');
    enter(address);
    await preview();
    session.phase.set('unavailable');
    fixture.detectChanges();
    session.phase.set('ready');
    fixture.detectChanges();
    expect(email().value).toBe('');
    expect(checks()).toHaveLength(0);
    enter(address);
    await preview();
    session.viewer.set({ grants: [] });
    fixture.detectChanges();
    expect(root.querySelector('form')).toBeNull();
    session.viewer.set({ grants: [grant] });
    fixture.detectChanges();
    expect(email().value).toBe('');
    expect(checks()).toHaveLength(0);
  });

  it.each(['pagehide', 'retire', 'destroy'])('purges the address on %s and ignores a late preview', async scenario => {
    const { enter, email, root, session, data, fixture, preview } = setup();
    const input = email();
    let finish!: (value: MailboxReviewPreview) => void;
    data.preview.mockReturnValueOnce(new Promise(resolve => finish = resolve));
    enter(address);
    await preview();
    if (scenario === 'pagehide') window.dispatchEvent(new Event('pagehide'));
    else if (scenario === 'retire') session.retire();
    else fixture.destroy();
    finish(proposal);
    await Promise.resolve();
    expect(input.value).toBe('');
    if (scenario !== 'destroy') {
      fixture.detectChanges();
      expect(root.querySelector('section')).toBeNull();
    }
    expect(data.apply).not.toHaveBeenCalled();
  });

  it.each([
    ['UNKNOWN_OUTCOME', 'unknownOutcome'], ['INVALID_PREVIEW', 'invalidPreview'],
    ['FORBIDDEN', 'forbidden'], ['REVIEW_UNAVAILABLE', 'unavailable'],
  ] as const)('requires a new lookup after %s with no automatic retry', async (code, key) => {
    const { enter, email, session, data, fixture, root, preview, checks, confirm, settle } = setup();
    data.apply.mockResolvedValueOnce(code);
    enter(address);
    await preview();
    checks()[0].click();
    fixture.detectChanges();
    confirm().click();
    await settle();
    expect(data.apply).toHaveBeenCalledOnce();
    expect(data.preview).toHaveBeenCalledOnce();
    if (code === 'FORBIDDEN') {
      expect(session.verify).toHaveBeenCalledOnce();
      expect(root.querySelector('form')).toBeNull();
      return;
    }
    expect(root.querySelector('[role=alert]')?.textContent).toContain('mailboxReview.errors.' + key);
    expect(root.querySelector('section')).toBeNull();
    if (code === 'REVIEW_UNAVAILABLE') expect(email().value).toBe('');
  });
});
