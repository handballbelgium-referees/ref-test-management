# Participant groups

Use the shared staff library to prepare a roster for **Create RefTests** or
**Create session**. Participants still receive individual invitations and need
no account. The library stores contacts separately from exams. It has no scores,
exam history or participant login.

## Who can do what

Both [controls](FEATURE-TOGGLES.md#participant-groups) start off. An operator
must complete the [rollout](DEPLOYMENT.md#participant-group-rollout) before
staff store contacts.

| Task | Required access |
| --- | --- |
| Maintain contacts | **Manage participant groups** and both `participant-groups:view` and `participant-groups:edit`. No exam permissions are needed. |
| Select contacts for a new exam | **Add participants from groups**, `participant-groups:view` and permission to create the requested type of exam. No group editing rights are needed. |

These are separate staff tasks. A group manager can maintain the library while
selection is closed. An organizer can use the picker while management is closed.
See the [live checks and role assignments](SECURITY.md#participant-groups).

## Maintain the library

1. On the home page open **Participant groups**. Search by group name or choose
   **New group**. Use a unique organizational label of 1–100 characters without
   personal details or notes. **Rename** changes only that label.
2. Open the group and choose **Add member**. Enter first name, last name and
   email. Each field is required and allows up to 256 characters without control
   characters. Use one address without spaces. Check the recipient carefully.
3. Confirm your authority to store those details for reuse in this group. Do
   this for each addition, correction and renewal. The person still accepts
   the exam notice separately. Follow the [privacy requirements](PRIVACY.md#reusable-participant-groups)
   even if the person never takes an exam.
4. Use **Edit** to correct one membership or **Renew** to confirm unchanged
   details. Each starts a new 12-calendar-month period. The expiry shown in
   Brussels time is calculated from the last confirmation in UTC. Viewing,
   renaming, exporting or using a group never renews it.

Expiry blocks selection immediately, including before the daily cleanup deletes
the record. After expiry, a new authorized entry is required. **Remove** erases
one membership immediately. **Retire** permanently erases the group's contacts
and clears the name for reuse. Check the scope before confirming. Neither action
removes the person's independent entries in other groups or changes issued exams.

## Prepare a new roster

1. Open a new creator. If using a [template](REFTEST-TEMPLATES.md#save-and-apply-a-setup),
   apply it first. You can start with typed or pasted participants.
2. Choose **Add from groups**. Open a group and select individuals across pages
   or choose **Select entire group**. Check **Selected groups** and the new row
   count. A single preview accepts up to **20 groups and 1,000 incoming rows**.
   Choose a subset if necessary. You can reopen the picker to add more groups.
3. Choose **Review participants**. The preview starts with the existing draft,
   followed by the selected groups and their members in source order. It retains
   partial rows for correction and ignores a pristine blank placeholder. Check
   the source positions and all pages. Edit a row, **Skip** it or **Undo skip**.
4. Compare **Accepted**, **Invalid**, **To review** and **Skipped**. Resolve
   every invalid or undecided entry. Keep **1–200 participants** across the
   whole draft. With `Features:CreateBatch` off, a standalone draft can keep
   **one**. A new session still allows 200. No excess rows are silently dropped.
5. **Apply to draft** replaces just the roster with the accepted rows. It keeps
   the title, session name, questions, dates, invitation settings, scoring and
   publication rules. Cancel leaves the original draft intact. Selecting and
   applying create no exams, question draws, approvals or email jobs.
6. Review and confirm the exam separately. The server checks current access,
   revisions, expiry and the complete roster again. The usual approval,
   scheduling and invitation rules apply. Issued attempts use their own copies.
   Existing-session additions and failed-entry retries do not use the picker.

### Resolve overlaps

| Warning | Action |
| --- | --- |
| Same name and email | Correct or skip repeats until only one remains. An exact repeat cannot be saved twice in one active group. Separate groups can hold independent copies. |
| Same membership selected again | Keep one occurrence. Editing a draft contact cannot turn a repeated source into a second person. |
| Different names at one address | Check who can read invitations and results. Correct or skip a row, or explicitly confirm distinct people. Shared mailbox privacy requests need [staff assistance](PRIVACY.md#staff-assisted-requests-correction-erasure-and-export-support). |
| Same name at different addresses | Check for an outdated address. Correct or skip a row, or explicitly confirm distinct people. |

For comparison, the server collapses whitespace in names, normalizes to Unicode
NFC and applies invariant uppercase. Accents and punctuation matter. It trims
email addresses and compares their invariant uppercase forms exactly. Dots and
plus tags remain significant. A group manager
also confirms distinct people when adding or correcting overlapping contacts.
Each confirmation applies to the specific rows and values reviewed. Recheck
warnings after edits, removals or another selection.

**If people share a mailbox**, confirm only what you have verified. Saving
confirmed sharing can stop automatic privacy exports and withdrawals even if
an exam fails to issue. Review who can safely receive invitations and results
separately. Repeated exams for the same name alone do not trigger review.
Report known sharing, disputed ownership or reassignment privately to the
privacy owner or deputy, even when the names match. Keep evidence out of the
group and roster.

Removing one contact or renewing a membership cannot resolve a concern for
others at that address. Follow the [shared mailbox guidance](PRIVACY.md#shared-mailbox-review).
Group permissions do not authorize mailbox decisions. A participant can
still withdraw from one exam using its own valid link.

Draft corrections affect this exam only. The link to the selected membership
remains until creation. Use the library separately to correct a reusable contact.
Once the exam is committed, group edits, removal, expiry or retirement cannot
redirect an invitation, change a result or alter an existing retry deadline.
Verified privacy requests have their [own scope](PRIVACY.md#handling-requests).

## Recover safely

| What happened | Next step |
| --- | --- |
| A group changed during editing or a save response was lost | Reopen the group and check the current members and version before making another change. |
| A selection changed, expired or disappeared | Remove the affected row or select it again from current data. Recheck all conflicts. The server can require another review even after a local check passed. |
| Access was revoked or the picker became unavailable | Stop using the selection. Check grants, destination and feature availability. Never copy a refused selection into a manual request. Drafts are temporary. Leaving the page or changing identity clears private work. |
| A standalone batch partly succeeded | Review the failed rows retained in the draft. If the mapping or outcome is uncertain, reconcile against the RefTest list with authorized staff before creating anything else. |
| Session confirmation was interrupted | Retry the exact request with its original request ID and row keys while authorized. A committed receipt can be recovered after retirement. If the draft or access is gone, check existing sessions first. Use [failed-entry recovery](../README.md#recovering-a-submission) within the original seven days. |

## Reuse for file import

[File import (#899)](https://github.com/handballbelgium-referees/ref-test-management/issues/899)
can supply in-memory candidates with stable row keys and original source positions to
the [validator](../RefTestManagement.Ui/src/app/ref-tests/create/roster/roster-validation.ts),
[conflict and capacity checks](../RefTestManagement.Ui/src/app/ref-tests/create/roster/roster-draft.ts)
and [preview](../RefTestManagement.Ui/src/app/ref-tests/create/roster/roster-preview.ts).
Keep the same totals, explicit decisions, cancel behavior and single draft replacement.
File-only input must work with both group switches off, without a group service,
group request or group grant. Keep membership revisions in the
[group adapter](../RefTestManagement.Ui/src/app/ref-tests/create/groups/group-roster-adapter.ts)
and roster data out of [template storage](REFTEST-TEMPLATES.md#what-carries-over).
This release adds no file parser.
