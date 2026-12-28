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
  ai: /\b(agent registry|ai workflow|model routing)\b/i,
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
    /\b(consent|privacy|personal data|pii|anonymi\w*|gdpr|participant\w*|retention)\b/i,
  security:
    /\b(security|permissions?|authori[zs]ation|authentication|keycloak|auth0|credentials?|tokens?|secrets?|passwords?|delet\w*)\b/i,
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
  const terms = Object.entries(patterns)
    .filter(([id, re]) => Object.hasOwn(routes, id) && re.test(text))
    .map(([id]) => id);
  const all = [...new Set([...hits, ...local, ...terms])];
  // Read-only intent takes precedence over a component match.
  const goal = /^\s*(?:(?:please|can you|could you)\s+)*(audit|review|plan)\b/i
    .exec(text)?.[1]
    .toLowerCase();
  if (goal) return [goal, ...all.filter((id) => id !== goal)];
  return all.length ? all : ["unclassified"];
}
