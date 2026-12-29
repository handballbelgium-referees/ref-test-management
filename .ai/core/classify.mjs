// Ordered by specificity. Never interpret request text as code or an authorization.
const patterns = {
  identity: /\b(keycloak|auth0|identity|authentication|oidc)\b/i,
  migration: /\bmigrations?\b/i,
  translations: /\b(translate|translation|locali[sz]ation|i18n)\b/i,
  apollo: /\bapollo\b/i,
  graphql: /\b(graphql|hotchocolate)\b/i,
  ci: /\b(github actions|ci|pipeline)\b/i,
  azure: /\bazure\b/i,
  queue: /\b(workers?|queues?|background jobs?)\b/i,
  distributed: /\b(redis|concurrency|replicas?)\b/i,
  ai: /\b(?:(?:ai )?(?:agents?|models?|specialists?) (?:assignments?|recommendations?|selection)|routing (?:for|of) (?:ai )?agents?|ai[\s-]+(?:(?:enterprise[\s-]+)?(?:frameworks?|workflows?)|governance)|(?:agent|specialist)[\s-]+registry|(?:agent|model|specialist|ai(?:[\s-]+task)?)[\s-]+routing|agent[\s-]+assignments?|model[\s-]+selection|benchmark[\s-]+configuration)\b/i,
  report:
    /\b(?:(?:csv|spreadsheet) (?:data |file )?(?:exports?|generation|reports?)|(?:generate|create) (?:an? )?(?:csv|spreadsheet)|(?:csv|spreadsheet|statistic(?:al|s))(?:[\s-]+files?)?[\s-]+downloads?|csv[\s-]+file[\s-]+exports?|(?:export|download)(?:s|ing)?\b[^!?\n.]{0,80}\b(?:into|as|to|in)[\s-]+(?:an?[\s-]+)?\.?(?:csv|spreadsheet)|(?:csv|spreadsheet|statistic(?:al|s))[\s-]+exports?|(?:export|download)(?:s|ing)?[\s-]+(?:(?:to|as|in)[\s-]+)?(?:an?[\s-]+)?(?:csv|statistics|spreadsheet)|statistical[\s-]+(?:csv|spreadsheet)|spreadsheet[\s-]+report(?:s|ing)?|report[\s-]+generation|generat(?:e|ing)[\s-]+reports?|anonymi[sz]ed[\s-]+statistics|report(?:ing)?[\s-]+data[\s-]+sources?)\b/i,
  cli: /\b(cli|command.line)\b/i,
  ui: /\b(angular|ui|frontend|component)\b/i,
  backend: /\b(backend|dotnet|c#|api)\b/i,
  email: /\b(email|invitation|resend)s?\b/i,
  performance: /\b(performance|latency)\b/i,
  dependencies: /\b(dependency|dependencies|supply.chain)\b/i,
  incident: /\b(incident|outage)\b/i,
  accessibility: /\b(accessibility|wcag)\b/i,
  architecture: /\b(architecture|adr)\b/i,
  data: /\b(database|migrations?|schema|sql|ef core)\b/i,
  release: /\b(release|deploy\w*|production)\b/i,
  privacy:
    /\b(consent|privacy|personal data|data subject|pii|anonymi\w*|gdpr|participant\w*|retention)\b/i,
  security:
    /\b(access[\s-]+controls?|role[\s-]+based[\s-]+access|rbac|privileges?|privileged[\s-]+access|admin(?:istrative|istrator)?[\s-]+(?:access|rights?|roles?)|(?:grant|revoke|restrict|manage)[\s-]+(?:user[\s-]+)?(?:access|rights?)|security|permissions?|authori[zs]ation|authentication|keycloak|auth0|credentials?|tokens?|secrets?|passwords?|delet\w*)\b/i,
  audit: /\baudit\b/i,
  bug: /\b(fix|bug|regression)\b/i,
  feature: /\b(feature|implement|add|create)\b/i,
  test: /\b(unit test|integration test|test coverage|tests)\b/i,
  review: /\breview\b/i,
  docs: /\b(docs?|documentation|readme|typo)\b/i,
  plan: /\bplan\b/i,
};
export function classify(profile, routes, text, files = []) {
  const paths = Object.entries(profile.paths ?? {}).sort(
    ([a], [b]) => b.length - a.length,
  );
  const hits = files.flatMap((file) =>
    paths
      .filter(([prefix]) => file.startsWith(prefix))
      .flatMap(([, tags]) => tags),
  );
  const normalized =
    " " + text.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, " ") + " ";
  const local = Object.entries(profile.keywords ?? {})
    .filter(([, words]) =>
      words.some((w) => normalized.includes(" " + w.toLowerCase() + " ")),
    )
    .map(([id]) => id);
  // Keep the original text for syntax-sensitive terms like C#. Use the
  // same token stream for both supported and unavailable domain checks.
  const managesAccess = /\b(?:promote|elevate|make|assign|grant|give|revoke|remove|enable|disable|restrict|manage|add|create|change|set|modify|demote|transfer)\b/.test(normalized);
  const privilege = (managesAccess &&
    /\b(?:super ?admins?|administrators?|admins?|access|rights?|permissions?|roles?)\b/.test(normalized)) ||
    /\b(?:super ?admins?|access rights?|administrative privileges?|admin(?:istrator)? accounts?)\b/.test(normalized);
  const matches = (id, re) => re.test(text) || re.test(normalized) ||
    (privilege && id === "security");
  const terms = Object.entries(patterns)
    .filter(([id, re]) => Object.hasOwn(routes, id) && matches(id, re))
    .map(([id]) => id);
  if (privilege && Object.hasOwn(routes, "identity")) terms.push("identity");
  const all = [...new Set([...hits, ...local, ...terms])];
  // Mask product nouns only in a leading implementation request. Never
  // remove a later imperative or change the text used to collect domains.
  const request = normalized.trim();
  const verbs = "implement|edit|apply|fix|write|deploy|commit|modify|update|delete|create|add|refactor|change|alter|remove|patch|rewrite|replace|save|push|repair|build|correct|install|publish|merge|grant|revoke";
  const lead = new RegExp("^(?:(?:please|can you|could you) )*(?:" + verbs + ")\\b");
  const writing = lead.test(request);
  const intent = writing
    ? request.replace(lead, "").replace(/^ (?:an? |the )?(?:new )?(?:audit (?:logs?|logging|trail)|subscription plan|review widget)\b/, "")
    : request;
  const goal = intent.match(/\b(audit|review|plan)\b/)?.[1];
  const inspection = /\b(?:inspect|check|examine|assess|analyze|analyse|investigate|evaluate|look at)\b/.test(intent);
  const restricted = /\b(?:read ?only|only|no|not|cannot|(?:can|won|don|mustn|shouldn|doesn|isn|aren|mayn|wouldn|couldn) ?t|banned|never|without|avoid|refrain from|prohibited|forbidden|disallowed|unchanged|untouched|unmodified|as is|intact)\b/.test(request);
  // Preserve clause boundaries lost in domain normalization.
  const followup = new RegExp("(?:\\b(?:and|then|also|next|before|after|afterwards|subsequently|to)\\b|[;,:.!?&+\\n–—])\\s*(?:(?:please|then|also)\\s+)*(?:" + verbs + ")\\b", "i");
  if ((goal || inspection) && (writing || followup.test(text)))
    return ["unclassified"];
  if (goal) return [goal, ...all.filter((id) => id !== goal)];
  if (!restricted && inspection && all.includes("incident"))
    return ["incident", ...all.filter(id => id !== "incident")];
  if (!restricted && inspection && all[0] === "questions" && routes.questions[0] === "question-quality-specialist")
    return all;
  if (restricted || inspection) return ["unclassified"];
  // An unrelated feature/path match cannot stand in for a missing specialist.
  if (["ai", "report"].some(id => !Object.hasOwn(routes, id) && matches(id, patterns[id])))
    return ["unclassified"];
  const tags = all.filter(id => hits.includes(id) || local.includes(id) ||
    !["audit", "review", "plan"].includes(id));
  return tags.length ? tags : ["unclassified"];
}
