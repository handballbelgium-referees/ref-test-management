import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideTranslateService, TranslateService } from '@ngx-translate/core';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { AuditLogFilter } from './audit-log-filter';

const groupActions = {
  ParticipantGroupCreated: 'Created',
  ParticipantGroupRenamed: 'Renamed',
  ParticipantGroupRetired: 'Retired',
  ParticipantGroupAdded: 'Member added',
  ParticipantGroupCorrected: 'Contact corrected',
  ParticipantGroupRenewed: 'Membership renewed',
  ParticipantGroupRemoved: 'Member removed',
  ParticipantGroupWithdrawn: 'Consent withdrawn',
  ParticipantGroupExpired: 'Membership expired',
};

describe('AuditLogFilter', () => {
  beforeEach(async () => {
    TestBed.configureTestingModule({
      imports: [AuditLogFilter],
      providers: [provideTranslateService({ fallbackLang: 'en' })],
    });

    const translate = TestBed.inject(TranslateService);
    translate.setTranslation(
      'en',
      {
        'audit-logs': {
          eventType: {
            ...groupActions,
            ApplicationSettingsChanged: 'Application settings changed',
            RefTestTemplateCreated: 'Created',
            RefTestTemplateUpdated: 'Updated',
            RefTestTemplateRetired: 'Retired',
            PersonalDataExportChallengeEmailDelivered: 'Verification email sent',
            PersonalDataExportChallengeEmailDeliveryFailed: 'Verification email failed',
            PersonalDataExportRequestVerified: 'Email address verified',
            PersonalDataExportDelivered: 'Export email sent',
            PersonalDataExportDeliveryFailed: 'Export delivery failed',
            PrivacyWithdrawalChallengeCreated: 'Withdrawal request recorded',
            PrivacyWithdrawalChallengeEmailDelivered: 'Withdrawal verification email sent',
            PrivacyWithdrawalChallengeEmailDeliveryFailed: 'Withdrawal verification email failed',
            PrivacyWithdrawalBatchConfirmed: 'Withdrawal processing queued',
            PrivacyWithdrawalBatchCompleted: 'Withdrawal batch processing completed',
          },
          entityType: { RefTestTemplate: 'Template', ParticipantGroup: 'Participant group' },
          filter: {
            streamIdLabel: 'Stream ID',
            typeLabel: 'Event type',
          },
        },
      },
      true,
    );
    await new Promise<void>((resolve) => {
      translate.use('en').subscribe(() => resolve());
    });
  });

  afterEach(() => TestBed.resetTestingModule());

  it('labels the event selector and filters every participant group action by its exact type', async () => {
    const fixture = TestBed.createComponent(AuditLogFilter);
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    const select = root.querySelector<HTMLSelectElement>('#audit-log-filter-type')!;
    expect(select.labels?.[0].textContent?.trim()).toBe('Event type');
    let filter: unknown;
    fixture.componentInstance.filterChange.subscribe(value => { filter = value; });
    for (const [type, action] of Object.entries(groupActions)) {
      select.value = type;
      expect(select.selectedOptions[0].textContent?.trim()).toBe('Participant group · ' + action);
      select.dispatchEvent(new Event('change'));
      expect(filter).toEqual({ and: [{ type: { eq: type } }] });
    }
  });

  it('filters each template action by its exact event type', async () => {
    const fixture = TestBed.createComponent(AuditLogFilter);
    await fixture.whenStable();
    const select: HTMLSelectElement = fixture.nativeElement.querySelector('select[title="Event type"]');
    let filter: unknown;
    fixture.componentInstance.filterChange.subscribe(value => { filter = value; });
    for (const action of ['Created', 'Updated', 'Retired']) {
      const type = 'RefTestTemplate' + action;
      select.value = type;
      expect(select.selectedOptions[0].textContent?.trim()).toBe('Template · ' + action);
      select.dispatchEvent(new Event('change'));
      expect(filter).toEqual({ and: [{ type: { eq: type } }] });
    }
  });

  it('offers the application settings event without changing the audit permission', async () => {
    const fixture = TestBed.createComponent(AuditLogFilter);
    await fixture.whenStable();
    const root: HTMLElement = fixture.nativeElement;
    expect(root.querySelector('option[value="ApplicationSettingsChanged"]')?.textContent?.trim())
      .toBe('Application settings changed');
  });

  it('associates the Stream ID label with its input', async () => {
    const fixture: ComponentFixture<AuditLogFilter> = TestBed.createComponent(AuditLogFilter);
    await fixture.whenStable();

    const input = fixture.nativeElement.querySelector(
      '#audit-log-filter-stream-id',
    ) as HTMLInputElement;
    const label = fixture.nativeElement.querySelector(
      'label[for="audit-log-filter-stream-id"]',
    ) as HTMLLabelElement;

    expect(input.id).toBe('audit-log-filter-stream-id');
    expect(label.textContent?.trim()).toBe('Stream ID');
    expect(label.control).toBe(input);
  });

  it('offers personal data export event types for filtering', () => {
    const fixture: ComponentFixture<AuditLogFilter> = TestBed.createComponent(AuditLogFilter);
    fixture.detectChanges();

    const select = fixture.nativeElement.querySelector(
      'select[title="Event type"]',
    ) as HTMLSelectElement;
    const options = Array.from(select.options);
    const values = options.map((option) => option.value);

    expect(values).toEqual(
      expect.arrayContaining([
        'PersonalDataExportChallengeEmailDelivered',
        'PersonalDataExportChallengeEmailDeliveryFailed',
        'PersonalDataExportRequestVerified',
        'PersonalDataExportDelivered',
        'PersonalDataExportDeliveryFailed',
      ]),
    );
    expect(options.map((option) => option.textContent?.trim())).toEqual(
      expect.arrayContaining([
        'Verification email sent',
        'Verification email failed',
        'Email address verified',
        'Export email sent',
        'Export delivery failed',
      ]),
    );
  });

  it('offers privacy-withdrawal event types for filtering with localized labels', () => {
    const fixture: ComponentFixture<AuditLogFilter> = TestBed.createComponent(AuditLogFilter);
    fixture.detectChanges();

    const select = fixture.nativeElement.querySelector(
      'select[title="Event type"]',
    ) as HTMLSelectElement;
    const options = Array.from(select.options);
    const values = options.map((option) => option.value);

    expect(values).toEqual(
      expect.arrayContaining([
        'PrivacyWithdrawalChallengeCreated',
        'PrivacyWithdrawalChallengeEmailDelivered',
        'PrivacyWithdrawalChallengeEmailDeliveryFailed',
        'PrivacyWithdrawalBatchConfirmed',
        'PrivacyWithdrawalBatchCompleted',
      ]),
    );
    expect(options.map((option) => option.textContent?.trim())).toEqual(
      expect.arrayContaining([
        'Withdrawal request recorded',
        'Withdrawal verification email sent',
        'Withdrawal verification email failed',
        'Withdrawal processing queued',
        'Withdrawal batch processing completed',
      ]),
    );
  });
});
