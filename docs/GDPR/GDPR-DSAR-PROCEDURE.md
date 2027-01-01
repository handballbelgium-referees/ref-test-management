# GDPR DSAR Operating Procedure

Use this procedure for data subject access requests (DSARs) and other privacy rights.
**Keep real cases in one restricted register outside Git, approved by the controller.**
Ask the designated privacy owner or authorized deputy for the private operating instructions.
Only those instructions identify the register, access process, secure channels and fallback.

Never enter case details, references, access instructions or evidence in this repository,
GitHub issues or pull requests, CI output, screenshots, application logs or shared notes.
The [operations checklist](GDPR-OPERATIONS-EVIDENCE.md) describes checks to perform privately.

## Who handles a request

- The **privacy owner** is accountable for coverage, deadlines, escalation, periodic access
  reviews and disposal. The **authorized deputy** takes over when needed. Confirm the handover,
  including outstanding work and the original deadline. Only these roles have standing access.
- Give a **contributor** only the task and information needed for a specific case. If the
  register cannot isolate one case, the owner or deputy handles the entry and passes the task
  privately. Revoke access when the task ends. Application permissions confer no register access.
- The **controller** approves the system, designations, retention schedule and continuity route.
  Escalate disputed identity, scope, eligibility, timing or exceptions to the controller.
  Verify the private arrangements before relying on them.

## 1. Receive, assign and set dates

Recognize a request regardless of its wording. Participants can use the controller contact
published on `/privacy` or the available self-service flows without an account. If a request
reaches another staff member, forward it privately to the owner or deputy immediately.
Preserve the first receipt time. If the register is unavailable, follow the
[outage procedure](#if-the-register-is-unavailable).

Register staff-assisted requests, referrals, incomplete or disputed outcomes and any other
cases required by the controller. Check for an existing case before opening another. Confirm
that both person and scope match before combining work. A generic public acknowledgement
does not open a support ticket or prove a match. Keep routine self-service evidence in its
protected workflow. Do not copy every unverified submission into the register.

**Record only what the case needs** in the restricted system.

- At intake, assign an opaque case reference, responsible role, current status and next action.
  Keep the original receipt time with time zone, channel category, requested rights and scope.
  Set the response deadline, reminders and a review or deletion date under the approved schedule.
- While working, use a protected return-channel reference if needed. Record the verification
  method, date and outcome, any representative's authority, systems checked and outstanding
  tasks. Use minimal protected references for necessary evidence and handoff acknowledgements.
  Even an opaque reference can be sensitive.
- At each decision, record the reason, responsible role, date, communication method and outcome.
  Keep necessary attachments only in approved protected storage. Avoid raw messages, identity
  documents, challenge keys, complete exports and provider payloads as routine evidence.

### Response deadlines

For requests under Articles 15–22, [GDPR Article 12(3)–(4)](https://eur-lex.europa.eu/eli/reg/2016/679/oj/eng/#art_12)
requires a prompt response, normally within **one calendar month of receipt**. Use the
corresponding date next month or its last day if that date is absent. Check the applicable
working-day calendar for weekends and public holidays. See the
[EDPB timing examples, paragraphs 159–161](https://www.edpb.europa.eu/system/files/documents/2023-04/edpb_guidelines_202201_data_subject_rights_access_v2_en.pdf#page=51).
Act promptly on consent withdrawal. Reassignment, retries and outages never restart the clock.

- Follow the private reminder schedule. Escalate any risk of delay immediately. Keep the
  original deadline visible and refer uncertain dates to the controller.
- If complexity or request volume warrants an extension, record the decision and revised date.
  Notify the requester within the original month, explaining the reasons and new deadline.
  An extension can add at most two months.
- For refusal or no action, explain the reasons without delay and within the original month.
  Include how to complain to a supervisory authority and seek a judicial remedy.

## 2. Verify the person and the scope

Mark unresolved identity checks **pending verification**. Agree a private return channel.
Use evidence proportionate to the risk and verify a representative's authority separately.
Ask only for what is necessary to resolve reasonable doubts. Record the outcome without
routinely retaining proof of identity. See the
[EDPB guidance on verification](https://www.edpb.europa.eu/system/files/documents/2023-04/edpb_guidelines_202201_data_subject_rights_access_v2_en.pdf#page=24).

Mailbox control alone cannot establish whose records to disclose or change. Consider known
sharing, identical names, reassignment, name changes and ambiguity discovered just before
handoff. Keep public replies neutral. Stop the affected disclosure or broad erasure, escalate
any work already in progress and isolate the verified person's records before proceeding.
Do not assume the application detects every shared address or that a case entry stops a job.

For current application steps, use the
[staff-assisted guide](../PRIVACY.md#staff-assisted-requests-correction-erasure-and-export-support).
Distinguish these scopes.

- A confirmed invitation-token withdrawal covers only that RefTest. It queues processing.
- An unambiguous mailbox withdrawal can remove eligible group memberships and failed roster
  entries at confirmation and queue work for matched exams. If no exams remain, there may be
  no job to check. Verify the actual outcome. A failed-entry match cannot establish identity.
- A group contact may never have taken an exam. Accept the request without a RefTest identifier.

## 3. Assign tasks and check their outcomes

Keep each task **assigned** to an authorized operator with a review date. Check relevant
groups, failed roster entries, exams, previous disclosures and processors separately.
If a feature, permission or system prevents a check, record the gap and escalate privately.
Do not bypass controls, infer that data is absent or wait for an optional screen to return.

- **Access and portability.** Review the scope of each right separately. Protect other people,
  answer keys and unreleased results. Refer missing or withheld material for a decision.
  A privacy PDF alone does not establish that a portability request has been fulfilled.
- **Correction, erasure and withdrawal.** Correct only verified information. Distinguish removal,
  anonymization and permanent deletion. Check each outcome, including failed or exhausted retries.
  A redacted audit trail may remain. Keep incomplete targets **unresolved** and escalate promptly.
- **Restriction and objection.** Refer the verified scope, effective time and any exceptions
  to the controller. Verify action with the responsible operator. Check any required notice
  before lifting a restriction. Keep this separate from a hold on case evidence.
- **External action.** Refer only necessary information through the approved processor channel.
  Check past recipients separately for any required notification. Today's recipient list cannot
  establish past delivery. Track each task as **awaiting external action** until the outcome
  is verified or an exception is authorized. Distinguish pending, sent, uncertain and reviewed
  exception outcomes. Follow up on delays without holding up unrelated work or erasure.

## 4. Respond, close and dispose

Keep the **response due** visible while tasks are pending. Recheck identity, scope and
recipient before a secure response. Record what was communicated and when. A follow-up
flag, queued message or provider acknowledgement alone cannot prove completion. Escalate
failed contact or unavailable evidence. A response can be due before every task is resolved.

Mark the case **resolved** only when the response is recorded and each task has a verified
outcome or a documented, authorized disposition. Record the closure date separately from
the response date. Recheck the schedule reference, trigger and review or deletion date at
closure. Never inherit a group, exam or job retention period.

At **disposal**, remove or minimize the case, attachments and temporary copies according to the
controller's schedule. For a justified exception, record its reason, scope, authorizer and
next review date. Release expired holds, retain only permitted evidence of disposition and
escalate missed reviews or failed deletion.

## If the register is unavailable

1. Use only the controller's approved restricted temporary intake method. Keep the same
   access limits, minimum fields, original receipt, deadlines and assigned role.
2. Continue verification and follow-up. If the fallback is also unavailable, escalate
   immediately through the controller's private continuity route. Never improvise a shared log.
3. On recovery, reconcile each temporary item once. Check for duplicates and missing tasks,
   confirm the transfer to the authoritative register, then retire temporary copies under
   the approved schedule. Confirm the handover with the deputy where applicable.

## Synthetic walkthroughs

Use these fictional situations for a second operator's review. Keep any sign-off private.

- **Group only.** A contact requests a correction with both group controls off. Preserve
  the deadline, verify privately and escalate the unavailable check. Keep it unresolved until
  an authorized route is available. A manager with permission then checks each relevant group
  and renews storage authority before correction. No exam is needed.
- **Shared address.** Two people have the same name and mailbox. One match later disappears.
  Keep verification open, agree a private return channel and act only on verified records.
- **Processor referral.** A processor acknowledges an erasure request. A previous report
  recipient may also need notice. Track the two outcomes separately and escalate any delay
  before the response deadline. An acknowledgement alone leaves the task open.

## Review log

| Date | Reviewer | Change summary |
|---|---|---|
| 2026-09-22 | Kristof Gilis | Initial DSAR procedure created for single-owner operation. |
