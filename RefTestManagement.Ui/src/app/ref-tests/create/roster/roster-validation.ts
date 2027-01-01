export interface RosterContact {
  firstName: string;
  lastName: string;
  email: string;
}

export const rosterProblemCodes = [
  'ROSTER_CAPACITY', 'ROSTER_INVALID_KEY', 'ROSTER_INVALID_CONTACT', 'ROSTER_DUPLICATE',
  'ROSTER_SHARED_MAILBOX', 'ROSTER_NAMESAKE', 'ROSTER_INVALID_RESOLUTION',
  'ROSTER_INVALID_BINDING', 'ROSTER_REPEATED_SOURCE',
] as const;
export type RosterProblemCode = (typeof rosterProblemCodes)[number];

export interface RosterProblem {
  readonly code: RosterProblemCode;
  readonly keys: readonly string[];
}

export function validSessionText(value: string): boolean {
  return !!value.trim() && value.trim().length <= 256 && !/[\u0000-\u001f\u007f-\u009f]/.test(value);
}

export function validContactField(field: keyof RosterContact, value: string): boolean {
  return validSessionText(value) && (field !== 'email' || /^[^\s@]+@[^\s@]+$/.test(value.trim()));
}

export function validParticipant(row: RosterContact): boolean {
  return validSessionText(row.firstName) && validSessionText(row.lastName) && validContactField('email', row.email);
}

/** Keep the manual session warning compatible with its existing lowercase lookup. */
export function duplicateMailboxes(rows: readonly { email: string }[]): Set<string> {
  const seen = new Set<string>();
  const duplicates = new Set<string>();
  for (const row of rows) {
    const email = row.email.trim().toLowerCase();
    if (email && seen.has(email)) duplicates.add(email);
    seen.add(email);
  }
  return duplicates;
}

// Match simple invariant casing as closely as possible in the browser. Full uppercase
// expands e.g. ß to SS and would merge different mailboxes. The server has final say.
function invariantUpper(value: string): string {
  return Array.from(value, letter => {
    const upper = letter.toUpperCase();
    return letter === 'ı' || Array.from(upper).length !== 1 ? letter : upper;
  }).join('');
}

function namePart(value: string): string {
  return invariantUpper(value.trim().replace(/\s+/gu, ' ').normalize()).normalize();
}

interface Comparison {
  key: string;
  name: string;
  mailbox: string;
}

/** All positions travel as opaque keys. No normalized contact data leaves this comparison. */
export function rosterProblems(rows: readonly (RosterContact & { key: string })[]): RosterProblem[] {
  const problems: RosterProblem[] = [];
  const exact = new Map<string, Comparison[]>();
  const names = new Map<string, Comparison[]>();
  const mailboxes = new Map<string, Comparison[]>();
  function add(map: Map<string, Comparison[]>, key: string, value: Comparison) {
    const bucket = map.get(key);
    if (bucket) bucket.push(value);
    else map.set(key, [value]);
  }

  for (const row of rows) {
    if (!validParticipant(row)) {
      problems.push({ code: 'ROSTER_INVALID_CONTACT', keys: [row.key] });
      continue;
    }
    const name = namePart(row.firstName) + '\n' + namePart(row.lastName);
    const mailbox = invariantUpper(row.email.trim());
    const comparison = { key: row.key, name, mailbox };
    add(exact, name + '\n' + mailbox, comparison);
    add(names, name, comparison);
    add(mailboxes, mailbox, comparison);
  }
  for (const group of exact.values()) {
    if (group.length > 1) problems.push({ code: 'ROSTER_DUPLICATE', keys: group.map(r => r.key) });
  }
  for (const group of mailboxes.values()) {
    if (group.some(r => r.name !== group[0].name)) {
      problems.push({ code: 'ROSTER_SHARED_MAILBOX', keys: group.map(r => r.key) });
    }
  }
  for (const group of names.values()) {
    if (group.some(r => r.mailbox !== group[0].mailbox)) {
      problems.push({ code: 'ROSTER_NAMESAKE', keys: group.map(r => r.key) });
    }
  }
  return problems;
}
