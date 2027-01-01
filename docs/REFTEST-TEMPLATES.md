# Shared RefTest templates

Use **Templates** in **Create RefTests** or **Create session** to start a new exam
from a named setup. Both creators use the same library. Previewing, applying and
saving do not create an exam, draw random questions or send mail.

## Who can use the library

Exam design owns the library. Ask the exam lead to choose the editors, agree on
neutral names and review shared setups before each exam cycle. A change affects
future copies across the installation. Keep names free of personal details.

| Task | Required access |
|---|---|
| Enable the library | An operator with `settings:view` and `settings:edit` follows the [rollout checklist](DEPLOYMENT.md#shared-template-rollout). The switch starts off. |
| Browse and apply | Staff need `templates:view`, `ref-tests:create` and access to the selected creator. Session creation also requires `ref-tests:create-exam-session`. The session screen checks list and session detail access. |
| Save, update or retire | Editors also need `templates:edit`. Updating requires permission to review both the saved and proposed choices. |

[Live permissions](SECURITY.md#shared-reftest-templates) and [feature prerequisites](FEATURE-TOGGLES.md#shared-reftest-templates)
apply to each operation. Participants continue using their existing invitation links.

## Save and apply a setup

1. In either creator, choose 20 shared random questions, a 30-minute limit and
   invitations at opening. Leave scoring and publication inherited. You can save
   this setup before entering a title, participants or dates.
2. Select **Templates → Save as new template**. Enter a unique name such as
   **Regional assessment · 30 min**. Check the settings and select **Save**.
   Active names are trimmed, normalized and compared without regard to case.
   Use 1–100 characters.
3. In a new session, another authorized organizer can search by name and select
   **Preview**. Compare the current draft with the proposed choices and check the
   effective defaults for this destination. **Cancel** leaves the form intact.
4. **Apply template** replaces the current draft. Check the participant count in
   the warning first. This clears the roster, pending imports, titles, session name
   and dates. The application rechecks the template version, permissions, defaults,
   questions and draft before replacing anything. Review again if any changed.
5. Enter the new title, session name, opening time and roster. Verify the deadline,
   invitation and result preferences, then review and confirm the exam separately.
   Normal approval and delivery rules apply. See [running a session](../README.md#running-an-exam-session).

## What carries over

For a [group roster](PARTICIPANT-GROUPS.md#prepare-a-new-roster), apply the
template first, then choose **Add from groups**. Applying reviewed participants
keeps the setup. Confirming a replacement template clears all participant rows,
pending selections and overlap decisions. Saving or updating a template never
stores contacts, group references or membership revisions. Each workflow has
its own permissions and switch.

| Choice | Behavior when applied |
|---|---|
| Questions | Keep the count and selection mode. Shared random draws once at exam creation. Individual random draws separately for each participant. A fixed list retains the ordered official numbers, including punctuation and leading zeros. |
| Duration | Copy the time limit in minutes. The start window uses the current destination default. Participant extensions and earlier deadlines stay with the original exam. |
| Invitations | Keep the mode. **At opening** requires a new opening. **At a scheduled time** requires a new invitation time and opening. Review both in [Brussels time](../README.md#scheduling-an-exam). |
| Scoring | An inherited block uses the current rules. A deliberate override stays explicit even if it matched the previous defaults. Correct selections remain worth one point. |
| Results | Keep the automatic result email preference. Inherited score and answer-review timing follow the destination. An explicit pair must respect score-first publication and session closure. |

For example, a session policy that releases answers at closure cannot run on a
standalone test. Review the proposed standalone defaults and explicitly accept
the reset or cancel. Each unavailable choice needs its own confirmation. The
alternatives are a shared random draw, invitations off, automatic result mail off,
or the current scoring or publication defaults. Adjust the copy before submitting.

## Change or retire a shared setup

To edit a saved setup, apply it, adjust the creator controls, then reopen its
preview. Select **Update shared template**, compare the old and new values,
check any rename and confirm. This replaces the shared settings with your current
draft. Replacing an incompatible release policy requires separate acknowledgement.
Choose **Save as new template** to keep both versions as independent entries.

**Retire template** removes an entry from the active list after confirmation and
frees its name. Editors can retire a broken entry without loading its questions.
Retirement retains the row and its audit history. There is no hard-delete or
restore action. Templates contain no roster, access tokens, question text, answers,
results or delivery records. Deleting a test or erasing a participant leaves the
shared setup unchanged.

Existing copies, confirmed exams, links, later session additions and failed-entry
retries keep their own configuration when a template changes, is retired or the
library is disabled. Normal creation checks still apply to an unsent draft.

## Troubleshooting

| Symptom or code | Next step |
|---|---|
| No **Templates** action | Check the destination, approval requirement, live grants, switch and host status. A version 2 capabilities response omits Templates. |
| `TEMPLATE_NAME_TAKEN` | Choose another name. Check for an existing entry with different capitalization. |
| `TEMPLATE_CONFLICT` or `TEMPLATE_NOT_FOUND` | Refresh the list and review the current version. Save a separate copy if the proposed setup should coexist with it. |
| `CREATION_DEFAULTS_STALE` | Reload the destination defaults, compare the effective values and confirm again. |
| `FEATURE_DISABLED` or `TEMPLATE_FORBIDDEN` | Check current access. An editor needs access to every saved option even for a rename. Ask an authorized editor to review a restricted source. |
| `REFTEST_PUBLICATION_INVALID` | Review the destination defaults or choose a compatible pair. Answer review requires the score first or together. Sessions must close before answer review. |
| `REFTEST_QUESTIONS_MISSING` | You can apply an incomplete fixed list. Replace or remove the affected numbers, check the count and recheck availability before creating tests. |
| `REFTEST_QUESTIONS_INVALID` or `TEMPLATE_INVALID` | Check the name, duration and selection. Supply 1–200 distinct official numbers for a fixed set, one per question. |
| `REFTEST_QUESTIONS_UNAVAILABLE` | Retry the lookup when IHF is available. Preserve the list during an outage. A failed fixed check at confirmation creates no title, tests or session. |
| `TEMPLATE_UNREADABLE` | Confirm reader compatibility and preserve the stored document for recovery. A manager can retire the entry. |
| `TEMPLATE_UNAVAILABLE` or `SETTINGS_UNAVAILABLE` | Check connectivity, settings storage and [host agreement](APPLICATION-SETTINGS.md#worker-activation). Reopen the preview after recovery. |
| `TEMPLATE_UNCONFIRMED` or lost write response | A write may have committed. Refresh, inspect the shared list and compare the latest version or audit event before another save. Never replay a write automatically. |

For a deployment incident, follow the [template rollback procedure](DEPLOYMENT.md#shared-template-rollback).
Keep the library data and audit history when reverting application code.

## GraphQL and audit

All five staff operations take the destination through `inSession`. The
[client documents](../RefTestManagement.Ui/graphql/ref-test-templates) show the
exact inputs and projections. Keep versions as decimal strings throughout.

| Operation | Contract |
|---|---|
| `refTestTemplates` | Optional name search, zero-based offset and limit of 1–50 (default 20). Active items expose ID, name and version. Use `hasMore` for paging. |
| `previewRefTestTemplate` | Supply ID and `expectedVersion`. Returns permitted choices, inheritance indicators, destination defaults with marker and field problems. Missing positions are zero-based. |
| `createRefTestTemplate` | Submit a name, reusable configuration and `expectedCreationMarker`. |
| `updateRefTestTemplate` | Submit the same fields plus ID and `expectedVersion`. |
| `retireRefTestTemplate` | Submit ID, destination and `expectedVersion`. |

Successful writes return ID and version. Check `errorCode` and `problems` on
rejection. Query failures can carry GraphQL error codes. Ordinary exam creation
contains no template ID or version.

Look for `RefTestTemplateCreated`, `RefTestTemplateUpdated` and
`RefTestTemplateRetired` in the staff audit log. Each change records the acting
staff member, template ID, revision and categories of changed fields. The audit
payload omits names, question numbers and configuration values. Previews and
unchanged updates produce no new event.

## Reuse by later features

- [#907 duplication](https://github.com/handballbelgium-referees/ref-test-management/issues/907)
  can reuse the [draft mapper](../RefTestManagement.Ui/src/app/ref-tests/create/exam-configuration-draft.ts)
  and [fixed-selection check](../RefTestManagement.Application/RefTests/FixedQuestionSelection.cs)
  under independent source and destination permissions. Keep template storage and
  its switch out of that path. An attempt's stored question IDs alone cannot
  establish its original selection mode. Require a deliberate choice when unknown.
- [#910 balanced generation](https://github.com/handballbelgium-referees/ref-test-management/issues/910)
  can extend the [selection specification](../RefTestManagement.Domain/RefTests/QuestionSelectionSpec.cs)
  in a new document format using verified IHF rule identifiers. Preserve format 1
  readers for existing entries. Reject unknown formats safely. Validate allocations,
  distinctness and shortages before drawing. Both later features need their own
  controls when they ship.
