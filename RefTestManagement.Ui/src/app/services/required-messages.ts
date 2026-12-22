// Consumed by Angular and by the Node release probes. Keep this module framework-free.
export const requiredMessages = [
  'app.page_title', 'app.title', 'home.hero.title', 'home.hero.login',
  'cookieBanner.accept', 'ref_test.page_title', 'app.language_failed',
  'common.retry', 'common.cancel', 'common.close', 'home.accessDenied',
  'home.authenticationCheckFailed.title', 'home.authenticationCheckFailed.description',
] as const;

export function hasMessages(catalog: unknown, paths: readonly string[] = requiredMessages): boolean {
  return paths.every(path => {
    const value = path.split('.').reduce<unknown>((node, key) =>
      node && typeof node === 'object' && !Array.isArray(node) && Object.hasOwn(node, key)
        ? (node as Record<string, unknown>)[key] : undefined, catalog);
    return typeof value === 'string' && !!value.trim() && value.trim() !== path;
  });
}
