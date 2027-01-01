# GDPR Operations Evidence (Backups, Logging, DSAR)

This file captures operational evidence that cannot be proven from application source code alone.

## 1) Backup and restore controls (Azure SQL default backups)

### Current setup summary

- Backup mechanism: Azure SQL default automated backups
- Restore mechanism: Azure SQL point-in-time restore (platform-managed)
- Application policy requirement: if restored data reintroduces previously erased personal data, perform documented follow-up deletion.
- SQL region: **Belgium Central**.

### Evidence checklist

- [x] Backup retention window baseline documented: Azure SQL default PITR policy applies (exact configured retention period still needs portal screenshot/evidence).
- [ ] Restore procedure documented (who can run, when, approvals) — pending explicit owner list.
- [ ] Post-restore GDPR cleanup runbook documented — pending.
- [ ] Test/record of restore drill and cleanup validation — pending.
- [ ] Access controls for backup/restore operations reviewed — pending.

## 2) Logging controls (App Service logs, no App Insights)

### Current setup summary

- Central telemetry store: none (no App Insights)
- Operational logs: App Service/platform logs + app logs
- Policy requirement: avoid logging participant PII; keep retention and access boundaries documented.
- App Service region: **West Europe**.

### Evidence checklist

- [ ] App Service log retention configured and recorded — pending explicit retention values from portal.
- [ ] Log access roles/groups documented — pending explicit RBAC mapping.
- [ ] PII redaction checks performed and dated — pending dated operational check record.
- [ ] Export destinations (if any) documented — currently unknown.
- [ ] Log deletion/rotation behavior documented — pending.

## 3) Data subject rights (DSAR) operations

**Never enter requests, case references, access instructions or supporting evidence here
or elsewhere in Git or GitHub.** Follow the [privacy request procedure](GDPR-DSAR-PROCEDURE.md)
for intake, verification, response deadlines, escalation and disposal. Ask the designated
privacy owner or authorized deputy for the private instructions for the controller-approved
external register.

### Controls to verify privately

Use this checklist during the operational review. Keep results and sign-off in the
controller's restricted system. The procedure documents the intended controls. Their
implementation and effectiveness require separate confirmation.

- Confirm owner and deputy coverage, handover arrangements and the private escalation route.
- Check access records, periodic reviews, case-specific permissions and timely revocation.
  Test that contributors cannot see unrelated cases.
- Verify protection of stored and transmitted evidence, including temporary copies.
- Exercise identity checks, response reminders, extension and refusal notices, missed
  deadlines and follow-up on failed or uncertain delivery.
- Check the secure processor referral route and how staff track separate recipient tasks
  until each outcome is established.
- Confirm the approved retention schedule, individual review or deletion dates, exception
  approvals, subsequent reviews and evidence of disposal.
- Rehearse restricted intake during an outage, reconciliation without duplicate cases and
  retirement of temporary copies. Have a second operator review the synthetic walkthroughs.

## 4) Periodic compliance review

| Date | Reviewer | Scope | Findings | Actions |
|---|---|---|---|---|
| 2026-09-22 | Kristof Gilis | Initialized operational evidence with known platform defaults and known regions. | Fill portal-backed retention/RBAC values. The former DSAR recording action is superseded by section 3. |

## Remaining inputs to fully close this file

1. Exact Azure SQL PITR retention value configured for the database.
2. Exact App Service log retention settings.
3. RBAC identities/roles allowed to access restore operations and logs.
4. Confirmation whether logs are exported to storage/SIEM and retention there.
5. Private confirmation that the restricted register, access arrangements, retention schedule
   and fallback are ready for use under the [privacy request procedure](GDPR-DSAR-PROCEDURE.md).
